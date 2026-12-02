using IBS.Models.MSAP.Enums;

namespace IBS.Models.MSAP.ViewModels
{
    public class RateEditorViewModel
    {
        public Guid? Id { get; set; }
        public RateTableKind Kind { get; set; } = RateTableKind.Tariff;
        public DateOnly AsOfDate { get; set; }
        public List<RateUploadRowViewModel> Rows { get; set; } = [];
        public List<RateReferenceViewModel> Customers { get; set; } = [];
        public List<RateReferenceViewModel> Ports { get; set; } = [];
        public List<RateReferenceViewModel> Terminals { get; set; } = [];
        public List<RateReferenceViewModel> Services { get; set; } = [];
        public int? SelectedCustomerId { get; set; }
        public int? SelectedPortId { get; set; }
        public int? SelectedTerminalId { get; set; }
        public int? SelectedServiceId { get; set; }
        public string? SelectedVesselType { get; set; }
        public decimal? InitialAmount { get; set; }
        public string Mode { get; set; } = "single";
        public int? ScheduleId { get; set; }
        public string? ScheduleLabel { get; set; }
        public string? ReturnUrl { get; set; }
        public List<RateEditorCombinedRowViewModel> CombinedRows { get; set; } = [];
    }
}
