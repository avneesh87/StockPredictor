using Microsoft.EntityFrameworkCore;
using Stock.Data;
using Stock.Models;

namespace Stock.Services
{
    public interface IPredictionAccuracyService
    {
        Task<List<PredictionAccuracyRow>> GetAccuracyAsync(string? companySymbol = null, int take = 200);
    }

    /// <summary>
    /// Combines previously stored predictions (per model, per forecast day) with the actual
    /// closing price once it becomes available, computing both the predicted and actual %
    /// change versus the last known close at prediction time, so forecast accuracy can be
    /// reviewed over time.
    /// </summary>
    public class PredictionAccuracyService : IPredictionAccuracyService
    {
        private readonly StockDbContext _dbContext;
        private readonly IStockPredictionService _stockPredictionService;
        private readonly ILogger<PredictionAccuracyService> _logger;

        public PredictionAccuracyService(
            StockDbContext dbContext,
            IStockPredictionService stockPredictionService,
            ILogger<PredictionAccuracyService> logger)
        {
            _dbContext = dbContext;
            _stockPredictionService = stockPredictionService;
            _logger = logger;
        }

        public async Task<List<PredictionAccuracyRow>> GetAccuracyAsync(string? companySymbol = null, int take = 200)
        {
            var query = _dbContext.PredictionHistories
                .Include(p => p.ModelResults)
                    .ThenInclude(m => m.ForecastDays)
                .AsQueryable();

            if (!string.IsNullOrWhiteSpace(companySymbol))
            {
                var symbol = companySymbol.Trim().ToUpperInvariant();
                query = query.Where(p => p.CompanySymbol == symbol);
            }

            var histories = await query
                .OrderByDescending(p => p.RequestedAtUtc)
                .Take(take)
                .ToListAsync();

            var rows = new List<PredictionAccuracyRow>();
            var actualQuotesCache = new Dictionary<string, List<StockQuote>>();
            var today = DateTime.UtcNow.Date;

            foreach (var history in histories)
            {
                if (!history.LastClose.HasValue)
                {
                    continue;
                }

                List<StockQuote> actualQuotes;
                if (!actualQuotesCache.TryGetValue(history.CompanySymbol, out actualQuotes!))
                {
                    try
                    {
                        actualQuotes = await _stockPredictionService.GetActualQuotesAsync(history.CompanySymbol);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Failed to fetch actual quotes for {Symbol} while computing accuracy", history.CompanySymbol);
                        actualQuotes = new List<StockQuote>();
                    }

                    actualQuotesCache[history.CompanySymbol] = actualQuotes;
                }

                foreach (var modelResult in history.ModelResults)
                {
                    foreach (var forecastDay in modelResult.ForecastDays.OrderBy(d => d.ForecastDate))
                    {
                        // Only show days that have already occurred (or are today), since the
                        // actual closing price isn't known yet for future dates.
                        if (forecastDay.ForecastDate.Date > today)
                        {
                            continue;
                        }

                        var actual = actualQuotes.FirstOrDefault(q => q.Date.Date == forecastDay.ForecastDate.Date);

                        // For today's forecast date, only show it once the market has closed
                        // and the actual closing price is available (Yahoo Finance only returns
                        // a finalized close for the current day after market close). Skip it
                        // entirely until then, rather than showing a premature "Pending" row.
                        if (forecastDay.ForecastDate.Date == today && actual == null)
                        {
                            continue;
                        }

                        var predictedChangePercent = Math.Round(
                            ((forecastDay.PredictedClose - history.LastClose.Value) / history.LastClose.Value) * 100, 2);

                        decimal? actualChangePercent = null;
                        decimal? errorPercent = null;

                        if (actual != null)
                        {
                            actualChangePercent = Math.Round(
                                ((actual.Close - history.LastClose.Value) / history.LastClose.Value) * 100, 2);

                            errorPercent = actual.Close != 0
                                ? Math.Round(((forecastDay.PredictedClose - actual.Close) / actual.Close) * 100, 2)
                                : null;
                        }

                        rows.Add(new PredictionAccuracyRow
                        {
                            CompanySymbol = history.CompanySymbol,
                            CompanyName = history.CompanyName,
                            ModelName = modelResult.ModelName,
                            BaseLastClose = history.LastClose.Value,
                            ForecastDate = forecastDay.ForecastDate,
                            PredictedClose = forecastDay.PredictedClose,
                            PredictedChangePercent = predictedChangePercent,
                            ActualClose = actual?.Close,
                            ActualChangePercent = actualChangePercent,
                            ErrorPercent = errorPercent
                        });
                    }
                }
            }

            return rows
                .OrderByDescending(r => r.ForecastDate)
                .ThenBy(r => r.CompanySymbol)
                .ThenBy(r => r.ModelName)
                .ToList();
        }
    }
}
