using System.Text.Json.Serialization;

namespace Stock.Models
{
    /// <summary>
    /// The historical-data provider used to fetch stock quotes.
    /// </summary>
    public enum StockDataSource
    {
        Yahoo,
        Nse
    }

    /// <summary>
    /// Represents a single day's closing price for a stock, as returned by NSE.
    /// </summary>
    public class StockQuote
    {
        public DateTime Date { get; set; }
        public decimal Close { get; set; }
    }

    /// <summary>
    /// A distinct company symbol previously saved to prediction history, along with its most
    /// recently known company name (if available), used to populate a quick-pick list of
    /// previously-searched symbols in the UI.
    /// </summary>
    public class SavedCompanySymbol
    {
        public string CompanySymbol { get; set; } = string.Empty;

        public string? CompanyName { get; set; }
    }

    /// <summary>
    /// View model used to submit a prediction request and render its results.
    /// </summary>
    public class StockPredictionViewModel
    {
        public string? CompanySymbol { get; set; }

        public StockDataSource DataSource { get; set; } = StockDataSource.Yahoo;

        public string? CompanyName { get; set; }

        public bool HasResult { get; set; }

        public string? ErrorMessage { get; set; }

        public List<StockQuote> HistoricalPrices { get; set; } = new();

        public decimal? PredictedNextClose { get; set; }

        public DateTime? PredictedDate { get; set; }

        public decimal? LastClose { get; set; }

        public string? ModelUsed { get; set; }

        public List<StockQuote> ForecastPrices { get; set; } = new();

        /// <summary>
        /// Side-by-side 5-day forecasts produced by each of the supported algorithms,
        /// keyed by algorithm display name.
        /// </summary>
        public List<ModelForecast> ModelComparisons { get; set; } = new();

        public decimal? ChangePercent =>
            (LastClose.HasValue && LastClose.Value != 0 && PredictedNextClose.HasValue)
                ? Math.Round(((PredictedNextClose.Value - LastClose.Value) / LastClose.Value) * 100, 2)
                : null;
    }

    /// <summary>
    /// A named algorithm's forecast output, used to render a side-by-side comparison.
    /// </summary>
    public class ModelForecast
    {
        public string Name { get; set; } = string.Empty;

        public List<StockQuote> Forecast { get; set; } = new();

        public string? Error { get; set; }
    }

    /// <summary>
    /// A single row comparing a stored prediction (for one model, one forecast day) against
    /// the actual closing price once it becomes available, for reviewing forecast accuracy.
    /// </summary>
    public class PredictionAccuracyRow
    {
        public string CompanySymbol { get; set; } = string.Empty;

        public string? CompanyName { get; set; }

        public string ModelName { get; set; } = string.Empty;

        public decimal BaseLastClose { get; set; }

        public DateTime ForecastDate { get; set; }

        public decimal PredictedClose { get; set; }

        public decimal PredictedChangePercent { get; set; }

        public decimal? ActualClose { get; set; }

        public decimal? ActualChangePercent { get; set; }

        /// <summary>
        /// The prediction's error relative to the actual closing price (as a %),
        /// i.e., how far off the predicted close was from what actually happened.
        /// </summary>
        public decimal? ErrorPercent { get; set; }
    }

    // ----- Models matching NSE's historical data API JSON shape -----

    internal class NseHistoricalResponse
    {
        [JsonPropertyName("data")]
        public List<NseHistoricalDataPoint>? Data { get; set; }
    }

    internal class NseHistoricalDataPoint
    {
        [JsonPropertyName("CH_TIMESTAMP")]
        public string? Date { get; set; }

        [JsonPropertyName("CH_CLOSING_PRICE")]
        public decimal? ClosingPrice { get; set; }
    }

    // ----- Models matching Yahoo Finance's chart API JSON shape -----

    internal class YahooChartResponse
    {
        [JsonPropertyName("chart")]
        public YahooChart? Chart { get; set; }
    }

    internal class YahooChart
    {
        [JsonPropertyName("result")]
        public List<YahooChartResult>? Result { get; set; }

        [JsonPropertyName("error")]
        public YahooChartError? Error { get; set; }
    }

    internal class YahooChartError
    {
        [JsonPropertyName("code")]
        public string? Code { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }
    }

    internal class YahooChartResult
    {
        [JsonPropertyName("timestamp")]
        public List<long>? Timestamp { get; set; }

        [JsonPropertyName("indicators")]
        public YahooIndicators? Indicators { get; set; }

        [JsonPropertyName("meta")]
        public YahooChartMeta? Meta { get; set; }
    }

    internal class YahooChartMeta
    {
        [JsonPropertyName("symbol")]
        public string? Symbol { get; set; }

        [JsonPropertyName("longName")]
        public string? LongName { get; set; }

        [JsonPropertyName("shortName")]
        public string? ShortName { get; set; }
    }

    internal class YahooIndicators
    {
        [JsonPropertyName("quote")]
        public List<YahooQuote>? Quote { get; set; }

        [JsonPropertyName("adjclose")]
        public List<YahooAdjClose>? AdjClose { get; set; }
    }

    internal class YahooQuote
    {
        [JsonPropertyName("close")]
        public List<decimal?>? Close { get; set; }
    }

    internal class YahooAdjClose
    {
        [JsonPropertyName("adjclose")]
        public List<decimal?>? AdjClose { get; set; }
    }
}
