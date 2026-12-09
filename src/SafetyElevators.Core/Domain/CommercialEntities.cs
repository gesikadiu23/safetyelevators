namespace SafetyElevators.Core.Domain;

/// <summary>
/// Customer requirement vs Hyundai proposed solution. The original elevator data is never overwritten;
/// the difference is kept here for negotiation and contracting.
/// </summary>
public class Deviation
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int? ElevatorId { get; set; }
    public Elevator? Elevator { get; set; }
    public DeviationStage Stage { get; set; }
    public string Subject { get; set; } = "";
    public string CustomerRequirement { get; set; } = "";
    public string HyundaiProposedSolution { get; set; } = "";
    public string Difference { get; set; } = "";
    public DeviationStatus Status { get; set; }
    public string? Resolution { get; set; }

    public bool RequiresCustomerApproval { get; set; }
    public CustomerDecision CustomerDecision { get; set; }
    public string? CustomerDecisionNotes { get; set; }

    public bool ImpactsPrice { get; set; }
    public bool ImpactsDeadline { get; set; }
    public bool ImpactsConfiguration { get; set; }
    public ApprovalStatus ImpactApproval { get; set; }
    public bool NeedsQuotationSpecialist { get; set; }

    public int CreatedById { get; set; }
    public AppUser? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ResolvedAt { get; set; }

    public bool HasCommercialImpact => ImpactsPrice || ImpactsDeadline || ImpactsConfiguration;
}

public class Drawing
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int ElevatorId { get; set; }
    public Elevator? Elevator { get; set; }
    public int Revision { get; set; }
    public DrawingStatus Status { get; set; }
    public int? DocumentId { get; set; }
    public ProjectDocument? Document { get; set; }
    public string? Notes { get; set; }
    public DateTime RequestedAt { get; set; }
    public DateTime? ReceivedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public string Label => $"{Elevator?.Number} / Drawing Rev.{Revision:00}";
}

public class Quotation
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project? Project { get; set; }
    public int Revision { get; set; }
    /// <summary>e.g. SE-AL-2026-0047-R00</summary>
    public string Number { get; set; } = "";
    public QuotationStatus Status { get; set; }
    public string Reason { get; set; } = "Initial quotation";

    public string PaymentTerms { get; set; } = "";
    public string DeliveryTerms { get; set; } = "";
    public int ValidityDays { get; set; } = 30;
    public string Warranty { get; set; } = "";
    public string? Notes { get; set; }

    public decimal TotalCost { get; set; }
    public decimal TotalSellingPrice { get; set; }
    public decimal MarginPct { get; set; }
    public Role? RequiredApprover { get; set; }

    public int CreatedById { get; set; }
    public AppUser? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public int? ApprovedById { get; set; }
    public AppUser? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public DateTime? ReleasedAt { get; set; }
    public DateTime? SentAt { get; set; }

    public List<QuotationLine> Lines { get; set; } = [];

    public string RevisionLabel => $"R{Revision:00}";
}

public class QuotationLine
{
    public int Id { get; set; }
    public int QuotationId { get; set; }
    public int ElevatorId { get; set; }
    public string ElevatorNumber { get; set; } = "";
    public string SpecSummary { get; set; } = "";
    public string? DrawingRef { get; set; }
    public PriceSheet Price { get; set; } = new();
    public decimal TotalCost { get; set; }
    public decimal SellingPrice { get; set; }
}

public class Counteroffer
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int QuotationId { get; set; }
    public Quotation? Quotation { get; set; }
    public decimal RequestedPrice { get; set; }
    public decimal ImpliedMarginPct { get; set; }
    public string Notes { get; set; } = "";
    public Role? RequiredApprover { get; set; }
    public ApprovalStatus Status { get; set; }
    public decimal? ApprovedPrice { get; set; }
    public int RecordedById { get; set; }
    public DateTime RecordedAt { get; set; }
}

/// <summary>Lost Opportunity Form (Phase 3 E).</summary>
public class LostRecord
{
    /// <summary>Set when the opportunity was reopened; the record is kept for history but no longer counts as a loss.</summary>
    public DateTime? ReopenedAt { get; set; }
    public int? ReopenedById { get; set; }
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public LossReason PrimaryReason { get; set; }
    public Competitor WinningCompetitor { get; set; }
    public string? WinningBrand { get; set; }
    public decimal? WinningPrice { get; set; }
    public decimal? OurPrice { get; set; }
    public decimal? DifferenceAmount { get; set; }
    public decimal? DifferencePct { get; set; }
    public string? WinningTechnicalSolution { get; set; }
    public string? WinningPaymentTerms { get; set; }
    /// <summary>Confirmed by the client vs the agent's own belief.</summary>
    public bool ReasonStatedByClient { get; set; }
    public InformationSource InformationSource { get; set; }
    public string Comments { get; set; } = "";
    public DateOnly? RecontactDate { get; set; }
    public int RecordedById { get; set; }
    public AppUser? RecordedBy { get; set; }
    public DateTime RecordedAt { get; set; }
}

/// <summary>Client Confirmed / Won form (Phase 3 F).</summary>
public class WonRecord
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public decimal FinalAgreedValue { get; set; }
    public int FinalQuotationId { get; set; }
    public Quotation? FinalQuotation { get; set; }
    public string PaymentTerms { get; set; } = "";
    public DateOnly ExpectedContractDate { get; set; }
    public DateOnly ExpectedDelivery { get; set; }
    public string? SpecialConditions { get; set; }
    public bool WrittenConfirmationAttached { get; set; }
    public int? ConfirmationDocumentId { get; set; }
    public int? PurchaseOrderDocumentId { get; set; }
    public int RecordedById { get; set; }
    public DateTime RecordedAt { get; set; }
}
