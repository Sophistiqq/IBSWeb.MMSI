using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;
using IBS.Models.MSAP.MasterFile;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace IBS.Models.MSAP
{
    public class Billing : BaseEntity
    {
        [Key]
        [Column("RECID")]
        public int MsapBillingId { get; set; }

        [Column("NUMBER", TypeName = "varchar(10)")]
        public string MsapBillingNumber
        {
            get => _billingNumber;
            set => _billingNumber = value.Trim();
        }

        private string _billingNumber = null!;

        [Column("DATE")]
        public DateOnly Date { get; set; }

        public string Status { get; set; } = null!;

        [BindNever, JsonIgnore]
        public int Revision { get; set; } = 1;

        [BindNever, JsonIgnore]
        public int? ReviewedRevision { get; set; }

        [BindNever, JsonIgnore]
        public string? ReviewedByUserId { get; set; }

        [BindNever, JsonIgnore]
        public ApplicationUser? ReviewedByUser { get; set; }

        [BindNever, JsonIgnore]
        [Column(TypeName = "timestamp without time zone")]
        public DateTime? ReviewedAt { get; set; }

        [BindNever, JsonIgnore]
        public string? RejectedByUserId { get; set; }

        [BindNever, JsonIgnore]
        public ApplicationUser? RejectedByUser { get; set; }

        [BindNever, JsonIgnore]
        [Column(TypeName = "timestamp without time zone")]
        public DateTime? RejectedAt { get; set; }

        [BindNever, JsonIgnore]
        [Column(TypeName = "varchar(500)")]
        [MaxLength(500)]
        public string? RejectionReason { get; set; }

        public const string PendingAuthorizationAttachment = "__PENDING_AUTHORIZATION__";

        [BindNever, JsonIgnore]
        [Column(TypeName = "varchar(500)")]
        [MaxLength(500)]
        public string? AdjustmentAttachmentUrl { get; set; }

        [NotMapped]
        public bool IsPendingAuthorizationUpload => string.Equals(AdjustmentAttachmentUrl, PendingAuthorizationAttachment, StringComparison.Ordinal);

        public bool DiscountOnTariff { get; set; } = true;

        public bool DiscountOnBaf { get; set; } = true;

        [Column(TypeName = "varchar(20)")]
        [MaxLength(20)]
        public string DiscountType { get; set; } = "Percentage";

        [Column(TypeName = "numeric(18,4)")]
        public decimal FlatDiscountTariff { get; set; }

        [Column(TypeName = "numeric(18,4)")]
        public decimal FlatDiscountBaf { get; set; }

        public bool IncludeSubconInDiscount { get; set; }

        public int? AgencyIncentiveRepresentativeId { get; set; }

        [JsonIgnore]
        public MsapRepresentative? AgencyIncentiveRepresentative { get; set; }

        [Column(TypeName = "varchar(120)")]
        [MaxLength(120)]
        public string? AgencyIncentiveName { get; set; }

        [Column(TypeName = "varchar(20)")]
        [MaxLength(20)]
        public string? AgencyIncentiveMode { get; set; }

        [Column(TypeName = "varchar(30)")]
        [MaxLength(30)]
        public string? AgencyIncentiveBase { get; set; }

        [Column(TypeName = "numeric(18,4)")]
        public decimal AgencyIncentiveRate { get; set; }

        [Column(TypeName = "numeric(18,2)")]
        public decimal AgencyIncentiveAmount { get; set; }

        public int? AgentCommissionRepresentativeId { get; set; }

        [JsonIgnore]
        public MsapRepresentative? AgentCommissionRepresentative { get; set; }

        [Column(TypeName = "varchar(120)")]
        [MaxLength(120)]
        public string? AgentCommissionName { get; set; }

        [Column(TypeName = "varchar(20)")]
        [MaxLength(20)]
        public string? AgentCommissionMode { get; set; }

        [Column(TypeName = "varchar(30)")]
        [MaxLength(30)]
        public string? AgentCommissionBase { get; set; }

        [Column(TypeName = "numeric(18,4)")]
        public decimal AgentCommissionRate { get; set; }

        [Column(TypeName = "numeric(18,2)")]
        public decimal AgentCommissionAmount { get; set; }

        [BindNever, JsonIgnore]
        public int? ApprovedRevision { get; set; }

        [BindNever, JsonIgnore]
        public string? ApprovedByUserId { get; set; }

        [BindNever, JsonIgnore]
        public ApplicationUser? ApprovedByUser { get; set; }

        [BindNever, JsonIgnore]
        [Column(TypeName = "timestamp without time zone")]
        public DateTime? ApprovedAt { get; set; }

        [BindNever]
        public int? BasicBillingId { get; set; }

        [BindNever, JsonIgnore]
        public Billing? BasicBilling { get; set; }

        [BindNever, JsonIgnore]
        public Billing? BafBilling { get; set; }

        [NotMapped]
        public bool SeparateBaf { get; set; }

        [NotMapped]
        public string? BafBillingNumber { get; set; }

        [NotMapped]
        public string? SuggestedBirNumber { get; set; }

        public bool IsUndocumented { get; set; }

        [Column("CUSTNO", TypeName = "varchar(10)")]
        public string BilledTo { get; set; } = null!;

        public string? VoyageNumber
        {
            get => _voyageNumber;
            set => _voyageNumber = value?.Trim();
        }

        private string? _voyageNumber;

        [Column(TypeName = "varchar(20)")]
        public string? COSNumber
        {
            get => _cosNumber;
            set => _cosNumber = value?.Trim();
        }

        private string? _cosNumber;

        [Column("AMOUNT", TypeName = "numeric(18,4)")]
        public decimal Amount { get; set; }

        [Column(TypeName = "numeric(18,4)")]
        public decimal AmountPaid { get; set; }

        [Column(TypeName = "numeric(18,4)")]
        public decimal Balance { get; set; }

        public bool IsPaid { get; set; }

        public decimal DispatchAmount { get; set; }

        public decimal BAFAmount { get; set; }

        public bool IsPrincipal { get; set; }

        [Column("CUSTNO_FK")] // Keeping CustomerId but noting it links to CUSTNO logic
        public int CustomerId { get; set; }
        [ForeignKey(nameof(CustomerId))]
        public Customer Customer { get; set; } = null!;

        public int? PrincipalId { get; set; }
        [ForeignKey(nameof(PrincipalId))]
        public Principal? Principal { get; set; }

        [Column("VESSELNUM")]
        public int VesselId { get; set; }
        [ForeignKey(nameof(VesselId))]
        public Vessel Vessel { get; set; } = null!;

        [Column("PORTNUM")]
        public int PortId { get; set; }
        [ForeignKey(nameof(PortId))]
        public Port Port { get; set; } = null!;

        [Column("TERMINAL")]
        public int TerminalId { get; set; }
        [ForeignKey(nameof(TerminalId))]
        public Terminal Terminal { get; set; } = null!;

        public decimal ApOtherTug { get; set; }

        [Column("VAT")]
        public bool IsVatable { get; set; }

        public bool IsVatInclusive { get; set; } = true;

        public bool PrintWht { get; set; }

        [Column("print_discount")]
        public bool PrintDiscount { get; set; }

        public bool IsPrinted { get; set; }

        [Column(TypeName = "numeric(18,4)")]
        public decimal Discount { get; set; }

        [Column(TypeName = "date")]
        public DateOnly DueDate { get; set; }

        [StringLength(15)]
        public string? Terms { get; set; }

        [Column("remarks")]
        [StringLength(500)]
        public string? Remarks { get; set; }

        [Column("billing_year")]
        public int Year { get; set; }

        [StringLength(20)]
        public string Company { get; set; } = string.Empty;

        #region ---Address Lines---

        [NotMapped]
        public string? AddressLine1 { get; set; }

        [NotMapped]
        public string? AddressLine2 { get; set; }

        [NotMapped]
        public string? AddressLine3 { get; set; }

        [NotMapped]
        public string? AddressLine4 { get; set; }

        [NotMapped]
        public List<string>? UniqueTugboats { get; set; }

        #endregion

        #region ---Select Lists---

        [NotMapped]
        public List<SelectListItem>? PaymentTerms { get; set; }

        [NotMapped]
        public List<SelectListItem>? Customers { get; set; }

        [NotMapped]
        public List<SelectListItem>? Vessels { get; set; }

        [NotMapped]
        public List<SelectListItem>? Ports { get; set; }

        [NotMapped]
        public List<SelectListItem>? Terminals { get; set; }

        [NotMapped]
        public List<SelectListItem>? UnbilledDispatchTickets { get; set; }

        [NotMapped]
        public List<string>? ToBillDispatchTickets { get; set; }

        [NotMapped]
        public Dictionary<int, decimal> BafRates { get; set; } = new();

        [NotMapped]
        public Dictionary<int, string> BafChargeTypes { get; set; } = new();

        [NotMapped]
        public List<DispatchTicket>? PaidDispatchTickets { get; set; }

        public int? CustomerOrderSlipId { get; set; }

        [ForeignKey(nameof(CustomerOrderSlipId))]
        public CustomerOrderSlip? CustomerOrderSlip { get; set; }

        [Column("CRNUM")]
        public int? CollectionId { get; set; }

        [ForeignKey(nameof(CollectionId))]
        public Collection? Collection { get; set; }

        public string? CollectionNumber { get; set; }

        [Column("unposted_by")]
        public string? UnpostedBy { get; set; }

        [Column("unposted_date")]
        public DateTime? UnpostedDate { get; set; }

        [Column("unpost_remarks")]
        public string? UnpostRemarks { get; set; }

        [Column(TypeName = "varchar(20)")]
        [MaxLength(20)]
        public string? PeriodStatus { get; set; }

        [NotMapped]
        public List<SelectListItem>? CustomerPrincipal { get; set; }

        #endregion ---Select Lists---

        [NotMapped]
        public bool IsMonthClosed { get; set; }

        [NotMapped]
        [Range(typeof(decimal), "0", "100")]
        public decimal? CosDiscountPercent { get; set; }

        [NotMapped]
        public bool SkipCosDiscount { get; set; }

        [NotMapped]
        public bool? SbmaEnabled { get; set; }

        [NotMapped]
        public bool HasTaxSettingsInput { get; set; }

        [NotMapped]
        public bool CanDiscard { get; set; }

        [NotMapped]
        public string? DispatchTicketNumbers { get; set; }

        [NotMapped]
        public List<BillingTicketBasisInput> TicketBasisOverrides { get; set; } = [];

        [NotMapped]
        public List<MsapFieldChange> PendingBasisDiffs { get; set; } = [];
    }

    public class BillingTicketBasisInput
    {
        public int DispatchTicketId { get; set; }

        public string? DispatchChargeType { get; set; }

        public string? BAFChargeType { get; set; }
    }
}
