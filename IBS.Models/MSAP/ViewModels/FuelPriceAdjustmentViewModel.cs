using System.Text.Json.Serialization;
using IBS.Models.MSAP.Enums;

namespace IBS.Models.MSAP.ViewModels
{
    public class FuelPriceAdjustmentRowViewModel
    {
        public int RowNumber { get; set; }
        public RateTableKind RateKind { get; set; } = RateTableKind.BAF;
        public int CustomerId { get; set; }
        public string CustomerCode { get; set; } = "";
        public string CustomerName { get; set; } = "";
        public int PortId { get; set; }
        public string PortName { get; set; } = "";
        public int TerminalId { get; set; }
        public string TerminalName { get; set; } = "";
        public int ServiceId { get; set; }
        public string ServiceName { get; set; } = "";
        public string? VesselType { get; set; }
        public decimal FuelFactorLiters { get; set; }
        public int? BaselineRateId { get; set; }
        public DateOnly? BaselineDate { get; set; }
        public decimal BaselineAmount { get; set; }
        public int? ExistingRateId { get; set; }
        public decimal DeltaAmount { get; set; }
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public decimal ProposedAmount { get; set; }
        public bool Selected { get; set; } = true;
        public bool IsManuallyEdited { get; set; }
    }

    public class FuelPriceAdjustmentViewModel
    {
        public FuelPriceAdjustment Adjustment { get; set; } = null!;
        public List<FuelPriceAdjustmentRowViewModel> Rows { get; set; } = [];
        public decimal PriorCumulativePerLiter { get; set; }
        public bool IsRevisionMode { get; set; }
        public bool CanEdit { get; set; }
        public bool CanApprove { get; set; }
        public bool CanReviewTickets { get; set; }
        public bool ImpactLimitReached { get; set; }
        public List<TicketChargeReviewViewModel> AffectedUnbilledTickets { get; set; } = [];
        public int BilledTicketImpactCount { get; set; }
        public List<string> BilledTicketSample { get; set; } = [];
    }

    public class FuelPriceCreateDraftRequest
    {
        public DateOnly EffectiveDate { get; set; }
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public decimal PriceChangePerLiter { get; set; }
        public string? Remarks { get; set; }
    }

    public class FuelPriceReviewActionRequest
    {
        public Guid Id { get; set; }
        public DateOnly EffectiveDate { get; set; }
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public decimal PriceChangePerLiter { get; set; }
        public string? Remarks { get; set; }
        public bool IsRevision { get; set; }
        public List<FuelPriceRowEditInput> Rows { get; set; } = [];
    }

    public class FuelPriceRowEditInput
    {
        public int RowNumber { get; set; }
        public bool Selected { get; set; }
        [JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
        public decimal ProposedAmount { get; set; }
    }

    public class FuelBannerViewModel
    {
        public bool ShowTuesdayBanner { get; set; }
        public DateOnly DueTuesdayDate { get; set; }
        public DateOnly? LastApprovedDate { get; set; }
        public decimal? LastApprovedDelta { get; set; }
        public decimal CurrentCumulativePerLiter { get; set; }
        public Guid? ActiveDraftId { get; set; }
        public DateOnly? ActiveDraftDate { get; set; }
        public decimal? ActiveDraftDelta { get; set; }
        public int OptedInRateCount { get; set; }
        public List<FuelPriceAdjustment> RecentAdjustments { get; set; } = [];
    }
}
