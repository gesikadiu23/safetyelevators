namespace SafetyElevators.Core.Domain;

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
    /// <summary>Spec v2 ch 3: the client postponed the decision — the project stays active with a re-contact date (not a loss).</summary>
    DecisionPostponed,
    ClosedLost,
    CommercialWon
}

/// <summary>Phase 4 track.</summary>
/// <summary>Spec v2 ch 4 — Final technical verification by the Technical Manager.</summary>
public enum TechnicalStatus { NotStarted, VerificationPending, SiteSurveyRequired, TechnicalDeviation, TechnicallyVerified }

/// <summary>The Technical Manager's three commands (spec v2 ch 4.4).</summary>
public enum TechnicalDecision { TechnicallyConfirmed, SiteSurveyRequired, TechnicalRevisionRequired }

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
    AwaitingClientAdvance,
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
    FinalTechnicalVerification,
    SiteSurvey,
    ResolveTechnicalDeviation,
    PrepareContractDraft,
    FollowUpContractReview,
    ContinueContractNegotiation,
    ObtainContractSignatures,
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

public enum ApprovalType { QuotationPrice, Counteroffer, ContractClause, CommercialTermsChange, DeviationImpact, SupplierPayment }

public enum ApprovalDecision { Approve, Reject, Modify }

public enum DrawingStatus { Requested, Received, InternalReview, ReadyForCustomer, FinalApproved, Superseded }

public enum QuotationStatus { Draft, PendingApproval, Approved, ReturnedForCostRevision, Released, Sent, Superseded, Accepted }

public enum FollowUpOutcome { NoResponse, UnderEvaluation, TechnicalChange, Counteroffer, DecisionPostponed }

/// <summary>How a quotation or contract reached the client (recorded by the sender; the system does not deliver e-mail yet).</summary>
public enum SendMethod { Email, HandDelivered, Courier, TenderPortal, Other }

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

/// <summary>Spec v2 ch 5.6 — contract change control.</summary>
public enum ContractCommentCategory
{
    /// <summary>A — standard legal change (no effect on price, payment, specifications, key deadlines, liability or guarantees): Legal accepts or rejects.</summary>
    Standard,
    /// <summary>B — material contract change: the CEO decides.</summary>
    Material
}

/// <summary>What a material contract change affects (spec v2 ch 5.6 B).</summary>
public enum ContractChangeArea
{
    ContractValue, PaymentTerms, DeliveryDeadlines, WarrantyObligations, MaintenanceObligations, Liability, Penalties,
    PerformanceGuarantees, InsuranceRequirements, TerminationConditions, OtherMaterialRisk
}

public enum ContractCommentStatus { Accepted, Rejected, PendingCeo, CeoApproved, CeoRejected, CeoModified }

public enum InstalmentTrigger { ContractSigning, BeforeShipment, Delivery, Installation }

/// <summary>Spec v2 ch 6: an instalment becomes due when its trigger is reached — an invoice is optional and not a gate.</summary>
public enum InstalmentState { Pending, Due, Paid }

/// <summary>Collection status of an instalment (from its due date: trigger + payment term).</summary>
public enum CollectionStatus { NotTriggered, NotDue, Due, PartiallyPaid, Paid, Overdue }

public enum SupplierPaymentType { Advance, Balance }
