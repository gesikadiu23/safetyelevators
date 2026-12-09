using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

// Mutable input models so Blazor forms can bind to them directly.

public class DeviationInput
{
    public int? ElevatorId { get; set; }
    public string Subject { get; set; } = "";
    public string CustomerRequirement { get; set; } = "";
    public string HyundaiProposedSolution { get; set; } = "";
    public string Difference { get; set; } = "";
    public bool RequiresCustomerApproval { get; set; }
    public bool ImpactsPrice { get; set; }
    public bool ImpactsDeadline { get; set; }
    public bool ImpactsConfiguration { get; set; }
    public bool NeedsQuotationSpecialist { get; set; }
}

public class HyundaiRegistrationInput
{
    public string Reference { get; set; } = "";
    public DateOnly? SubmissionDate { get; set; }
    public DateOnly? ExpectedResponseDate { get; set; }
}

public class QuotationTermsInput
{
    public string PaymentTerms { get; set; } = "30% advance at contract signing, 40% before shipment, 20% on delivery, 10% after installation";
    public string DeliveryTerms { get; set; } = "Delivery to site approx. 90 days after advance payment and final approved drawings";
    public int ValidityDays { get; set; } = 30;
    public string Warranty { get; set; } = "24 months from handover";
    public string? Notes { get; set; }
}

public class TechnicalVerificationInput
{
    public TechnicalDecision? Decision { get; set; }
    public bool SpecificationsConfirmed { get; set; }
    public string? Comments { get; set; }
    /// <summary>Option C: the change that requires a technical revision.</summary>
    public DeviationInput? Revision { get; set; }
}

public class QuotationSentInput
{
    public string Recipient { get; set; } = "";
    public DateOnly? SentOn { get; set; }
    public SendMethod? Method { get; set; }
    public string? Notes { get; set; }
}

public class FollowUpInput
{
    public FollowUpOutcome? Outcome { get; set; }
    public string Notes { get; set; } = "";
    public DateOnly? ExpectedDecisionDate { get; set; }
    public string? TechnicalChange { get; set; }
    public decimal? CounterofferPrice { get; set; }
    public DateOnly? RecontactDate { get; set; }
}

public class LostInput
{
    public LossReason? PrimaryReason { get; set; }
    public Competitor? WinningCompetitor { get; set; }
    public string? WinningBrand { get; set; }
    public decimal? WinningPrice { get; set; }
    public string? WinningTechnicalSolution { get; set; }
    public string? WinningPaymentTerms { get; set; }
    public bool? ReasonStatedByClient { get; set; }
    public InformationSource? InformationSource { get; set; }
    public string Comments { get; set; } = "";
    public DateOnly? RecontactDate { get; set; }
}

public class WonInput
{
    public decimal? FinalAgreedValue { get; set; }
    public int? FinalQuotationId { get; set; }
    public string PaymentTerms { get; set; } = "";
    public DateOnly? ExpectedContractDate { get; set; }
    public DateOnly? ExpectedDelivery { get; set; }
    public string? SpecialConditions { get; set; }
    /// <summary>Documentary proof of the client's acceptance (written confirmation, signed quotation…). Mandatory unless a PO is attached.</summary>
    public FileUpload? WrittenConfirmation { get; set; }
    public FileUpload? PurchaseOrder { get; set; }
}

public class SiteMeasurementInput
{
    public int? ShaftWidthMm { get; set; }
    public int? ShaftDepthMm { get; set; }
    public int? PitDepthMm { get; set; }
    public int? OverheadMm { get; set; }
    public int? TravelHeightMm { get; set; }
    public string? Notes { get; set; }
}

public class ContractCommentInput
{
    public ContractCommentCategory? Category { get; set; }
    /// <summary>Standard changes: Legal's own decision (true = accept, false = reject).</summary>
    public bool? Accept { get; set; }
    /// <summary>Material changes: what the change affects.</summary>
    public ContractChangeArea? Area { get; set; }
    public string Clause { get; set; } = "";
    public string ClientRequest { get; set; } = "";
    public string? StandardPosition { get; set; }
    public string? LegalRecommendation { get; set; }
    public string? Risk { get; set; }
    public string? LegalResponse { get; set; }
}

public class TermsChangeInput
{
    public decimal? NewContractValue { get; set; }
    public string? NewPaymentTerms { get; set; }
    public DateOnly? NewDeliveryDeadline { get; set; }
    public DateOnly? NewInstallationDeadline { get; set; }
    public string Reason { get; set; } = "";
}

public class InstalmentInput
{
    public string Name { get; set; } = "";
    public decimal Percent { get; set; }
    public InstalmentTrigger Trigger { get; set; }
    public int PaymentTermDays { get; set; } = 10;
}

public class SignContractInput
{
    public string ContractNumber { get; set; } = "";
    public DateOnly? ContractDate { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public decimal VatRatePct { get; set; } = 20m;
    public string VatTreatment { get; set; } = "Standard VAT";
    public FileUpload? SignedContract { get; set; }

    public List<InstalmentInput> Schedule { get; set; } =
    [
        new() { Name = "Advance at contract signing", Percent = 30, Trigger = InstalmentTrigger.ContractSigning, PaymentTermDays = 10 },
        new() { Name = "Before shipment", Percent = 40, Trigger = InstalmentTrigger.BeforeShipment, PaymentTermDays = 10 },
        new() { Name = "On delivery", Percent = 20, Trigger = InstalmentTrigger.Delivery, PaymentTermDays = 15 },
        new() { Name = "After installation", Percent = 10, Trigger = InstalmentTrigger.Installation, PaymentTermDays = 30 },
    ];
}

public class InvoiceInput
{
    public string InvoiceNo { get; set; } = "";
    public DateOnly? InvoiceDate { get; set; }
    public DateOnly? DueDate { get; set; }
    public FileUpload? File { get; set; }
}

public class PaymentInput
{
    public DateOnly? PaidOn { get; set; }
    public decimal? Amount { get; set; }
    public string Reference { get; set; } = "";
    public FileUpload? Proof { get; set; }
}

public record CommercialTermsPayload(decimal ContractValue, string PaymentTerms, DateOnly DeliveryDeadline, DateOnly? InstallationDeadline, string Reason);

public record ProjectLedger(
    decimal ContractValueGross,
    decimal Due,
    decimal Collected,
    decimal Receivable,
    decimal NotYetDue,
    decimal HyundaiPoValue,
    decimal HyundaiPaid,
    decimal HyundaiOutstanding)
{
    /// <summary>Cash collected from the client minus cash paid to Hyundai. Negative = cash exposure.</summary>
    public decimal NetCashPosition => Collected - HyundaiPaid;
}
