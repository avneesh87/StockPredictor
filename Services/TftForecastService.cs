using TorchSharp;
using TorchSharp.Modules;
using static TorchSharp.torch;
using static TorchSharp.torch.nn;
using Stock.Models;

namespace Stock.Services
{
    /// <summary>
    /// A compact Temporal Fusion Transformer (TFT)-style model for short-horizon stock
    /// closing-price forecasting, implemented with TorchSharp. It combines an LSTM encoder
    /// (local temporal processing), a Gated Residual Network (non-linear gated feature
    /// processing, as used throughout the original TFT paper), and a scaled dot-product
    /// self-attention layer (to weigh the relevance of different past time steps) before
    /// projecting to the multi-step forecast horizon.
    ///
    /// This is a simplified, single-series (no static/known-future covariates) variant of the
    /// full TFT architecture described in Lim et al., 2019 ("Temporal Fusion Transformers for
    /// Interpretable Multi-horizon Time Series Forecasting"), sized appropriately for training
    /// from scratch on a single stock's history within a web request.
    /// </summary>
    internal sealed class TemporalFusionTransformerModel : Module<Tensor, Tensor>
    {
        private readonly LSTM _lstmEncoder;
        private readonly GatedResidualNetwork _grn;
        private readonly SelfAttention _attention;
        private readonly LayerNorm _layerNorm;
        private readonly Linear _outputProjection;
        private readonly int _hiddenSize;

        public TemporalFusionTransformerModel(int inputSize, int hiddenSize, int forecastHorizon)
            : base(nameof(TemporalFusionTransformerModel))
        {
            _hiddenSize = hiddenSize;

            _lstmEncoder = LSTM(inputSize, hiddenSize, batchFirst: true);
            _grn = new GatedResidualNetwork(hiddenSize, hiddenSize);
            _attention = new SelfAttention(hiddenSize);
            _layerNorm = LayerNorm(hiddenSize);
            _outputProjection = Linear(hiddenSize, forecastHorizon);

            RegisterComponents();
        }

        public override Tensor forward(Tensor input)
        {
            using var scope = NewDisposeScope();

            // input: [batch, sequenceLength, inputSize]
            var lstmResult = _lstmEncoder.forward(input, null);
            var lstmOut = lstmResult.Item1;

            var grnOut = _grn.forward(lstmOut);
            var attnOut = _attention.forward(grnOut);

            var residual = _layerNorm.forward(attnOut + grnOut);

            // Use the representation of the final time step to project the forecast horizon.
            var lastStep = residual[.., ^1, ..];

            return _outputProjection.forward(lastStep).MoveToOuterDisposeScope();
        }
    }

    /// <summary>
    /// A minimal single-head scaled dot-product self-attention block, implemented directly
    /// from Linear projections and tensor primitives for maximum compatibility across
    /// TorchSharp versions.
    /// </summary>
    internal sealed class SelfAttention : Module<Tensor, Tensor>
    {
        private readonly Linear _query;
        private readonly Linear _key;
        private readonly Linear _value;
        private readonly int _hiddenSize;

        public SelfAttention(int hiddenSize)
            : base(nameof(SelfAttention))
        {
            _hiddenSize = hiddenSize;
            _query = Linear(hiddenSize, hiddenSize);
            _key = Linear(hiddenSize, hiddenSize);
            _value = Linear(hiddenSize, hiddenSize);

            RegisterComponents();
        }

        public override Tensor forward(Tensor input)
        {
            using var scope = NewDisposeScope();

            // input: [batch, sequenceLength, hiddenSize]
            var q = _query.forward(input);
            var k = _key.forward(input);
            var v = _value.forward(input);

            var scale = Math.Sqrt(_hiddenSize);
            var scores = matmul(q, k.transpose(-2, -1)) / scale;
            var weights = softmax(scores, dim: -1);
            var output = matmul(weights, v);

            return output.MoveToOuterDisposeScope();
        }
    }

    /// <summary>
    /// Gated Residual Network (GRN) building block from the TFT architecture: a non-linear
    /// transformation with a Gated Linear Unit (GLU) skip connection, allowing the network to
    /// suppress unnecessary components when they aren't needed.
    /// </summary>
    internal sealed class GatedResidualNetwork : Module<Tensor, Tensor>
    {
        private readonly Linear _dense1;
        private readonly Linear _dense2;
        private readonly Linear _gate;
        private readonly LayerNorm _layerNorm;
        private readonly ELU _elu;

        public GatedResidualNetwork(int inputSize, int hiddenSize)
            : base(nameof(GatedResidualNetwork))
        {
            _dense1 = Linear(inputSize, hiddenSize);
            _elu = ELU();
            _dense2 = Linear(hiddenSize, hiddenSize);
            _gate = Linear(hiddenSize, hiddenSize);
            _layerNorm = LayerNorm(hiddenSize);

            RegisterComponents();
        }

        public override Tensor forward(Tensor input)
        {
            using var scope = NewDisposeScope();

            var hidden = _dense2.forward(_elu.forward(_dense1.forward(input)));
            var gate = sigmoid(_gate.forward(input));
            var gated = hidden * gate;

            return _layerNorm.forward(gated + input).MoveToOuterDisposeScope();
        }
    }

    public interface ITftForecastService
    {
        List<StockQuote> Forecast(List<StockQuote> quotes, int forecastHorizon);
    }

    /// <summary>
    /// Trains a compact Temporal Fusion Transformer model from scratch on a single stock's
    /// closing-price history and produces a multi-step forecast. Training happens per-request
    /// since each company's series is different; the model size and epoch count are kept small
    /// to keep inference latency reasonable for a web request.
    /// </summary>
    public class TftForecastService : ITftForecastService
    {
        private const int SequenceLength = 20;
        private const int HiddenSize = 16;
        private const int Epochs = 80;
        private const double LearningRate = 0.02;

        public List<StockQuote> Forecast(List<StockQuote> quotes, int forecastHorizon)
        {
            torch.manual_seed(1);

            var closes = quotes.Select(q => (float)q.Close).ToArray();

            // Normalize (zero mean, unit variance) for stable neural network training.
            double mean = closes.Average();
            double std = Math.Sqrt(closes.Select(c => Math.Pow(c - mean, 2)).Average());
            if (std == 0) std = 1;

            var normalized = closes.Select(c => (float)((c - mean) / std)).ToArray();

            int sequenceLength = Math.Min(SequenceLength, Math.Max(5, normalized.Length / 3));

            var (inputs, targets) = BuildTrainingWindows(normalized, sequenceLength, forecastHorizon);

            using var model = new TemporalFusionTransformerModel(inputSize: 1, hiddenSize: HiddenSize, forecastHorizon: forecastHorizon);
            model.train();

            var optimizer = optim.Adam(model.parameters(), lr: LearningRate);
            var lossFn = MSELoss();

            for (int epoch = 0; epoch < Epochs; epoch++)
            {
                optimizer.zero_grad();
                var predictions = model.forward(inputs);
                var loss = lossFn.forward(predictions, targets);
                loss.backward();
                optimizer.step();
            }

            model.eval();

            // Build the final input window (most recent `sequenceLength` points) for prediction.
            var lastWindow = normalized.Skip(Math.Max(0, normalized.Length - sequenceLength)).ToArray();
            using var finalInput = tensor(lastWindow, new long[] { 1, lastWindow.Length, 1 });
            using var forecastNormalized = model.forward(finalInput);

            var forecastValues = forecastNormalized.data<float>().ToArray();

            var forecasts = new List<StockQuote>();
            var lastDate = quotes[^1].Date;

            for (int h = 0; h < forecastHorizon; h++)
            {
                double denormalized = (forecastValues[h] * std) + mean;
                if (denormalized < 0)
                {
                    denormalized = (double)quotes[^1].Close;
                }

                lastDate = GetNextTradingDay(lastDate);
                forecasts.Add(new StockQuote { Date = lastDate, Close = (decimal)Math.Round(denormalized, 2) });
            }

            return forecasts;
        }

        private static (Tensor inputs, Tensor targets) BuildTrainingWindows(float[] series, int sequenceLength, int forecastHorizon)
        {
            var inputWindows = new List<float[]>();
            var targetWindows = new List<float[]>();

            for (int i = 0; i + sequenceLength + forecastHorizon <= series.Length; i++)
            {
                inputWindows.Add(series.Skip(i).Take(sequenceLength).ToArray());
                targetWindows.Add(series.Skip(i + sequenceLength).Take(forecastHorizon).ToArray());
            }

            if (inputWindows.Count == 0)
            {
                // Not enough data for a full window; fall back to a single window using
                // whatever history is available, repeating the last known value as target.
                var window = series.TakeLast(sequenceLength).ToArray();
                if (window.Length < sequenceLength)
                {
                    window = Enumerable.Repeat(series[0], sequenceLength - window.Length).Concat(window).ToArray();
                }

                inputWindows.Add(window);
                targetWindows.Add(Enumerable.Repeat(series[^1], forecastHorizon).ToArray());
            }

            int batchSize = inputWindows.Count;
            var inputFlat = inputWindows.SelectMany(w => w).ToArray();
            var targetFlat = targetWindows.SelectMany(w => w).ToArray();

            var inputs = tensor(inputFlat, new long[] { batchSize, sequenceLength, 1 });
            var targets = tensor(targetFlat, new long[] { batchSize, forecastHorizon });

            return (inputs, targets);
        }

        private static DateTime GetNextTradingDay(DateTime lastDate)
        {
            var next = lastDate.AddDays(1);
            while (next.DayOfWeek == DayOfWeek.Saturday || next.DayOfWeek == DayOfWeek.Sunday)
            {
                next = next.AddDays(1);
            }
            return next;
        }
    }
}
