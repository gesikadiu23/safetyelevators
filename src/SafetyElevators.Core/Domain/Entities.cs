namespace SafetyElevators.Core.Domain;

public class AppUser
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string NormalizedEmail { get; set; } = "";
    public string Phone { get; set; } = "";
    public UserStatus Status { get; set; } = UserStatus.PendingApproval;

    public string? PasswordHash { get; set; }
    /// <summary>Changes whenever access is revoked or the password changes; sessions carrying an old stamp are signed out.</summary>
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
    public int FailedSignInCount { get; set; }
    public DateTime? LockoutEnd { get; set; }

    public DateTime RegisteredAt { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public int? ApprovedById { get; set; }
    public DateTime? DeactivatedAt { get; set; }
    public DateTime? LastSignInAt { get; set; }

    public List<UserRole> Roles { get; set; } = [];
    public List<UserPermission> PermissionOverrides { get; set; } = [];

    public bool IsActive => Status == UserStatus.Active;
    public bool HasRole(Role role) => Roles.Any(r => r.Role == role);
    public bool HasAnyRole(params Role[] roles) => Roles.Any(r => roles.Contains(r.Role));
    public IEnumerable<Role> RoleList => Roles.Select(r => r.Role).OrderBy(r => r);
    public string RoleNames => Roles.Count == 0 ? "No role" : string.Join(", ", RoleList.Select(RoleCatalog.Name));
    public string Initials => string.Concat(Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(p => p[0])).ToUpperInvariant();
}

public class Customer
{
    public int Id { get; set; }
    public string CompanyName { get; set; } = "";
    /// <summary>NIPT / Registration No.</summary>
    public string RegistrationNo { get; set; } = "";
    public string Address { get; set; } = "";
    public string? Website { get; set; }
    public string ContactPerson { get; set; } = "";
    public string ContactPosition { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Email { get; set; } = "";
    public string LeadSource { get; set; } = "";
    public int ResponsibleAgentId { get; set; }
    public AppUser? ResponsibleAgent { get; set; }
    public string? Notes { get; set; }

    // Normalised keys used by the duplicate check (unique indexes back them up).
    public string NormalizedName { get; set; } = "";
    public string NormalizedRegistrationNo { get; set; } = "";

    public DateTime CreatedAt { get; set; }
    public int CreatedById { get; set; }
    public List<Project> Projects { get; set; } = [];
}

public class Project
{
    public int Id { get; set; }
    /// <summary>Safety Project ID, e.g. AL-2026-0047.</summary>
    public string Code { get; set; } = "";
    public int CustomerId { get; set; }
    public Customer? Customer { get; set; }
    public int SalesAgentId { get; set; }
    public AppUser? SalesAgent { get; set; }

    public string Name { get; set; } = "";
    public string Location { get; set; } = "";
    public string Developer { get; set; } = "";
    public string? Architect { get; set; }
    public ProjectPhase Phase { get; set; }
    public DateOnly? ExpectedOrderDate { get; set; }
    public DateOnly? ExpectedInstallationDate { get; set; }
    public int TotalElevators { get; set; }
    public string? KnownCompetitors { get; set; }
    public string? CustomerRequirements { get; set; }
    public DateOnly? RequestedQuotationDeadline { get; set; }

    public ProjectStatus Status { get; set; } = ProjectStatus.Draft;
    public TechnicalStatus TechnicalStatus { get; set; }
    public ContractStatus ContractStatus { get; set; }
    public FinanceStatus FinanceStatus { get; set; }
    public ProductionStatus ProductionStatus { get; set; }

    // Hyundai link (Section 2.2)
    public string? HyundaiReference { get; set; }
    public DateOnly? HyundaiSubmissionDate { get; set; }
    public int? HyundaiRegisteredById { get; set; }
    public AppUser? HyundaiRegisteredBy { get; set; }
    public DateOnly? HyundaiExpectedResponseDate { get; set; }

    /// <summary>Total cost on which the CEO approved <see cref="RevisionTargetPrice"/> (an approved counteroffer). A revision at that
    /// price on the same costs needs no second approval; any cost change does.</summary>
    public decimal? ApprovedCostBasis { get; set; }
    /// <summary>Target selling price agreed in an approved counteroffer, for the next revision.</summary>
    public decimal? RevisionTargetPrice { get; set; }

    // Phase 4
    public int? VerifiedByEngineerId { get; set; }
    public AppUser? VerifiedByEngineer { get; set; }
    public DateOnly? VerificationDate { get; set; }
    public string? VerificationNotes { get; set; }
    /// <summary>The verified technical configuration (accepted quotation, elevators, drawing revisions) kept as the reference for the contract and production.</summary>
    public string? VerificationSnapshot { get; set; }

    // Phase 6 / 7
    public decimal? HyundaiPoValue { get; set; }
    public DateOnly? ProductionStartDate { get; set; }
    public int ProductionLeadTimeDays { get; set; } = 60;
    public DateOnly? ExpectedProductionCompletion { get; set; }
    public bool NearCompletionAlertSent { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public List<Elevator> Elevators { get; set; } = [];
    public List<ProjectDocument> Documents { get; set; } = [];
    public List<WorkTask> Tasks { get; set; } = [];
    public List<ProjectEvent> Events { get; set; } = [];
    public List<InfoRequest> InfoRequests { get; set; } = [];
    public List<Deviation> Deviations { get; set; } = [];
    public List<Drawing> Drawings { get; set; } = [];
    public List<Quotation> Quotations { get; set; } = [];
    public List<Counteroffer> Counteroffers { get; set; } = [];
    public List<ApprovalRequest> Approvals { get; set; } = [];
    public List<OutboundMessage> Messages { get; set; } = [];
    /// <summary>All loss records, including ones archived when the opportunity was reopened (nothing is deleted).</summary>
    public List<LostRecord> LostRecords { get; set; } = [];
    /// <summary>The current loss record, if the project is closed lost.</summary>
    public LostRecord? LostRecord => LostRecords.Where(l => l.ReopenedAt == null).OrderByDescending(l => l.RecordedAt).FirstOrDefault();
    public WonRecord? WonRecord { get; set; }
    public Contract? Contract { get; set; }
    public List<ClientInstalment> Instalments { get; set; } = [];
    public List<SupplierPayment> SupplierPayments { get; set; } = [];
    /// <summary>Who is responsible for the project per role — the basis of project access (spec 0.2.3).</summary>
    public List<ProjectMember> Members { get; set; } = [];

    public bool IsClosed => Status is ProjectStatus.ClosedLost;
    public bool IsWon => Status is ProjectStatus.CommercialWon;
}

public class Elevator
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project? Project { get; set; }

    /// <summary>Elevator No., e.g. EL-01.</summary>
    public string Number { get; set; } = "";
    public ElevatorType? Type { get; set; }
    public int? CapacityKg { get; set; }
    public int? Persons { get; set; }
    /// <summary>m/s</summary>
    public decimal? Speed { get; set; }
    public int? Stops { get; set; }
    /// <summary>mm</summary>
    public int? TravelHeightMm { get; set; }
    public int? ShaftWidthMm { get; set; }
    public int? ShaftDepthMm { get; set; }
    public string? CabinSize { get; set; }
    public string? DoorOpening { get; set; }
    public int? PitDepthMm { get; set; }
    public int? OverheadMm { get; set; }
    public string? EntranceType { get; set; }
    public int? Entrances { get; set; }
    public MachineRoomType? MachineRoom { get; set; }
    public string? PowerSupply { get; set; }
    public string? En81Requirements { get; set; }
    public string? Finishing { get; set; }
    public string? SpecialOptions { get; set; }
    public string? TechnicalComments { get; set; }

    /// <summary>Working price sheet (Price Builder). Snapshotted into each quotation revision.</summary>
    public PriceSheet Pricing { get; set; } = new();

    public SiteMeasurement? SiteMeasurement { get; set; }

    public string ShortSpec =>
        $"{Type} · {CapacityKg} kg / {Persons} pers · {Speed} m/s · {Stops} stops · {(MachineRoom == MachineRoomType.MRL ? "MRL" : "MR")}";
}

/// <summary>Cost build-up for one elevator (Section 2.5).</summary>
public class PriceSheet
{
    public decimal HyundaiPrice { get; set; }
    public decimal Freight { get; set; }
    public decimal Customs { get; set; }
    public decimal LocalTransport { get; set; }
    public decimal Installation { get; set; }
    public decimal TestingCertification { get; set; }
    public decimal OtherDirectCosts { get; set; }
    public decimal AllocatedOperatingCost { get; set; }
    public decimal Contingency { get; set; }
    /// <summary>Gross margin on the selling price, in percent (25 = 25%).</summary>
    public decimal MarginPct { get; set; } = 25m;

    public PriceSheet Clone() => (PriceSheet)MemberwiseClone();
}

public class SiteMeasurement
{
    public int Id { get; set; }
    public int ElevatorId { get; set; }
    public int? ShaftWidthMm { get; set; }
    public int? ShaftDepthMm { get; set; }
    public int? PitDepthMm { get; set; }
    public int? OverheadMm { get; set; }
    public int? TravelHeightMm { get; set; }
    public string? Notes { get; set; }
    public int MeasuredById { get; set; }
    public DateOnly MeasuredOn { get; set; }
}

public class ProjectDocument
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int? ElevatorId { get; set; }
    public DocumentCategory Category { get; set; }
    public string FileName { get; set; } = "";
    public string StoragePath { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long Size { get; set; }
    public string? Description { get; set; }
    public int UploadedById { get; set; }
    public AppUser? UploadedBy { get; set; }
    public DateTime UploadedAt { get; set; }
}

/// <summary>"Request Additional Information" round-trip between Quotation and Sales, kept as history.</summary>
public class InfoRequest
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string RequestText { get; set; } = "";
    public int RequestedById { get; set; }
    public AppUser? RequestedBy { get; set; }
    public DateTime RequestedAt { get; set; }
    public ProjectStatus ReturnToStatus { get; set; }
    public string? ResponseText { get; set; }
    public int? RespondedById { get; set; }
    public DateTime? RespondedAt { get; set; }
}

public class WorkTask
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project? Project { get; set; }
    public TaskType Type { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public Role AssignedRole { get; set; }
    public int? AssignedUserId { get; set; }
    public AppUser? AssignedUser { get; set; }
    public DateOnly? DueDate { get; set; }
    public WorkTaskStatus Status { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public int? CompletedById { get; set; }
    public AppUser? CompletedBy { get; set; }
    public string? Outcome { get; set; }
    /// <summary>Id of the record this task is about (approval, deviation, instalment, quotation…).</summary>
    public int? RelatedId { get; set; }
    public bool OverdueNotified { get; set; }

    public bool IsOpen => Status == WorkTaskStatus.Open;
    public bool IsOverdue(DateOnly today) => IsOpen && DueDate is { } d && d < today;
}

public class ProjectEvent
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public DateTime At { get; set; }
    public int? ActorId { get; set; }
    public AppUser? Actor { get; set; }
    public string Action { get; set; } = "";
    public string? Details { get; set; }
    public string? FromStatus { get; set; }
    public string? ToStatus { get; set; }
    /// <summary>Mentions purchase costs or margins — only shown to users allowed to see them.</summary>
    public bool Confidential { get; set; }
}

public class Notification
{
    public int Id { get; set; }
    public int? UserId { get; set; }
    public Role? Role { get; set; }
    public int? ProjectId { get; set; }
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    public string? Link { get; set; }
    public DateTime CreatedAt { get; set; }
    public bool IsAlert { get; set; }
}

public class NotificationRead
{
    public int Id { get; set; }
    public int NotificationId { get; set; }
    public int UserId { get; set; }
    public DateTime ReadAt { get; set; }
}

/// <summary>Quotations and contracts recorded as sent to the client: recipient, date and method (spec v2 ch 3 MARK AS SENT).</summary>
public class OutboundMessage
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string To { get; set; } = "";
    public string Subject { get; set; } = "";
    public string Body { get; set; } = "";
    public string Attachments { get; set; } = "";
    public SendMethod Method { get; set; }
    public int SentById { get; set; }
    public AppUser? SentBy { get; set; }
    public DateTime SentAt { get; set; }
}

public class ApprovalRequest
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project? Project { get; set; }
    public ApprovalType Type { get; set; }
    public Role RequiredRole { get; set; }
    public ApprovalStatus Status { get; set; } = ApprovalStatus.Pending;
    public string Title { get; set; } = "";
    public string Summary { get; set; } = "";
    public decimal? RequestedValue { get; set; }
    public decimal? RequestedMarginPct { get; set; }
    public string? StandardPosition { get; set; }
    public string? Recommendation { get; set; }
    public string? Risk { get; set; }
    /// <summary>Quotation / counteroffer / contract comment / deviation id, depending on <see cref="Type"/>.</summary>
    public int? RelatedId { get; set; }
    /// <summary>Serialized proposed terms for a commercial terms change.</summary>
    public string? Payload { get; set; }

    public int RequestedById { get; set; }
    public AppUser? RequestedBy { get; set; }
    public DateTime RequestedAt { get; set; }
    public int? DecidedById { get; set; }
    public AppUser? DecidedBy { get; set; }
    public DateTime? DecidedAt { get; set; }
    public string? DecisionComment { get; set; }
    public decimal? ModifiedValue { get; set; }
}
