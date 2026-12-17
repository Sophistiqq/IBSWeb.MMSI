namespace IBS.Models.MSAP.ViewModels
{
    public class BillingAdjustmentAuthorizationFormViewModel
    {
        public int MsapBillingId { get; set; }

        public string MsapBillingNumber { get; set; } = string.Empty;

        public string? BafBillingNumber { get; set; }

        public string FormReference { get; set; } = string.Empty;

        public DateTime GeneratedAt { get; set; }

        public string PreparedBy { get; set; } = string.Empty;

        public string Mode { get; set; } = "adjust";

        public bool IsReopenMode => string.Equals(Mode, "reopen", StringComparison.OrdinalIgnoreCase);

        public bool IsFinalizedPeriod { get; set; }

        public string PeriodStatusLabel { get; set; } = "Open Period";

        public DateOnly BillingDate { get; set; }

        public string CustomerName { get; set; } = string.Empty;

        public string BillToName { get; set; } = string.Empty;

        public string VesselName { get; set; } = string.Empty;

        public string? VoyageNumber { get; set; }

        public string PortName { get; set; } = string.Empty;

        public string TerminalName { get; set; } = string.Empty;

        public string? COSNumber { get; set; }

        public int CurrentRevision { get; set; }

        public int ProposedRevision { get; set; }

        public string? TriggerLabel { get; set; }

        public string? TriggerRemarks { get; set; }

        public string? Reason { get; set; }

        public bool HasProposedChanges { get; set; }

        public List<BillingAdjustmentChangeRow> Changes { get; set; } = [];

        public List<BillingAdjustmentTicketRow> Tickets { get; set; } = [];

        public List<string> SubconMarginWarnings { get; set; } = [];

        public decimal CurrentBasicGross { get; set; }

        public decimal ProposedBasicGross { get; set; }

        public decimal CurrentBafGross { get; set; }

        public decimal ProposedBafGross { get; set; }

        public decimal CurrentDiscount { get; set; }

        public decimal ProposedDiscount { get; set; }

        public decimal CurrentNetTotal { get; set; }

        public decimal ProposedNetTotal { get; set; }

        public decimal NetVariance => ProposedNetTotal - CurrentNetTotal;

        public decimal? NetVariancePercent => CurrentNetTotal > 0m
            ? Math.Round((NetVariance / CurrentNetTotal) * 100m, 2)
            : null;
    }

    public class BillingAdjustmentChangeRow
    {
        public string Label { get; set; } = string.Empty;

        public string Before { get; set; } = "—";

        public string After { get; set; } = "—";

        public string? Delta { get; set; }

        public bool IsTotal { get; set; }
    }

    public class BillingAdjustmentTicketRow
    {
        public string DispatchNumber { get; set; } = string.Empty;

        public string TugboatName { get; set; } = string.Empty;

        public string ServiceName { get; set; } = string.Empty;

        public decimal TotalHours { get; set; }

        public string CurrentBasicBasis { get; set; } = "Per hour";

        public string ProposedBasicBasis { get; set; } = "Per hour";

        public decimal CurrentBasicRate { get; set; }

        public decimal ProposedBasicRate { get; set; }

        public string CurrentBafBasis { get; set; } = "Per hour";

        public string ProposedBafBasis { get; set; } = "Per hour";

        public decimal CurrentBafRate { get; set; }

        public decimal ProposedBafRate { get; set; }

        public decimal CurrentNet { get; set; }

        public decimal ProposedNet { get; set; }

        public bool IsChanged { get; set; }

        public bool IsSubcon { get; set; }

        public bool IsBelowSubconCost { get; set; }
    }
}
