using System.Net;
using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.ML;
using Microsoft.ML.Data;
using Microsoft.ML.Transforms.TimeSeries;
using Stock.Models;

namespace Stock.Services
{
    public interface IStockPredictionService
    {
        Task<StockPredictionViewModel> PredictAsync(string companySymbol, StockDataSource dataSource = StockDataSource.Yahoo);

        /// <summary>
        /// Fetches the raw historical closing-price quotes for a symbol, without running any
        /// forecasting models. Used to look up actual closing prices for past dates (e.g., to
        /// compare against previously stored predictions).
        /// </summary>
        Task<List<StockQuote>> GetActualQuotesAsync(string companySymbol, StockDataSource dataSource = StockDataSource.Yahoo);
    }

    /// <summary>
    /// Fetches historical stock data for NSE (National Stock Exchange of India) listed
    /// companies from one of several supported providers (Yahoo Finance's public chart API,
    /// or NSE India's own official historical data API) and produces a simple next-day
    /// closing price prediction using linear regression over the recent trading history.
    /// </summary>
    public class StockPredictionService : IStockPredictionService
    {
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly ILogger<StockPredictionService> _logger;
        private readonly ITftForecastService _tftForecastService;
        private readonly IMemoryCache _memoryCache;

        private const string YahooChartBaseUrl = "https://query1.finance.yahoo.com/v8/finance/chart/";
        private const string YahooChartFallbackBaseUrl = "https://query2.finance.yahoo.com/v8/finance/chart/";
        private const string NseBaseUrl = "https://www.nseindia.com";
        private const string NseHistoricalApiUrl = "https://www.nseindia.com/api/historical/cm/equity";
        private const string NseSessionCacheKey = "Nse:SessionBootstrapped";
        private const int HistoryDays = 365;

        // NSE session cookies remain valid for a while; re-bootstrapping on every request is
        // both wasteful and itself a bot-detection signal, so the last successful bootstrap is
        // cached and only refreshed periodically.
        private static readonly TimeSpan NseSessionTtl = TimeSpan.FromMinutes(10);
        private const int NseMaxRetryAttempts = 3;
        private static readonly Random NseJitterRandom = new();

        public StockPredictionService(
            IHttpClientFactory httpClientFactory,
            ILogger<StockPredictionService> logger,
            ITftForecastService tftForecastService,
            IMemoryCache memoryCache)
        {
            _httpClientFactory = httpClientFactory;
            _logger = logger;
            _tftForecastService = tftForecastService;
            _memoryCache = memoryCache;
        }

        public async Task<StockPredictionViewModel> PredictAsync(string companySymbol, StockDataSource dataSource = StockDataSource.Yahoo)
        {
            var model = new StockPredictionViewModel
            {
                CompanySymbol = companySymbol?.Trim().ToUpperInvariant(),
                DataSource = dataSource
            };

            if (string.IsNullOrWhiteSpace(model.CompanySymbol))
            {
                model.ErrorMessage = "Please enter a valid NSE company symbol.";
                return model;
            }

            try
            {
                var (quotes, companyName) = await GetHistoricalQuotesAsync(model.CompanySymbol, dataSource);
                model.CompanyName = companyName;

                if (quotes.Count < 5)
                {
                    model.ErrorMessage = $"Not enough historical data found for symbol '{model.CompanySymbol}' " +
                                          "to produce a reliable forecast. Please verify the NSE symbol " +
                                          "(e.g. TCS, INFY, RELIANCE) and try again.";
                    return model;
                }

                model.HistoricalPrices = quotes;
                model.LastClose = quotes[^1].Close;

                const int forecastHorizon = 5;
                const int lightGbmLagCount = 10;
                const int tftMinHistory = 40;

                // Run all five algorithms concurrently on background threads, since they are
                // independent, CPU-bound computations - this significantly reduces the total
                // wall-clock time compared to running each model one after another.
                var linearTask = Task.Run(() => SafeForecast(
                    "Linear Regression",
                    () => ForecastWithLinearRegression(quotes, forecastHorizon),
                    model.CompanySymbol));

                var holtTask = Task.Run(() => SafeForecast(
                    "Holt's Linear (Double) Exponential Smoothing",
                    () => ForecastWithHoltLinear(quotes, forecastHorizon),
                    model.CompanySymbol));

                var ssaTask = Task.Run(() => quotes.Count >= 30
                    ? SafeForecast(
                        "SSA (Singular Spectrum Analysis)",
                        () => ForecastWithSsa(quotes, forecastHorizon),
                        model.CompanySymbol,
                        "Unable to compute forecast (needs more history).")
                    : new ModelForecast
                    {
                        Name = "SSA (Singular Spectrum Analysis)",
                        Error = "Not enough historical data (needs at least 30 trading days)."
                    });

                var lightGbmTask = Task.Run(() => quotes.Count >= lightGbmLagCount + 10
                    ? SafeForecast(
                        "LightGBM (Gradient Boosted Trees)",
                        () => ForecastWithLightGbm(quotes, forecastHorizon, lightGbmLagCount),
                        model.CompanySymbol)
                    : new ModelForecast
                    {
                        Name = "LightGBM (Gradient Boosted Trees)",
                        Error = $"Not enough historical data (needs at least {lightGbmLagCount + 10} trading days)."
                    });

                var tftTask = Task.Run(() => quotes.Count >= tftMinHistory
                    ? SafeForecast(
                        "TFT (Temporal Fusion Transformer)",
                        () => _tftForecastService.Forecast(quotes, forecastHorizon),
                        model.CompanySymbol)
                    : new ModelForecast
                    {
                        Name = "TFT (Temporal Fusion Transformer)",
                        Error = $"Not enough historical data (needs at least {tftMinHistory} trading days)."
                    });

                await Task.WhenAll(linearTask, holtTask, ssaTask, lightGbmTask, tftTask);

                var comparisons = new List<ModelForecast>
                {
                    linearTask.Result,
                    holtTask.Result,
                    ssaTask.Result,
                    lightGbmTask.Result,
                    tftTask.Result
                };

                model.ModelComparisons = comparisons;

                // Use SSA as the primary/headline prediction when available, falling back to Holt's method.
                var primary = comparisons.FirstOrDefault(c => c.Name.StartsWith("SSA") && c.Forecast.Count > 0)
                              ?? comparisons.First(c => c.Name.StartsWith("Holt"));

                model.ForecastPrices = primary.Forecast;
                model.ModelUsed = primary.Name;

                if (primary.Forecast.Count > 0)
                {
                    model.PredictedNextClose = primary.Forecast[0].Close;
                    model.PredictedDate = primary.Forecast[0].Date;
                }

                model.HasResult = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to predict stock price for symbol {Symbol}", companySymbol);
                model.ErrorMessage = $"Unable to retrieve historical data from {dataSource}: {ex.Message}";
            }

            return model;
        }

        /// <summary>
        /// Runs a forecasting function, catching any exception and returning an error-state
        /// ModelForecast instead of propagating, so one model's failure doesn't affect others.
        /// </summary>
        private ModelForecast SafeForecast(
            string name,
            Func<List<StockQuote>> forecastFunc,
            string? symbol,
            string errorMessage = "Unable to compute forecast.")
        {
            try
            {
                return new ModelForecast { Name = name, Forecast = forecastFunc() };
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Model} forecasting failed for {Symbol}", name, symbol);
                return new ModelForecast { Name = name, Error = errorMessage };
            }
        }

        public async Task<List<StockQuote>> GetActualQuotesAsync(string companySymbol, StockDataSource dataSource = StockDataSource.Yahoo)
        {
            if (string.IsNullOrWhiteSpace(companySymbol))
            {
                return new List<StockQuote>();
            }

            var (quotes, _) = await GetHistoricalQuotesAsync(companySymbol.Trim().ToUpperInvariant(), dataSource);
            return quotes;
        }

        private Task<(List<StockQuote> Quotes, string? CompanyName)> GetHistoricalQuotesAsync(string symbol, StockDataSource dataSource)
        {
            return dataSource switch
            {
                StockDataSource.Nse => GetHistoricalQuotesFromNseAsync(symbol),
                _ => GetHistoricalQuotesFromYahooAsync(symbol)
            };
        }

        private async Task<(List<StockQuote> Quotes, string? CompanyName)> GetHistoricalQuotesFromYahooAsync(string symbol)
        {
            var client = _httpClientFactory.CreateClient(nameof(StockPredictionService));

            var toDate = DateTimeOffset.UtcNow;
            var fromDate = toDate.AddDays(-HistoryDays);
            var yahooSymbol = $"{symbol}.NS";

            var urls = new[]
            {
                $"{YahooChartBaseUrl}{Uri.EscapeDataString(yahooSymbol)}" +
                $"?period1={fromDate.ToUnixTimeSeconds()}&period2={toDate.ToUnixTimeSeconds()}&interval=1d",
                $"{YahooChartFallbackBaseUrl}{Uri.EscapeDataString(yahooSymbol)}" +
                $"?period1={fromDate.ToUnixTimeSeconds()}&period2={toDate.ToUnixTimeSeconds()}&interval=1d"
            };

            HttpResponseMessage? dataResponse = null;
            foreach (var url in urls)
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                AddBrowserHeaders(request);

                dataResponse = await client.SendAsync(request);
                if (dataResponse.IsSuccessStatusCode)
                {
                    break;
                }

                _logger.LogWarning(
                    "Yahoo Finance chart request for {Symbol} returned {StatusCode} from {Url}",
                    yahooSymbol, (int)dataResponse.StatusCode, url);

                dataResponse.Dispose();
                dataResponse = null;
            }

            if (dataResponse == null)
            {
                throw new HttpRequestException(
                    $"Historical data provider is currently unavailable for symbol '{symbol}'.");
            }

            using var _ = dataResponse;
            var json = await dataResponse.Content.ReadAsStringAsync();
            var parsed = JsonSerializer.Deserialize<YahooChartResponse>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            var result = parsed?.Chart?.Result?.FirstOrDefault();
            if (result?.Timestamp == null)
            {
                if (parsed?.Chart?.Error != null)
                {
                    throw new InvalidOperationException(
                        $"Yahoo Finance error for symbol '{yahooSymbol}': {parsed.Chart.Error.Description}");
                }
                return (new List<StockQuote>(), null);
            }

            var companyName = result.Meta?.LongName ?? result.Meta?.ShortName;

            var closes = result.Indicators?.AdjClose?.FirstOrDefault()?.AdjClose
                         ?? result.Indicators?.Quote?.FirstOrDefault()?.Close;

            var quotes = new List<StockQuote>();
            if (closes != null)
            {
                for (int i = 0; i < result.Timestamp.Count && i < closes.Count; i++)
                {
                    if (closes[i].HasValue)
                    {
                        var date = DateTimeOffset.FromUnixTimeSeconds(result.Timestamp[i]).UtcDateTime;
                        quotes.Add(new StockQuote { Date = date, Close = Math.Round(closes[i]!.Value, 2) });
                    }
                }
            }

            quotes.Sort((a, b) => a.Date.CompareTo(b.Date));
            return (quotes, companyName);
        }

        /// <summary>
        /// Fetches historical daily closing prices from NSE India's official (but unofficial-to-use)
        /// historical data API. NSE aggressively protects its site with bot-detection (Akamai), so
        /// this first performs a "browser-like" GET against the NSE homepage to establish the
        /// session cookies NSE requires (cached briefly to avoid re-bootstrapping on every request),
        /// then reuses those cookies for the actual data request, retrying with backoff on
        /// transient failures (401/403/429/503), which NSE returns frequently even for
        /// legitimate-looking traffic.
        /// </summary>
        private async Task<(List<StockQuote> Quotes, string? CompanyName)> GetHistoricalQuotesFromNseAsync(string symbol)
        {
            var client = _httpClientFactory.CreateClient(nameof(StockPredictionService));

            await EnsureNseSessionAsync(client);

            var toDate = DateTime.UtcNow.Date;
            var fromDate = toDate.AddDays(-HistoryDays);

            var url = $"{NseHistoricalApiUrl}?symbol={Uri.EscapeDataString(symbol)}" +
                      $"&series=[%22EQ%22]&from={fromDate:dd-MM-yyyy}&to={toDate:dd-MM-yyyy}";

            HttpResponseMessage? response = null;
            try
            {
                for (int attempt = 1; attempt <= NseMaxRetryAttempts; attempt++)
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    AddNseBrowserHeaders(request, referer: $"{NseBaseUrl}/get-quotes/equity?symbol={Uri.EscapeDataString(symbol)}");

                    response = await client.SendAsync(request);
                    if (response.IsSuccessStatusCode)
                    {
                        break;
                    }

                    _logger.LogWarning(
                        "NSE historical data request for {Symbol} returned {StatusCode} (attempt {Attempt}/{MaxAttempts}).",
                        symbol, (int)response.StatusCode, attempt, NseMaxRetryAttempts);

                    response.Dispose();
                    response = null;

                    if (attempt == NseMaxRetryAttempts)
                    {
                        break;
                    }

                    // A failed request may mean the cached session is stale (e.g., NSE
                    // invalidated it); force a fresh bootstrap before retrying.
                    _memoryCache.Remove(NseSessionCacheKey);
                    await EnsureNseSessionAsync(client, forceRefresh: true);
                    await Task.Delay(GetBackoffDelay(attempt));
                }

                if (response == null)
                {
                    throw new HttpRequestException(
                        $"NSE historical data request for symbol '{symbol}' failed after {NseMaxRetryAttempts} attempts. " +
                        "NSE India frequently blocks automated/server requests; please try again later.");
                }

                var json = await response.Content.ReadAsStringAsync();
                var parsed = JsonSerializer.Deserialize<NseHistoricalResponse>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (parsed?.Data == null || parsed.Data.Count == 0)
                {
                    return (new List<StockQuote>(), null);
                }

                var quotes = new List<StockQuote>();
                foreach (var point in parsed.Data)
                {
                    if (point.ClosingPrice.HasValue &&
                        DateTime.TryParse(point.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    {
                        quotes.Add(new StockQuote { Date = date, Close = Math.Round(point.ClosingPrice.Value, 2) });
                    }
                }

                quotes.Sort((a, b) => a.Date.CompareTo(b.Date));
                return (quotes, null);
            }
            finally
            {
                response?.Dispose();
            }
        }

        /// <summary>
        /// Ensures NSE session cookies have been established recently by visiting the NSE
        /// homepage, caching the fact for a short window so subsequent requests within that
        /// window skip the bootstrap step entirely (reducing both load on NSE and the
        /// bot-detection signal of repeatedly "re-visiting" the homepage).
        /// </summary>
        private async Task EnsureNseSessionAsync(HttpClient client, bool forceRefresh = false)
        {
            if (!forceRefresh && _memoryCache.TryGetValue(NseSessionCacheKey, out _))
            {
                return;
            }

            var bootstrapRequest = new HttpRequestMessage(HttpMethod.Get, NseBaseUrl);
            AddNseBrowserHeaders(bootstrapRequest, referer: null);

            using var bootstrapResponse = await client.SendAsync(bootstrapRequest);
            if (!bootstrapResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "NSE homepage bootstrap request returned {StatusCode}; session cookies may not have been established.",
                    (int)bootstrapResponse.StatusCode);
                return;
            }

            _memoryCache.Set(NseSessionCacheKey, true, NseSessionTtl);

            // Real browsers don't call the API instantaneously after the page loads; a short
            // randomized delay makes the request pattern look less automated.
            await Task.Delay(TimeSpan.FromMilliseconds(NseJitterRandom.Next(300, 800)));
        }

        private static TimeSpan GetBackoffDelay(int attempt)
        {
            var baseDelayMs = 500 * Math.Pow(2, attempt - 1);
            var jitterMs = NseJitterRandom.Next(0, 250);
            return TimeSpan.FromMilliseconds(baseDelayMs + jitterMs);
        }

        private static void AddBrowserHeaders(HttpRequestMessage request)
        {
            request.Headers.Add("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
            request.Headers.Add("Accept", "application/json, text/plain, */*");
            request.Headers.Add("Accept-Language", "en-US,en;q=0.9");
        }

        private static void AddNseBrowserHeaders(HttpRequestMessage request, string? referer)
        {
            request.Headers.Add("User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36");
            request.Headers.Add("Accept", "application/json, text/plain, */*");
            request.Headers.Add("Accept-Language", "en-US,en;q=0.9");
            request.Headers.Add("sec-ch-ua", "\"Chromium\";v=\"124\", \"Not-A.Brand\";v=\"99\"");
            request.Headers.Add("sec-ch-ua-mobile", "?0");
            request.Headers.Add("sec-ch-ua-platform", "\"Windows\"");
            request.Headers.Add("Upgrade-Insecure-Requests", "1");

            if (referer != null)
            {
                request.Headers.Add("Referer", referer);
                request.Headers.Add("X-Requested-With", "XMLHttpRequest");
                request.Headers.Add("sec-fetch-dest", "empty");
                request.Headers.Add("sec-fetch-mode", "cors");
                request.Headers.Add("sec-fetch-site", "same-origin");
            }
            else
            {
                request.Headers.Add("sec-fetch-dest", "document");
                request.Headers.Add("sec-fetch-mode", "navigate");
                request.Headers.Add("sec-fetch-site", "none");
            }
        }

        /// <summary>
        /// Forecasts future closing prices using simple linear regression (ordinary least
        /// squares) fitted over the historical closing prices, extrapolating the fitted
        /// trend line forward for the requested horizon.
        /// </summary>
        private static List<StockQuote> ForecastWithLinearRegression(List<StockQuote> quotes, int forecastHorizon)
        {
            int n = quotes.Count;
            double sumX = 0, sumY = 0, sumXY = 0, sumXX = 0;

            for (int i = 0; i < n; i++)
            {
                double x = i;
                double y = (double)quotes[i].Close;
                sumX += x;
                sumY += y;
                sumXY += x * y;
                sumXX += x * x;
            }

            double denominator = (n * sumXX) - (sumX * sumX);
            double slope = denominator == 0 ? 0 : ((n * sumXY) - (sumX * sumY)) / denominator;
            double intercept = (sumY - (slope * sumX)) / n;

            var forecasts = new List<StockQuote>();
            var lastDate = quotes[^1].Date;

            for (int h = 1; h <= forecastHorizon; h++)
            {
                double nextX = n + h - 1;
                double predicted = intercept + (slope * nextX);

                if (predicted < 0)
                {
                    predicted = (double)quotes[^1].Close;
                }

                lastDate = GetNextTradingDay(lastDate);
                forecasts.Add(new StockQuote { Date = lastDate, Close = (decimal)Math.Round(predicted, 2) });
            }

            return forecasts;
        }

        /// <summary>
        /// Forecasts future closing prices using Singular Spectrum Analysis (SSA) via
        /// Microsoft.ML.TimeSeries. SSA decomposes the series into trend, seasonal and
        /// noise components, typically yielding more accurate forecasts than plain
        /// exponential smoothing when enough history is available.
        /// </summary>
        private static List<StockQuote> ForecastWithSsa(List<StockQuote> quotes, int forecastHorizon)
        {
            var mlContext = new MLContext(seed: 1);

            var series = quotes.Select(q => new StockPricePoint { Close = (float)q.Close }).ToList();
            var dataView = mlContext.Data.LoadFromEnumerable(series);

            int windowSize = Math.Max(4, Math.Min(8, quotes.Count / 4));
            int seriesLength = quotes.Count;
            int trainSize = seriesLength;

            var pipeline = mlContext.Forecasting.ForecastBySsa(
                outputColumnName: nameof(StockForecastResult.ForecastedClose),
                inputColumnName: nameof(StockPricePoint.Close),
                windowSize: windowSize,
                seriesLength: seriesLength,
                trainSize: trainSize,
                horizon: forecastHorizon,
                confidenceLevel: 0.95f,
                confidenceLowerBoundColumn: nameof(StockForecastResult.LowerBound),
                confidenceUpperBoundColumn: nameof(StockForecastResult.UpperBound));

            var transformer = pipeline.Fit(dataView);
            var forecastEngine = transformer.CreateTimeSeriesEngine<StockPricePoint, StockForecastResult>(mlContext);

            var prediction = forecastEngine.Predict();

            var forecasts = new List<StockQuote>();
            var lastDate = quotes[^1].Date;
            var lastClose = quotes[^1].Close;

            for (int h = 0; h < forecastHorizon; h++)
            {
                double value = prediction.ForecastedClose.Length > h ? prediction.ForecastedClose[h] : (double)lastClose;
                if (value < 0)
                {
                    value = (double)lastClose;
                }

                lastDate = GetNextTradingDay(lastDate);
                forecasts.Add(new StockQuote { Date = lastDate, Close = (decimal)Math.Round(value, 2) });
            }

            return forecasts;
        }

        /// <summary>
        /// Forecasts future closing prices using LightGBM (gradient-boosted decision trees).
        /// Since GBMs work on tabular features rather than raw sequences, the series is
        /// transformed into a supervised-learning problem using lagged closing prices as
        /// features (i.e., the previous N closes predict the next close). Forecasts beyond
        /// one step are produced recursively, feeding each prediction back in as a new lag.
        /// </summary>
        private static List<StockQuote> ForecastWithLightGbm(List<StockQuote> quotes, int forecastHorizon, int lagCount)
        {
            var closes = quotes.Select(q => (float)q.Close).ToList();

            var trainingRows = new List<LagFeatureRow>();
            for (int i = lagCount; i < closes.Count; i++)
            {
                var row = new LagFeatureRow { Label = closes[i] };
                for (int lag = 1; lag <= lagCount; lag++)
                {
                    SetLag(row, lag, closes[i - lag]);
                }
                trainingRows.Add(row);
            }

            var mlContext = new MLContext(seed: 1);
            var dataView = mlContext.Data.LoadFromEnumerable(trainingRows);

            var featureColumns = Enumerable.Range(1, lagCount).Select(l => $"Lag{l}").ToArray();

            var pipeline = mlContext.Transforms.Concatenate("Features", featureColumns)
                .Append(mlContext.Regression.Trainers.LightGbm(
                    labelColumnName: "Label",
                    featureColumnName: "Features",
                    numberOfLeaves: 8,
                    numberOfIterations: 100,
                    minimumExampleCountPerLeaf: 5));

            var model = pipeline.Fit(dataView);
            var predictionEngine = mlContext.Model.CreatePredictionEngine<LagFeatureRow, LagFeaturePrediction>(model);

            // Rolling window of the most recent closes, used to build features and updated
            // recursively as each new forecast step is produced.
            var window = closes.Skip(Math.Max(0, closes.Count - lagCount)).ToList();

            var forecasts = new List<StockQuote>();
            var lastDate = quotes[^1].Date;

            for (int h = 0; h < forecastHorizon; h++)
            {
                var row = new LagFeatureRow();
                for (int lag = 1; lag <= lagCount; lag++)
                {
                    int idx = window.Count - lag;
                    float value = idx >= 0 ? window[idx] : window[0];
                    SetLag(row, lag, value);
                }

                var prediction = predictionEngine.Predict(row);
                float predictedClose = prediction.Score;
                if (predictedClose < 0)
                {
                    predictedClose = window[^1];
                }

                window.Add(predictedClose);

                lastDate = GetNextTradingDay(lastDate);
                forecasts.Add(new StockQuote { Date = lastDate, Close = (decimal)Math.Round(predictedClose, 2) });
            }

            return forecasts;
        }

        private static void SetLag(LagFeatureRow row, int lag, float value)
        {
            switch (lag)
            {
                case 1: row.Lag1 = value; break;
                case 2: row.Lag2 = value; break;
                case 3: row.Lag3 = value; break;
                case 4: row.Lag4 = value; break;
                case 5: row.Lag5 = value; break;
                case 6: row.Lag6 = value; break;
                case 7: row.Lag7 = value; break;
                case 8: row.Lag8 = value; break;
                case 9: row.Lag9 = value; break;
                case 10: row.Lag10 = value; break;
                default: throw new ArgumentOutOfRangeException(nameof(lag));
            }
        }

        /// <summary>
        /// Forecasts future closing prices using Holt's Linear (double exponential smoothing)
        /// trend method, which models both the level and trend of the series and generally
        /// outperforms plain linear regression for short-term financial time-series forecasting.
        /// The smoothing parameters (alpha for level, beta for trend) are auto-tuned via a
        /// grid search that minimizes in-sample one-step-ahead sum of squared errors (SSE).
        /// </summary>
        private static List<StockQuote> ForecastWithHoltLinear(List<StockQuote> quotes, int forecastHorizon)
        {
            var closes = quotes.Select(q => (double)q.Close).ToArray();

            var (bestAlpha, bestBeta) = OptimizeHoltParameters(closes);
            var (level, trend) = RunHoltSmoothing(closes, bestAlpha, bestBeta);

            var forecasts = new List<StockQuote>();
            var lastDate = quotes[^1].Date;

            for (int h = 1; h <= forecastHorizon; h++)
            {
                double forecastValue = level + (h * trend);
                if (forecastValue < 0)
                {
                    forecastValue = closes[^1];
                }

                lastDate = GetNextTradingDay(lastDate);
                forecasts.Add(new StockQuote { Date = lastDate, Close = (decimal)Math.Round(forecastValue, 2) });
            }

            return forecasts;
        }

        /// <summary>
        /// Grid-searches alpha/beta smoothing parameters in (0,1) to minimize in-sample SSE
        /// of Holt's linear trend method's one-step-ahead forecasts.
        /// </summary>
        private static (double alpha, double beta) OptimizeHoltParameters(double[] closes)
        {
            double bestAlpha = 0.5, bestBeta = 0.1, bestSse = double.MaxValue;

            for (double alpha = 0.1; alpha <= 0.95; alpha += 0.1)
            {
                for (double beta = 0.1; beta <= 0.95; beta += 0.1)
                {
                    double sse = ComputeHoltSse(closes, alpha, beta);
                    if (sse < bestSse)
                    {
                        bestSse = sse;
                        bestAlpha = alpha;
                        bestBeta = beta;
                    }
                }
            }

            return (bestAlpha, bestBeta);
        }

        private static double ComputeHoltSse(double[] closes, double alpha, double beta)
        {
            if (closes.Length < 3)
            {
                return double.MaxValue;
            }

            double level = closes[0];
            double trend = closes[1] - closes[0];
            double sse = 0;

            for (int i = 1; i < closes.Length; i++)
            {
                double forecast = level + trend;
                double error = closes[i] - forecast;
                sse += error * error;

                double newLevel = (alpha * closes[i]) + ((1 - alpha) * (level + trend));
                double newTrend = (beta * (newLevel - level)) + ((1 - beta) * trend);

                level = newLevel;
                trend = newTrend;
            }

            return sse;
        }

        private static (double level, double trend) RunHoltSmoothing(double[] closes, double alpha, double beta)
        {
            double level = closes[0];
            double trend = closes[1] - closes[0];

            for (int i = 1; i < closes.Length; i++)
            {
                double newLevel = (alpha * closes[i]) + ((1 - alpha) * (level + trend));
                double newTrend = (beta * (newLevel - level)) + ((1 - beta) * trend);

                level = newLevel;
                trend = newTrend;
            }

            return (level, trend);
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

        private class StockPricePoint
        {
            public float Close { get; set; }
        }

        private class StockForecastResult
        {
            public float[] ForecastedClose { get; set; } = Array.Empty<float>();

            public float[] LowerBound { get; set; } = Array.Empty<float>();

            public float[] UpperBound { get; set; } = Array.Empty<float>();
        }

        private class LagFeatureRow
        {
            public float Label { get; set; }
            public float Lag1 { get; set; }
            public float Lag2 { get; set; }
            public float Lag3 { get; set; }
            public float Lag4 { get; set; }
            public float Lag5 { get; set; }
            public float Lag6 { get; set; }
            public float Lag7 { get; set; }
            public float Lag8 { get; set; }
            public float Lag9 { get; set; }
            public float Lag10 { get; set; }
        }

        private class LagFeaturePrediction
        {
            [ColumnName("Score")]
            public float Score { get; set; }
        }
    }
}
