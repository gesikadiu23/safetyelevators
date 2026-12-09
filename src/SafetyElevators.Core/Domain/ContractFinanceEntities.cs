namespace SafetyElevators.Core.Domain;

public class Contract
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project? Project { get; set; }

    public string VatTreatment { get; set; } = "Standard VAT";
    public decimal VatRatePct { get; set; } = 20m;
    public string? Warranty { get; set; }
    public string? MaintenanceConditions { get; set; }

    // Mandatory at signature (Phase 5.4)
    public string? ContractNumber { get; set; }
    public DateOnly? ContractDate { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public decimal? FinalValue { get; set; }
    public decimal? VatAmount { get; set; }
    public int? SignedDocumentId { get; set; }
    public DateTime? SignedAt { get; set; }

    public List<CommercialTermsVersion> TermsVersions { get; set; } = [];
    public List<ContractVersion> Versions { get; set; } = [];
    public List<ContractComment> Comments { get; set; } = [];

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public CommercialTermsVersion? CurrentTerms => TermsVersions.OrderByDescending(t => t.Version).FirstOrDefault();
}

/// <summary>
/// LOCKED COMMERCIAL TERMS: value + payment terms + deadlines. Legal can read them but never edit them;
/// a change creates a new version only after CEO / commercial approval.
/// </summary>
public class CommercialTermsVersion
{
    public int Id { get; set; }
    public int ContractId { get; set; }
    public int Version { get; set; }
    public decimal ContractValue { get; set; }
    public string PaymentTerms { get; set; } = "";
    public DateOnly DeliveryDeadline { get; set; }
    public DateOnly? InstallationDeadline { get; set; }
    public string Source { get; set; } = "";
    public int ApprovedById { get; set; }
    public AppUser? ApprovedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class ContractVersion
{
    public int Id { get; set; }
    public int ContractId { get; set; }
    public int VersionNo { get; set; }
    public bool IsFinal { get; set; }
    public int DocumentId { get; set; }
    public ProjectDocument? Document { get; set; }
    public string? Notes { get; set; }
    public int CreatedById { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }

    public string Label => IsFinal ? $"Final Contract V{VersionNo:00}" : $"Contract Draft V{VersionNo:00}";
}

public class ContractComment
{
    public int Id { get; set; }
    public int ContractId { get; set; }
    public ContractCommentCategory Category { get; set; }
    public ContractChangeArea? Area { get; set; }
    public string Clause { get; set; } = "";
    public string ClientRequest { get; set; } = "";
    public string? StandardPosition { get; set; }
    public string? LegalRecommendation { get; set; }
    public string? Risk { get; set; }
    public string? LegalResponse { get; set; }
    public ContractCommentStatus Status { get; set; }
    public string? CeoDecisionComment { get; set; }
    public int RecordedById { get; set; }
    public DateTime RecordedAt { get; set; }
}

/// <summary>One line of the Client Payment Schedule created at signature.</summary>
public class ClientInstalment
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project? Project { get; set; }
    public int Sequence { get; set; }
    public string Name { get; set; } = "";
    public decimal Percent { get; set; }
    public InstalmentTrigger Trigger { get; set; }
    /// <summary>Payment term in days after the trigger (spec v2: the due date does not depend on an invoice).</summary>
    public int PaymentTermDays { get; set; } = 10;
    public decimal NetAmount { get; set; }
    public decimal VatAmount { get; set; }
    public decimal GrossAmount => NetAmount + VatAmount;
    public InstalmentState State { get; set; }
    public DateOnly? TriggeredOn { get; set; }
    /// <summary>Trigger date + payment term (or the date on the invoice, if Finance records one with another due date).</summary>
    public DateOnly? DueDate { get; set; }

    public Invoice? Invoice { get; set; }
    public List<ClientPayment> Payments { get; set; } = [];
    /// <summary>0 = none, 1 = Finance alerted, 2 = escalated to manager.</summary>
    public int OverdueAlertLevel { get; set; }

    public decimal PaidAmount => Payments.Sum(p => p.Amount);
    public decimal Outstanding => Math.Max(0, GrossAmount - PaidAmount);
    public bool IsAdvance => Trigger == InstalmentTrigger.ContractSigning;
}

public class Invoice
{
    public int Id { get; set; }
    public int InstalmentId { get; set; }
    public string InvoiceNo { get; set; } = "";
    public DateOnly InvoiceDate { get; set; }
    public decimal Amount { get; set; }
    public DateOnly DueDate { get; set; }
    public int? DocumentId { get; set; }
    public int IssuedById { get; set; }
    public DateTime IssuedAt { get; set; }
}

public class ClientPayment
{
    public int Id { get; set; }
    public int InstalmentId { get; set; }
    public DateOnly PaidOn { get; set; }
    public decimal Amount { get; set; }
    public string BankReference { get; set; } = "";
    public int? DocumentId { get; set; }
    public int RecordedById { get; set; }
    public DateTime RecordedAt { get; set; }
}

public class SupplierPayment
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public SupplierPaymentType Type { get; set; }
    public DateOnly PaidOn { get; set; }
    public decimal Amount { get; set; }
    public string SwiftReference { get; set; } = "";
    /// <summary>SWIFT / bank confirmation (optional).</summary>
    public int? DocumentId { get; set; }
    public int RecordedById { get; set; }
    public DateTime RecordedAt { get; set; }
}
