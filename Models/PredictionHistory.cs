using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Stock.Models
{
    /// <summary>
    /// Represents a single stock prediction request/run, persisted for historical auditing
    /// and later analysis of model accuracy over time.
    /// </summary>
    public class PredictionHistory
    {
        [Key]
        public int Id { get; set; }

        [Required]
        [MaxLength(20)]
        public string CompanySymbol { get; set; } = string.Empty;

        [MaxLength(200)]
        public string? CompanyName { get; set; }

        public DateTime RequestedAtUtc { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal? LastClose { get; set; }

        public DateTime? LastCloseDate { get; set; }

        [MaxLength(200)]
        public string? PrimaryModelUsed { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal? PrimaryPredictedClose { get; set; }

        public DateTime? PrimaryPredictedDate { get; set; }

        public List<PredictionModelResult> ModelResults { get; set; } = new();
    }

    /// <summary>
    /// A single algorithm's 5-day forecast output for a given prediction request, allowing
    /// side-by-side comparison of different models' historical accuracy.
    /// </summary>
    public class PredictionModelResult
    {
        [Key]
        public int Id { get; set; }

        public int PredictionHistoryId { get; set; }

        [ForeignKey(nameof(PredictionHistoryId))]
        public PredictionHistory? PredictionHistory { get; set; }

        [Required]
        [MaxLength(200)]
        public string ModelName { get; set; } = string.Empty;

        [MaxLength(500)]
        public string? Error { get; set; }

        public List<PredictionForecastDay> ForecastDays { get; set; } = new();
    }

    /// <summary>
    /// A single forecasted day's closing price for a given model result.
    /// </summary>
    public class PredictionForecastDay
    {
        [Key]
        public int Id { get; set; }

        public int PredictionModelResultId { get; set; }

        [ForeignKey(nameof(PredictionModelResultId))]
        public PredictionModelResult? PredictionModelResult { get; set; }

        public DateTime ForecastDate { get; set; }

        [Column(TypeName = "decimal(18,2)")]
        public decimal PredictedClose { get; set; }
    }
}
