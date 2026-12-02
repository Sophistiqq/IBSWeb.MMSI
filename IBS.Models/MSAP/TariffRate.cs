using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using IBS.Models.MSAP.MasterFile;
using Microsoft.AspNetCore.Mvc.Rendering;

namespace IBS.Models.MSAP
{
    public class TariffRate
    {
        [Key]
        public int TariffRateId { get; set; }

        public DateOnly AsOfDate { get; set; }

        public int CustomerId { get; set; }

        [ForeignKey(nameof(CustomerId))]
        public Customer Customer { get; set; } = null!;

        public int PortId { get; set; }

        [ForeignKey(nameof(PortId))]
        public Port Port { get; set; } = null!;

        public int TerminalId { get; set; }

        [ForeignKey(nameof(TerminalId))]
        public Terminal Terminal { get; set; } = null!;

        public int ServiceId { get; set; }

        [ForeignKey(nameof(ServiceId))]
        public Service Service { get; set; } = null!;

        [MaxLength(20)]
        [Column(TypeName = "varchar(20)")]
        public string? VesselType { get; set; }

        public decimal Dispatch { get; set; }

        public decimal? FuelFactorLiters { get; set; }

        public bool SplitAcrossScheduleTickets { get; set; }

        public string? ApprovedBy { get; set; }
        [Column(TypeName = "timestamp without time zone")]
        public DateTime? ApprovedAt { get; set; }

        public string? CreatedBy { get; set; }

        [Column(TypeName = "timestamp without time zone")]
        public DateTime? CreatedDate { get; set; }

        public string? UpdateBy { get; set; }

        [Column(TypeName = "timestamp without time zone")]
        public DateTime? UpdateDate { get; set; }

        public decimal DispatchDiscount { get; set; }

        #region -- Select Lists --

        [NotMapped]
        public List<SelectListItem>? Customers { get; set; }

        [NotMapped]
        public List<SelectListItem>? Ports { get; set; }

        [NotMapped]
        public List<SelectListItem>? Services { get; set; }

        [NotMapped]
        public List<SelectListItem>? Terminals { get; set; }

        #endregion
    }
}
