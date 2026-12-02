using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace IBS.Models.MSAP
{
    public class FuelPriceAdjustment
    {
        [Key]
        public Guid FuelPriceAdjustmentId { get; set; } = Guid.NewGuid();

        [MaxLength(20)]
        public string Company { get; set; } = "MMSI";

        public DateOnly EffectiveDate { get; set; }

        public decimal PriceChangePerLiter { get; set; }

        public decimal CumulativePerLiter { get; set; }

        [MaxLength(500)]
        public string? Remarks { get; set; }

        public int Revision { get; set; } = 1;

        [MaxLength(450)]
        public string CreatedByUserId { get; set; } = "";

        [MaxLength(255)]
        public string CreatedBy { get; set; } = "";

        [Column(TypeName = "timestamp without time zone")]
        public DateTime CreatedAt { get; set; }

        [MaxLength(450)]
        public string? ApprovedByUserId { get; set; }

        [MaxLength(255)]
        public string? ApprovedBy { get; set; }

        [Column(TypeName = "timestamp without time zone")]
        public DateTime? ApprovedAt { get; set; }

        [MaxLength(255)]
        public string? UpdatedBy { get; set; }

        [Column(TypeName = "timestamp without time zone")]
        public DateTime? UpdatedAt { get; set; }

        public int AffectedRowCount { get; set; }

        [Column(TypeName = "jsonb")]
        public string RowsJson { get; set; } = "[]";

        [NotMapped]
        public string Status => ApprovedAt.HasValue
            ? (Revision > 1 ? $"Approved (Rev {Revision})" : "Approved")
            : "Draft";
    }
}
