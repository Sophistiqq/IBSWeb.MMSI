namespace IBS.Models.MSAP.ViewModels
{
    public class OtherTugChargeAuthorizationFormViewModel
    {
        public int OtherTugChargeId { get; set; }

        public int CustomerOrderSlipId { get; set; }

        public string FormReference { get; set; } = string.Empty;

        public DateTime GeneratedAt { get; set; }

        public string PreparedBy { get; set; } = string.Empty;

        public int CurrentRevision { get; set; }

        public int ProposedRevision { get; set; }

        public bool IsFinalizedPeriod { get; set; }

        public string PeriodStatusLabel { get; set; } = "Open Period";

        public string ProviderName { get; set; } = string.Empty;

        public string ProviderReference { get; set; } = string.Empty;

        public DateOnly DocumentDate { get; set; }

        public bool IncludesVat { get; set; }

        public string? OwnerVatType { get; set; }

        public string? Remarks { get; set; }

        public string ChargePreparedByName { get; set; } = string.Empty;

        public DateTime ChargeUpdatedAt { get; set; }

        public string? ChargeConfirmedByName { get; set; }

        public DateTime? ChargeConfirmedAt { get; set; }

        public string? CosNumber { get; set; }

        public string CustomerName { get; set; } = "—";

        public string VesselName { get; set; } = "—";

        public string PortTerminal { get; set; } = "—";

        public List<OtherTugChargeAuthorizationLineRow> Lines { get; set; } = [];

        public decimal TotalAllocatedAmount { get; set; }

        public decimal RecognizedGross { get; set; }

        public decimal RecognizedNet { get; set; }

        public decimal RecognizedInputVat { get; set; }
    }

    public class OtherTugChargeAuthorizationLineRow
    {
        public string CosNumber { get; set; } = "—";

        public string TicketNumber { get; set; } = string.Empty;

        public string TugboatName { get; set; } = "—";

        public string ServiceName { get; set; } = "—";

        public DateOnly? ServiceDate { get; set; }

        public decimal Amount { get; set; }
    }
}
