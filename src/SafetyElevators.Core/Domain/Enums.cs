namespace SafetyElevators.Core.Domain;

public enum Role
{
    SalesAgent,
    QuotationSpecialist,
    CommercialManager,
    Ceo,
    Legal,
    Engineer,
    Finance,
    Production
}

public enum ProjectPhase { Concept, Design, Tender, Construction }

public enum ElevatorType { Passenger, Service, Firefighter, Goods, Hospital, Panoramic, Car, Other }

public enum MachineRoomType { MachineRoom, MRL }

/// <summary>Main commercial pipeline status (Sections 1–3).</summary>
public enum ProjectStatus
{
    Draft,
    ReadyForQuotation,
    QuotationRequested,
    AdditionalInfoRequested,
    SubmittedToHyundai,
    QuotationReady,
    QuotationSent,
    AwaitingClientFeedback,
    UnderEvaluation,
    TechnicalRevisionRequired,
    CommercialNegotiation,
    ClosedLost,
    CommercialWon
}

/// <summary>Phase 4 track.</summary>
public enum TechnicalStatus { NotStarted, SiteVerification, TechnicalDeviation, TechnicallyVerified }

/// <summary>Phase 5 track.</summary>
public enum ContractStatus
{
    NotStarted,
    Drafting,
    SentToClient,
    ClientComments,
    ContractAgreed,
    AwaitingSignature,
    Signed
}

/// <summary>Phase 6 track (summary of the two ledgers).</summary>
public enum FinanceStatus
{
    NotStarted,
    AwaitingInvoice,
    InvoiceIssued,
    ClientAdvanceConfirmed,
    HyundaiAdvancePaid,
    HyundaiFullyPaid
}

/// <summary>Phase 7 track.</summary>
public enum ProductionStatus
{
    NotStarted,
    ProductionStarted,
    InProduction,
    BalancePaymentRequested,
    ReadyForShipment,
    Shipped,
    Delivered,
    Installed
}

public enum TaskType
{
    CompleteProjectRegistration,
    PrepareQuotation,
    ProvideAdditionalInformation,
    CustomerTechnicalApproval,
    ApprovalDecision,
    SendQuotationToClient,
    FollowUpClient,
    ReviseQuotation,
    RecontactClient,
    SiteMeasurementVerification,
    ResolveTechnicalDeviation,
    PrepareContractDraft,
    FollowUpContractReview,
    ContinueContractNegotiation,
    ObtainContractSignatures,
    IssueClientInvoice,
    CollectClientPayment,
    PayHyundaiAdvance,
    MonitorProduction,
    PayHyundaiBalance,
    FactoryRelease
}

public enum WorkTaskStatus { Open, Completed, Cancelled }

public enum DocumentCategory
{
    Drawing,
    BOQ,
    Specification,
    TenderDocument,
    Quotation,
    SiteMeasurementReport,
    Photo,
    ClientConfirmation,
    PurchaseOrder,
    ContractDraft,
    SignedContract,
    Invoice,
    PaymentProof,
    Other
}

public enum DeviationStage { Quotation, TechnicalVerification }

public enum DeviationStatus { Open, SolutionProposed, Resolved }

public enum CustomerDecision { NotRequired, Pending, Approved, Rejected, AlternativeRequested }

public enum ApprovalStatus { NotRequired, Pending, Approved, Rejected, Modified, Cancelled }

public enum ApprovalType { QuotationMargin, Counteroffer, ContractClause, CommercialTermsChange, DeviationImpact }

public enum ApprovalDecision { Approve, Reject, Modify }

public enum DrawingStatus { Requested, Received, InternalReview, ReadyForCustomer, FinalApproved, Superseded }

public enum QuotationStatus { Draft, PendingApproval, Approved, Rejected, Released, Sent, Superseded, Accepted }

public enum FollowUpOutcome { NoResponse, UnderEvaluation, TechnicalChange, Counteroffer }

public enum LossReason
{
    Price,
    CompetitorBrand,
    TechnicalSpecification,
    DeliveryTime,
    PaymentTerms,
    CustomerFinancingBudget,
    RelationshipExistingSupplier,
    ProjectCancelled,
    ProjectPostponed,
    AlternativeSolution,
    Other
}

public enum Competitor { Schindler, KONE, Otis, TK, Other, Unknown }

public enum InformationSource { Client, Consultant, Developer, MarketInformation, Other }

public enum ContractCommentCategory
{
    /// <summary>A — acceptable / standard changes Legal can approve alone.</summary>
    Acceptable,
    /// <summary>B — clearly outside company policy; Legal rejects.</summary>
    Unacceptable,
    /// <summary>C — material / exceptional; CEO decides.</summary>
    Material
}

public enum ContractCommentStatus { Accepted, Rejected, PendingCeo, CeoApproved, CeoRejected, CeoModified }

public enum InstalmentTrigger { ContractSigning, BeforeShipment, Delivery, Installation }

public enum InstalmentState { Pending, AwaitingInvoice, Invoiced, Paid }

/// <summary>Collection status shown for an invoiced instalment.</summary>
public enum CollectionStatus { NotInvoiced, NotDue, Due, PartiallyPaid, Paid, Overdue }

public enum SupplierPaymentType { Advance, Balance }
