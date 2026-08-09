using Microsoft.EntityFrameworkCore;
using Stock.Data;
using Stock.Models;

namespace Stock.Services
{
    public interface IPredictionHistoryService
    {
        Task SaveAsync(StockPredictionViewModel result);

        Task<List<PredictionHistory>> GetRecentAsync(string? companySymbol = null, int take = 20);

        /// <summary>
        /// Returns the distinct company symbols (with their most recently known company name,
        /// if available) that have previously been predicted and saved to the database, ordered
        /// alphabetically by symbol. Used to let users quickly pick a previously-searched symbol.
        /// </summary>
        Task<List<SavedCompanySymbol>> GetSavedSymbolsAsync();
    }

    /// <summary>
    /// Persists stock prediction results (headline prediction + per-model comparison forecasts)
    /// to SQL Server via EF Core, for historical auditing and later accuracy analysis.
    ///
    /// Records are keyed by company symbol + trading day (the last known closing price date).
    /// Once that trading day is in the past, the record is treated as immutable historical data
    /// and is never modified again. If a record for the current trading day already exists, it
    /// is refreshed in place, but only forecast days that are still today or in the future are
    /// overwritten - forecast days that have already passed are preserved as originally recorded.
    /// </summary>
    public class PredictionHistoryService : IPredictionHistoryService
    {
        private readonly StockDbContext _dbContext;
        private readonly ILogger<PredictionHistoryService> _logger;

        public PredictionHistoryService(StockDbContext dbContext, ILogger<PredictionHistoryService> logger)
        {
            _dbContext = dbContext;
            _logger = logger;
        }

        public async Task SaveAsync(StockPredictionViewModel result)
        {
            if (!result.HasResult || string.IsNullOrWhiteSpace(result.CompanySymbol))
            {
                return;
            }

            try
            {
                var today = DateTime.UtcNow.Date;
                var lastCloseDate = result.HistoricalPrices.Count > 0 ? result.HistoricalPrices[^1].Date.Date : (DateTime?)null;
                var symbol = result.CompanySymbol.Trim().ToUpperInvariant();

                // Look for an existing prediction for the same symbol and trading day
                // (identified by the last known closing price date) to update in place,
                // instead of inserting a new duplicate row for the same day.
                var existing = await _dbContext.PredictionHistories
                    .Include(p => p.ModelResults)
                        .ThenInclude(m => m.ForecastDays)
                    .FirstOrDefaultAsync(p => p.CompanySymbol == symbol && p.LastCloseDate == lastCloseDate);

                if (existing != null)
                {
                    // Once the trading day this record was created for has passed, it is
                    // considered finalized historical data and must never be changed again.
                    if (existing.LastCloseDate.HasValue && existing.LastCloseDate.Value < today)
                    {
                        _logger.LogInformation(
                            "Skipping update for {Symbol} - trading day {Date} has already passed; historical record is immutable.",
                            symbol, existing.LastCloseDate.Value);
                        return;
                    }

                    existing.RequestedAtUtc = DateTime.UtcNow;
                    existing.CompanyName = result.CompanyName;
                    existing.LastClose = result.LastClose;

                    // The headline prediction reflects the next trading day's forecast. Only
                    // overwrite it if that forecast date is still in the future - if it's for
                    // today (or already passed), the originally recorded value is preserved.
                    if (!result.PredictedDate.HasValue || result.PredictedDate.Value.Date > today)
                    {
                        existing.PrimaryModelUsed = result.ModelUsed;
                        existing.PrimaryPredictedClose = result.PredictedNextClose;
                        existing.PrimaryPredictedDate = result.PredictedDate;
                    }

                    MergeModelResults(existing, result.ModelComparisons, today);
                }
                else
                {
                    var entity = new PredictionHistory
                    {
                        CompanySymbol = symbol,
                        CompanyName = result.CompanyName,
                        RequestedAtUtc = DateTime.UtcNow,
                        LastClose = result.LastClose,
                        LastCloseDate = lastCloseDate,
                        PrimaryModelUsed = result.ModelUsed,
                        PrimaryPredictedClose = result.PredictedNextClose,
                        PrimaryPredictedDate = result.PredictedDate
                    };

                    foreach (var comparison in result.ModelComparisons)
                    {
                        entity.ModelResults.Add(BuildModelResult(comparison));
                    }

                    _dbContext.PredictionHistories.Add(entity);
                }

                await _dbContext.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                // Persisting history is best-effort and should never break the prediction
                // flow itself if the database is unavailable.
                _logger.LogError(ex, "Failed to save prediction history for symbol {Symbol}", result.CompanySymbol);
            }
        }

        /// <summary>
        /// Updates an existing prediction's per-model results, preserving forecast days that
        /// have already passed (which represent finalized predictions for days that have
        /// already occurred) and only replacing forecast days for today or future dates with
        /// the freshly computed values.
        /// </summary>
        private void MergeModelResults(PredictionHistory existing, List<ModelForecast> comparisons, DateTime today)
        {
            foreach (var comparison in comparisons)
            {
                var existingModelResult = existing.ModelResults.FirstOrDefault(m => m.ModelName == comparison.Name);

                if (existingModelResult == null)
                {
                    existing.ModelResults.Add(BuildModelResult(comparison));
                    continue;
                }

                existingModelResult.Error = comparison.Error;

                // Preserve forecast days for today and any day already passed; only forecast
                // days strictly in the future are removed and replaced with fresh values.
                var futureDaysToRemove = existingModelResult.ForecastDays.Where(d => d.ForecastDate.Date > today).ToList();

                foreach (var day in futureDaysToRemove)
                {
                    existingModelResult.ForecastDays.Remove(day);
                    _dbContext.PredictionForecastDays.Remove(day);
                }

                foreach (var newDay in comparison.Forecast.Where(d => d.Date.Date > today))
                {
                    existingModelResult.ForecastDays.Add(new PredictionForecastDay
                    {
                        ForecastDate = newDay.Date,
                        PredictedClose = newDay.Close
                    });
                }
            }

            // Remove any model results present previously but absent from the new comparisons
            // (shouldn't normally happen, but keeps the record consistent).
            var comparisonNames = comparisons.Select(c => c.Name).ToHashSet();
            var staleModelResults = existing.ModelResults.Where(m => !comparisonNames.Contains(m.ModelName)).ToList();
            foreach (var stale in staleModelResults)
            {
                existing.ModelResults.Remove(stale);
                _dbContext.PredictionModelResults.Remove(stale);
            }
        }

        private static PredictionModelResult BuildModelResult(ModelForecast comparison)
        {
            var modelResult = new PredictionModelResult
            {
                ModelName = comparison.Name,
                Error = comparison.Error
            };

            foreach (var day in comparison.Forecast)
            {
                modelResult.ForecastDays.Add(new PredictionForecastDay
                {
                    ForecastDate = day.Date,
                    PredictedClose = day.Close
                });
            }

            return modelResult;
        }

        public async Task<List<PredictionHistory>> GetRecentAsync(string? companySymbol = null, int take = 20)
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

            return await query
                .OrderByDescending(p => p.RequestedAtUtc)
                .Take(take)
                .ToListAsync();
        }

        public async Task<List<SavedCompanySymbol>> GetSavedSymbolsAsync()
        {
            var grouped = await _dbContext.PredictionHistories
                .GroupBy(p => p.CompanySymbol)
                .Select(g => new
                {
                    CompanySymbol = g.Key,
                    CompanyName = g.OrderByDescending(p => p.RequestedAtUtc)
                        .Select(p => p.CompanyName)
                        .FirstOrDefault()
                })
                .OrderBy(g => g.CompanySymbol)
                .ToListAsync();

            return grouped
                .Select(g => new SavedCompanySymbol { CompanySymbol = g.CompanySymbol, CompanyName = g.CompanyName })
                .ToList();
        }
    }
}