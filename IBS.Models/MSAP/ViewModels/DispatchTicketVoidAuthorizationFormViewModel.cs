namespace IBS.Models.MSAP.ViewModels
{
    public class DispatchTicketVoidAuthorizationFormViewModel
    {
        public int DispatchTicketId { get; set; }

        public string DispatchNumber { get; set; } = string.Empty;

        public int? CustomerOrderSlipId { get; set; }

        public string? COSNumber { get; set; }

        public string FormReference { get; set; } = string.Empty;

        public DateTime GeneratedAt { get; set; }

        public string PreparedBy { get; set; } = string.Empty;

        public string TicketStatus { get; set; } = string.Empty;

        public bool IsFinalizedPeriod { get; set; }

        public string PeriodStatusLabel { get; set; } = "Open Period";

        public string AccountingPeriodLabel { get; set; } = string.Empty;

        public DateOnly TicketDate { get; set; }

        public string ServiceWindowDisplay { get; set; } = "—";

        public decimal? RawDurationHours { get; set; }

        public decimal TotalHours { get; set; }

        public string CustomerName { get; set; } = "—";

        public string VesselName { get; set; } = "—";

        public string? VoyageNumber { get; set; }

        public string PortTerminal { get; set; } = "—";

        public string TugboatName { get; set; } = "—";

        public bool IsSubcon { get; set; }

        public string? ProviderName { get; set; }

        public string ServiceName { get; set; } = "—";

        public decimal BasicNetRevenue { get; set; }

        public decimal BafNetRevenue { get; set; }

        public decimal TotalNetRevenue { get; set; }

        public decimal SbmaShareAmount { get; set; }

        public decimal ApOtherTugs { get; set; }

        public List<DispatchTicketVarianceRow> VarianceRows { get; set; } = [];

        public List<string> AffectedReports { get; set; } = [];

        public List<DispatchTicketCascadeRow> CascadeRows { get; set; } = [];

        public List<string> RequiredUnwindSteps { get; set; } = [];

        public bool HasCriticalCascade => CascadeRows.Any(r => r.IsBlocker);
    }

    public class DispatchTicketVarianceRow
    {
        public string Label { get; set; } = string.Empty;

        public string CurrentValue { get; set; } = "₱0.00";

        public string AfterVoidValue { get; set; } = "₱0.00";

        public string Variance { get; set; } = "₱0.00";

        public bool IsTotal { get; set; }
    }

    public class DispatchTicketCascadeRow
    {
        public string Area { get; set; } = string.Empty;

        public string Reference { get; set; } = "—";

        public string Status { get; set; } = "None";

        public string ImpactSummary { get; set; } = string.Empty;

        public bool IsBlocker { get; set; }
    }
}
