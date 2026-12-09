using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>
/// The workflow engine. Core rule from the spec: STATUS → determines the NEXT TASK → the OWNER → the DEADLINE.
/// Every action validates the current status and the actor's role, moves the status, closes the current task,
/// opens the next one, notifies its owner and writes the project history.
/// </summary>
public partial class WorkflowService(
    IDbContextFactory<AppDbContext> dbf,
    TimeProvider clock,
    IFileStore files,
    WorkflowSettings settings)
{
    public WorkflowSettings Settings => settings;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    public DateOnly Today => DateOnly.FromDateTime(clock.GetLocalNow().DateTime);

    private static readonly Role[] SalesRoles = [Role.SalesAgent, Role.SalesManager, Role.Ceo];
    /// <summary>The old "Engineer": site work is done by the Site Engineer, the Technical Manager supervises and may act too.</summary>
    private static readonly Role[] TechnicalRoles = [Role.SiteEngineer, Role.TechnicalManager];

    // ---------------------------------------------------------------- helpers

    /// <summary>
    /// Loads the acting user, checks that the account is active and holds one of the roles, and scopes the unit of work to the
    /// projects the user may access — <see cref="AppDbContext"/> then refuses changes to any other project.
    /// </summary>
    private static async Task<AppUser> ActorAsync(AppDbContext db, int actorId, params Role[] roles)
    {
        var u = await db.Users.FindAsync(actorId) ?? throw new WorkflowException("Unknown user.");
        if (!u.IsActive) throw new WorkflowException("This account is not active.");
        if (roles.Length > 0 && !u.HasAnyRole(roles))
            throw new WorkflowException($"Only {string.Join(" / ", roles.Distinct().Select(RoleCatalog.Name))} can do this.");
        db.Scope = await AccessScope.ForAsync(db, u);
        return u;
    }

    private static async Task<Project> ProjectAsync(AppDbContext db, int projectId) =>
        await db.Projects.Include(p => p.Customer).Include(p => p.SalesAgent).FirstOrDefaultAsync(p => p.Id == projectId)
        ?? throw new WorkflowException("Project not found.");

    private static void RequireStatus(Project p, params ProjectStatus[] allowed)
    {
        if (!allowed.Contains(p.Status))
            throw new WorkflowException($"Not possible while the project is '{p.Status.Humanize()}'.");
    }

    /// <summary>Sales actions: the project's own Sales Agent, or a Sales Manager / CEO (who see every project).</summary>
    private static void RequireSalesOwner(Project p, AppUser actor)
    {
        if (p.SalesAgentId != actor.Id && !Access.Can(actor, Permission.ViewAllProjects))
            throw new WorkflowException("Only the project's responsible Sales Agent can do this.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new WorkflowException(message);
    }

    private static void ThrowIfAny(List<string> errors, string message)
    {
        if (errors.Count > 0) throw new WorkflowException(message, errors);
    }

    /// <param name="confidential">The entry mentions purchase costs or margins: hidden from users without "view purchase costs".</param>
    private void Log(AppDbContext db, Project p, AppUser? actor, string action, string? details = null, bool confidential = false)
    {
        db.Events.Add(new ProjectEvent { ProjectId = p.Id, At = Now, ActorId = actor?.Id, Action = action, Details = details, Confidential = confidential });
        p.UpdatedAt = Now;
    }

    private void SetStatus(AppDbContext db, Project p, ProjectStatus to, AppUser? actor, string? details = null)
    {
        if (p.Status == to) return;
        db.Events.Add(new ProjectEvent
        {
            ProjectId = p.Id, At = Now, ActorId = actor?.Id, Action = "Status changed",
            FromStatus = p.Status.Humanize(), ToStatus = to.Humanize(), Details = details
        });
        p.Status = to;
        p.UpdatedAt = Now;
    }

    private void SetTrack<T>(AppDbContext db, Project p, string track, T from, T to, Action<T> apply, AppUser? actor, string? details = null)
        where T : struct, Enum
    {
        if (EqualityComparer<T>.Default.Equals(from, to)) return;
        db.Events.Add(new ProjectEvent
        {
            ProjectId = p.Id, At = Now, ActorId = actor?.Id, Action = $"{track} status changed",
            FromStatus = from.Humanize(), ToStatus = to.Humanize(), Details = details
        });
        apply(to);
        p.UpdatedAt = Now;
    }

    private void SetTechnical(AppDbContext db, Project p, TechnicalStatus to, AppUser? a, string? d = null) =>
        SetTrack(db, p, "Technical", p.TechnicalStatus, to, v => p.TechnicalStatus = v, a, d);
    private void SetContract(AppDbContext db, Project p, ContractStatus to, AppUser? a, string? d = null) =>
        SetTrack(db, p, "Contract", p.ContractStatus, to, v => p.ContractStatus = v, a, d);
    private void SetFinance(AppDbContext db, Project p, FinanceStatus to, AppUser? a, string? d = null) =>
        SetTrack(db, p, "Finance", p.FinanceStatus, to, v => p.FinanceStatus = v, a, d);
    private void SetProduction(AppDbContext db, Project p, ProductionStatus to, AppUser? a, string? d = null) =>
        SetTrack(db, p, "Production", p.ProductionStatus, to, v => p.ProductionStatus = v, a, d);

    /// <summary>
    /// Opens the next task (spec 0.6). The owner is the project's responsible person for the role, else the person the CEO
    /// designated for the role, else its only holder; with nobody the task is UNASSIGNED and the CEO is alerted.
    /// The owner becomes a project member, which is what gives them access to the project.
    /// </summary>
    private async Task<WorkTask> OpenTaskAsync(AppDbContext db, Project p, TaskType type, Role role, DateOnly? due, string title,
        string? description = null, int? relatedId = null, int? userId = null)
    {
        userId ??= await TaskAssignment.ResolveAsync(db, p, role);

        var t = new WorkTask
        {
            ProjectId = p.Id, Type = type, Title = title, Description = description, AssignedRole = role,
            AssignedUserId = userId, DueDate = due, Status = WorkTaskStatus.Open, CreatedAt = Now, RelatedId = relatedId
        };
        db.Tasks.Add(t);
        if (userId is { } uid)
        {
            await TaskAssignment.EnsureMemberAsync(db, p.Id, uid, role, Now);
            Notify(db, p, uid, null, $"New task: {title}",
                $"{p.Code} · {p.Name}{(due is { } d ? $" · due {d:dd MMM yyyy}" : "")}{(description is null ? "" : "\n" + description)}");
        }
        else db.Notifications.Add(TaskAssignment.UnassignedAlert(t, p, Now));
        return t;
    }

    private void Notify(AppDbContext db, Project? p, int? userId, Role? role, string title, string body, bool alert = false) =>
        db.Notifications.Add(new Notification
        {
            ProjectId = p?.Id, UserId = userId, Role = role, Title = title, Body = body, IsAlert = alert,
            Link = p is null ? null : $"/projects/{p.Id}", CreatedAt = Now
        });

    /// <summary>Completes the open tasks of the given types on a project (optionally only the ones about a given record).</summary>
    private async Task<int> CompleteTasksAsync(AppDbContext db, Project p, AppUser actor, string outcome, int? relatedId, params TaskType[] types)
    {
        var open = await db.Tasks.Where(t => t.ProjectId == p.Id && t.Status == WorkTaskStatus.Open && types.Contains(t.Type))
            .Where(t => relatedId == null || t.RelatedId == relatedId).ToListAsync();
        foreach (var t in open)
        {
            t.Status = WorkTaskStatus.Completed;
            t.CompletedAt = Now;
            t.CompletedById = actor.Id;
            t.Outcome = outcome;
        }
        return open.Count;
    }

    private async Task CancelOpenTasksAsync(AppDbContext db, Project p, AppUser actor, string reason, params TaskType[] types)
    {
        var q = db.Tasks.Where(t => t.ProjectId == p.Id && t.Status == WorkTaskStatus.Open);
        if (types.Length > 0) q = q.Where(t => types.Contains(t.Type));
        foreach (var t in await q.ToListAsync())
        {
            t.Status = WorkTaskStatus.Cancelled;
            t.CompletedAt = Now;
            t.CompletedById = actor.Id;
            t.Outcome = reason;
        }
    }

    private async Task<ProjectDocument> AddDocumentAsync(AppDbContext db, Project p, AppUser actor, DocumentCategory category,
        FileUpload file, string? description = null, int? elevatorId = null)
    {
        Require(file.Size > 0, $"The file '{file.FileName}' is empty.");
        await using var s = file.Open();
        var path = await files.SaveAsync(s, file.FileName);
        var doc = new ProjectDocument
        {
            ProjectId = p.Id, ElevatorId = elevatorId, Category = category, FileName = Path.GetFileName(file.FileName),
            ContentType = string.IsNullOrWhiteSpace(file.ContentType) ? "application/octet-stream" : file.ContentType,
            Size = file.Size, StoragePath = path, Description = description, UploadedById = actor.Id, UploadedAt = Now
        };
        db.Documents.Add(doc);
        Log(db, p, actor, "Document uploaded", $"{category.Humanize()}: {doc.FileName}");
        return doc;
    }

    // ---------------------------------------------------------------- queries

    public async Task<List<AppUser>> GetUsersAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Users.AsNoTracking().OrderBy(u => u.Name).ToListAsync();
    }

    /// <summary>Active users holding a role (e.g. the Sales Agents a customer can be given to).</summary>
    public async Task<List<AppUser>> GetUsersWithRoleAsync(Role role)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Users.AsNoTracking().Where(u => u.Status == UserStatus.Active && u.Roles.Any(r => r.Role == role))
            .OrderBy(u => u.Name).ToListAsync();
    }

    public async Task<AppUser?> GetUserAsync(int id)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id);
    }

    /// <summary>Projects the viewer may open (null = all).</summary>
    public async Task<HashSet<int>?> AccessibleProjectsAsync(AppUser viewer)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return (await AccessScope.ForAsync(db, viewer)).Projects;
    }

    public async Task<bool> CanAccessProjectAsync(AppUser viewer, int projectId) =>
        (await AccessibleProjectsAsync(viewer)) is not { } ids || ids.Contains(projectId);

    /// <summary>
    /// The project as the viewer is allowed to see it: null when the viewer is not assigned to it, and with purchase costs,
    /// margins and supplier payments removed for users without the matching permission (spec 0.3 roles 2–3, 6–8; 0.5).
    /// </summary>
    public async Task<Project?> GetProjectAsync(int id, AppUser viewer)
    {
        if (!await CanAccessProjectAsync(viewer, id)) return null;
        var p = await LoadProjectAsync(id);
        if (p is null) return null;
        var costs = Access.Can(viewer, Permission.ViewPurchaseCosts);
        var finance = Access.Can(viewer, Permission.ViewFinancials);
        if (!costs)
        {
            foreach (var e in p.Elevators) e.Pricing = new PriceSheet();
            foreach (var l in p.Quotations.SelectMany(q => q.Lines)) { l.Price = new PriceSheet(); l.TotalCost = 0; }
            foreach (var q in p.Quotations) { q.TotalCost = 0; q.MarginPct = 0; }
            foreach (var c in p.Counteroffers) c.ImpliedMarginPct = 0;
            p.ApprovedCostBasis = null;
            foreach (var a in p.Approvals.Where(a => PermissionFor(a.Type) == Permission.ApprovePrices))
            {
                a.RequestedMarginPct = null;
                a.Summary = "Price decision — the cost and margin details are visible to authorized users only.";
                if (a.Type == ApprovalType.QuotationPrice) a.ModifiedValue = null;
            }
            p.Events = p.Events.Where(e => !e.Confidential).ToList();
        }
        if (!costs && !finance)
        {
            p.HyundaiPoValue = null;
            p.SupplierPayments = [];
        }
        return p;
    }

    /// <summary>Unrestricted load for system processes and tests. UI code must use <see cref="GetProjectAsync(int, AppUser)"/>.</summary>
    public async Task<Project?> LoadProjectAsync(int id)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var p = await db.Projects.AsNoTracking().AsSplitQuery()
            .Include(x => x.Customer).ThenInclude(c => c!.ResponsibleAgent)
            .Include(x => x.SalesAgent)
            .Include(x => x.HyundaiRegisteredBy)
            .Include(x => x.VerifiedByEngineer)
            .Include(x => x.Elevators).ThenInclude(e => e.SiteMeasurement)
            .Include(x => x.Documents).ThenInclude(d => d.UploadedBy)
            .Include(x => x.Tasks).ThenInclude(t => t.AssignedUser)
            .Include(x => x.Tasks).ThenInclude(t => t.CompletedBy)
            .Include(x => x.Events).ThenInclude(e => e.Actor)
            .Include(x => x.InfoRequests).ThenInclude(i => i.RequestedBy)
            .Include(x => x.Deviations).ThenInclude(d => d.Elevator)
            .Include(x => x.Deviations).ThenInclude(d => d.CreatedBy)
            .Include(x => x.Drawings).ThenInclude(d => d.Elevator)
            .Include(x => x.Drawings).ThenInclude(d => d.Document)
            .Include(x => x.Quotations).ThenInclude(q => q.Lines)
            .Include(x => x.Quotations).ThenInclude(q => q.CreatedBy)
            .Include(x => x.Quotations).ThenInclude(q => q.ApprovedBy)
            .Include(x => x.Counteroffers)
            .Include(x => x.Approvals).ThenInclude(a => a.RequestedBy)
            .Include(x => x.Approvals).ThenInclude(a => a.DecidedBy)
            .Include(x => x.Messages).ThenInclude(m => m.SentBy)
            .Include(x => x.LostRecords).ThenInclude(l => l.RecordedBy)
            .Include(x => x.WonRecord).ThenInclude(w => w!.FinalQuotation)
            .Include(x => x.Contract).ThenInclude(c => c!.TermsVersions).ThenInclude(t => t.ApprovedBy)
            .Include(x => x.Contract).ThenInclude(c => c!.Versions).ThenInclude(v => v.Document)
            .Include(x => x.Contract).ThenInclude(c => c!.Comments)
            .Include(x => x.Instalments).ThenInclude(i => i.Invoice)
            .Include(x => x.Instalments).ThenInclude(i => i.Payments)
            .Include(x => x.SupplierPayments)
            .Include(x => x.Members.Where(m => m.EndedAt == null)).ThenInclude(m => m.User)
            .FirstOrDefaultAsync(x => x.Id == id);
        if (p is null) return null;
        p.Elevators = p.Elevators.OrderBy(e => e.Number).ToList();
        p.Events = p.Events.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).ToList();
        p.Tasks = p.Tasks.OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).ToList();
        p.Quotations = p.Quotations.OrderByDescending(q => q.Revision).ToList();
        p.Instalments = p.Instalments.OrderBy(i => i.Sequence).ToList();
        p.Members = p.Members.OrderBy(m => m.Role).ToList();
        return p;
    }

    public async Task<List<Project>> ListProjectsAsync(AppUser viewer, string? search = null, ProjectStatus? status = null, int? salesAgentId = null)
    {
        var ids = await AccessibleProjectsAsync(viewer);
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Projects.AsNoTracking().Include(p => p.Customer).Include(p => p.SalesAgent)
            .Include(p => p.Tasks.Where(t => t.Status == WorkTaskStatus.Open)).AsQueryable();
        if (ids is not null) q = q.Where(p => ids.Contains(p.Id));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(p => p.Name.ToLower().Contains(s) || p.Code.ToLower().Contains(s) || p.Customer!.CompanyName.ToLower().Contains(s)
                             || (p.HyundaiReference != null && p.HyundaiReference.ToLower().Contains(s)));
        }
        if (status is not null) q = q.Where(p => p.Status == status);
        if (salesAgentId is not null) q = q.Where(p => p.SalesAgentId == salesAgentId);
        return await q.OrderByDescending(p => p.UpdatedAt).ToListAsync();
    }

    /// <summary>
    /// "Mine": the tasks assigned to the user (spec 0.6 — each employee sees the tasks assigned to them).
    /// Otherwise every task the user may see: all for the CEO / "view all projects", else those on their projects.
    /// </summary>
    public async Task<List<WorkTask>> GetTasksAsync(AppUser user, bool onlyMine = true, bool includeClosed = false)
    {
        var ids = onlyMine ? null : await AccessibleProjectsAsync(user);
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Tasks.AsNoTracking().Include(t => t.Project).ThenInclude(p => p!.Customer).Include(t => t.AssignedUser).AsQueryable();
        if (!includeClosed) q = q.Where(t => t.Status == WorkTaskStatus.Open);
        if (onlyMine) q = q.Where(t => t.AssignedUserId == user.Id);
        else if (ids is not null) q = q.Where(t => ids.Contains(t.ProjectId));
        var list = await q.ToListAsync();
        return list.OrderBy(t => t.Status).ThenBy(t => t.DueDate ?? DateOnly.MaxValue).ThenBy(t => t.CreatedAt).ToList();
    }

    /// <summary>Open tasks nobody is responsible for (spec 0.6 TASK STATUS → UNASSIGNED) — shown in the CEO administration panel.</summary>
    public async Task<List<WorkTask>> GetUnassignedTasksAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        var list = await db.Tasks.AsNoTracking().Include(t => t.Project).ThenInclude(p => p!.Customer)
            .Where(t => t.Status == WorkTaskStatus.Open && t.AssignedUserId == null).ToListAsync();
        return list.OrderBy(t => t.DueDate ?? DateOnly.MaxValue).ThenBy(t => t.CreatedAt).ToList();
    }

    public async Task<List<WorkTask>> GetOverdueTasksAsync()
    {
        var today = Today;
        await using var db = await dbf.CreateDbContextAsync();
        var list = await db.Tasks.AsNoTracking().Include(t => t.Project).Include(t => t.AssignedUser)
            .Where(t => t.Status == WorkTaskStatus.Open && t.DueDate != null && t.DueDate < today).ToListAsync();
        return list.OrderBy(t => t.DueDate).ToList();
    }

    public static Permission PermissionFor(ApprovalType type) => type switch
    {
        ApprovalType.ContractClause or ApprovalType.CommercialTermsChange => Permission.ApproveContractChanges,
        ApprovalType.SupplierPayment => Permission.ApprovePayments,
        _ => Permission.ApprovePrices
    };

    public async Task<List<ApprovalRequest>> GetApprovalsAsync(AppUser user, bool pendingOnly)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Approvals.AsNoTracking().Include(a => a.Project).ThenInclude(p => p!.Customer)
            .Include(a => a.RequestedBy).Include(a => a.DecidedBy).AsQueryable();
        if (pendingOnly) q = q.Where(a => a.Status == ApprovalStatus.Pending);
        var list = await q.ToListAsync();
        list = list.Where(a => a.RequestedById == user.Id || Access.Can(user, PermissionFor(a.Type))).ToList();
        return list.OrderByDescending(a => a.Status == ApprovalStatus.Pending).ThenByDescending(a => a.RequestedAt).ToList();
    }

    public static bool CanDecide(AppUser user, ApprovalRequest a) =>
        a.Status == ApprovalStatus.Pending && Access.Can(user, PermissionFor(a.Type));

    /// <summary>
    /// Notifications addressed to the user, plus broadcasts to one of their roles — a broadcast about a project only reaches
    /// people who may open that project (no information leaks through notifications).
    /// </summary>
    private async Task<IQueryable<Notification>> VisibleNotificationsAsync(AppDbContext db, AppUser user)
    {
        var roles = user.Roles.Select(r => (Role?)r.Role).ToList();
        var ids = (await AccessScope.ForAsync(db, user)).Projects;
        var q = db.Notifications.Where(n => n.UserId == user.Id || (n.UserId == null && roles.Contains(n.Role)));
        if (ids is not null) q = q.Where(n => n.UserId == user.Id || n.ProjectId == null || ids.Contains(n.ProjectId.Value));
        return q;
    }

    public async Task<List<(Notification N, bool Read)>> GetNotificationsAsync(AppUser user, int take = 30)
    {
        if (!user.IsActive) return [];
        await using var db = await dbf.CreateDbContextAsync();
        var list = await (await VisibleNotificationsAsync(db, user)).AsNoTracking().OrderByDescending(n => n.Id).Take(take).ToListAsync();
        var ids = list.Select(n => n.Id).ToList();
        var read = (await db.NotificationReads.Where(r => r.UserId == user.Id && ids.Contains(r.NotificationId))
            .Select(r => r.NotificationId).ToListAsync()).ToHashSet();
        return list.Select(n => (n, read.Contains(n.Id))).ToList();
    }

    public async Task<int> GetUnreadCountAsync(AppUser user)
    {
        if (!user.IsActive) return 0;
        await using var db = await dbf.CreateDbContextAsync();
        return await (await VisibleNotificationsAsync(db, user))
            .CountAsync(n => !db.NotificationReads.Any(r => r.NotificationId == n.Id && r.UserId == user.Id));
    }

    public async Task MarkNotificationsReadAsync(AppUser user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var unread = await (await VisibleNotificationsAsync(db, user))
            .Where(n => !db.NotificationReads.Any(r => r.NotificationId == n.Id && r.UserId == user.Id))
            .Select(n => n.Id).ToListAsync();
        db.NotificationReads.AddRange(unread.Select(id => new NotificationRead { NotificationId = id, UserId = user.Id, ReadAt = Now }));
        await db.SaveChangesAsync();
    }

    public async Task<int?> GetQuotationProjectIdAsync(int quotationId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Quotations.Where(q => q.Id == quotationId).Select(q => (int?)q.ProjectId).FirstOrDefaultAsync();
    }

    /// <summary>A stored document, only for users who may open its project.</summary>
    public async Task<(ProjectDocument Doc, Stream Content)?> OpenDocumentAsync(int documentId, AppUser viewer)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var d = await db.Documents.FindAsync(documentId);
        if (d is null || !await CanAccessProjectAsync(viewer, d.ProjectId)) return null;
        return (d, files.OpenRead(d.StoragePath));
    }

    public static ProjectLedger Ledger(Project p)
    {
        var gross = p.Contract?.FinalValue is { } v ? v + (p.Contract.VatAmount ?? 0) : p.Instalments.Sum(i => i.GrossAmount);
        var due = p.Instalments.Where(i => i.State != InstalmentState.Pending).Sum(i => i.GrossAmount);
        var collected = p.Instalments.Sum(i => i.PaidAmount);
        var hyundai = p.HyundaiPoValue ?? 0;
        var paid = p.SupplierPayments.Sum(s => s.Amount);
        return new ProjectLedger(gross, due, collected, Math.Max(0, due - collected), Math.Max(0, gross - due),
            hyundai, paid, Math.Max(0, hyundai - paid));
    }

    public static CollectionStatus Collection(ClientInstalment i, DateOnly today, int dueSoonDays)
    {
        if (i.State == InstalmentState.Pending || i.DueDate is not { } due) return CollectionStatus.NotTriggered;
        if (i.Outstanding <= 0.01m) return CollectionStatus.Paid;
        if (today > due) return CollectionStatus.Overdue;
        if (i.PaidAmount > 0) return CollectionStatus.PartiallyPaid;
        return today >= due.AddDays(-dueSoonDays) ? CollectionStatus.Due : CollectionStatus.NotDue;
    }
}
