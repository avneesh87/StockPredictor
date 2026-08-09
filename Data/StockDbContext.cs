using Microsoft.EntityFrameworkCore;
using Stock.Models;

namespace Stock.Data
{
    /// <summary>
    /// EF Core database context used to persist historical stock prediction runs to SQL Server.
    /// </summary>
    public class StockDbContext : DbContext
    {
        public StockDbContext(DbContextOptions<StockDbContext> options)
            : base(options)
        {
        }

        public DbSet<PredictionHistory> PredictionHistories => Set<PredictionHistory>();

        public DbSet<PredictionModelResult> PredictionModelResults => Set<PredictionModelResult>();

        public DbSet<PredictionForecastDay> PredictionForecastDays => Set<PredictionForecastDay>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<PredictionHistory>()
                .HasMany(p => p.ModelResults)
                .WithOne(m => m.PredictionHistory!)
                .HasForeignKey(m => m.PredictionHistoryId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<PredictionModelResult>()
                .HasMany(m => m.ForecastDays)
                .WithOne(f => f.PredictionModelResult!)
                .HasForeignKey(f => f.PredictionModelResultId)
                .OnDelete(DeleteBehavior.Cascade);

            modelBuilder.Entity<PredictionHistory>()
                .HasIndex(p => new { p.CompanySymbol, p.RequestedAtUtc });
        }
    }
}
