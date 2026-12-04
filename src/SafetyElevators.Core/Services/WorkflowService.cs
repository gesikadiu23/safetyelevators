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

    private static readonly Role[] SalesRoles = [Role.SalesAgent, Role.CommercialManager, Role.Ceo];

    // ---------------------------------------------------------------- helpers

    private static async Task<AppUser> ActorAsync(AppDbContext db, int actorId, params Role[] roles)
    {
        var u = await db.Users.FindAsync(actorId) ?? throw new WorkflowException("Unknown user.");
        if (roles.Length > 0 && !roles.Contains(u.Role))
            throw new WorkflowException($"Only {string.Join(" / ", roles.Select(r => r.Humanize()))} can do this.");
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

    private static void RequireSalesOwner(Project p, AppUser actor)
    {
        if (actor.Role == Role.SalesAgent && p.SalesAgentId != actor.Id)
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

    private void Log(AppDbContext db, Project p, AppUser? actor, string action, string? details = null)
    {
        db.Events.Add(new ProjectEvent { ProjectId = p.Id, At = Now, ActorId = actor?.Id, Action = action, Details = details });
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

    /// <summary>Opens the next task. Sales tasks go to the project's agent; other roles go to the sole holder of the role, else the role pool.</summary>
    private async Task<WorkTask> OpenTaskAsync(AppDbContext db, Project p, TaskType type, Role role, DateOnly? due, string title,
        string? description = null, int? relatedId = null, int? userId = null)
    {
        if (userId is null)
        {
            if (role == Role.SalesAgent) userId = p.SalesAgentId;
            else
            {
                var holders = await db.Users.Where(u => u.Role == role).Select(u => u.Id).ToListAsync();
                if (holders.Count == 1) userId = holders[0];
            }
        }

        var t = new WorkTask
        {
            ProjectId = p.Id, Type = type, Title = title, Description = description, AssignedRole = role,
            AssignedUserId = userId, DueDate = due, Status = WorkTaskStatus.Open, CreatedAt = Now, RelatedId = relatedId
        };
        db.Tasks.Add(t);
        Notify(db, p, userId, userId is null ? role : null, $"New task: {title}",
            $"{p.Code} · {p.Name}{(due is { } d ? $" · due {d:dd MMM yyyy}" : "")}{(description is null ? "" : "\n" + description)}");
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
        return await db.Users.OrderBy(u => u.Role).ThenBy(u => u.Name).ToListAsync();
    }

    public async Task<AppUser?> GetUserAsync(int id)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Users.FindAsync(id);
    }

    public async Task<Project?> GetProjectAsync(int id)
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
            .Include(x => x.LostRecord).ThenInclude(l => l!.RecordedBy)
            .Include(x => x.WonRecord).ThenInclude(w => w!.FinalQuotation)
            .Include(x => x.Contract).ThenInclude(c => c!.TermsVersions).ThenInclude(t => t.ApprovedBy)
            .Include(x => x.Contract).ThenInclude(c => c!.Versions).ThenInclude(v => v.Document)
            .Include(x => x.Contract).ThenInclude(c => c!.Comments)
            .Include(x => x.Instalments).ThenInclude(i => i.Invoice)
            .Include(x => x.Instalments).ThenInclude(i => i.Payments)
            .Include(x => x.SupplierPayments)
            .FirstOrDefaultAsync(x => x.Id == id);
        if (p is null) return null;
        p.Elevators = p.Elevators.OrderBy(e => e.Number).ToList();
        p.Events = p.Events.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).ToList();
        p.Tasks = p.Tasks.OrderByDescending(t => t.CreatedAt).ThenByDescending(t => t.Id).ToList();
        p.Quotations = p.Quotations.OrderByDescending(q => q.Revision).ToList();
        p.Instalments = p.Instalments.OrderBy(i => i.Sequence).ToList();
        return p;
    }

    public async Task<List<Project>> ListProjectsAsync(string? search = null, ProjectStatus? status = null, int? salesAgentId = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Projects.AsNoTracking().Include(p => p.Customer).Include(p => p.SalesAgent)
            .Include(p => p.Tasks.Where(t => t.Status == WorkTaskStatus.Open)).AsQueryable();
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

    /// <summary>Tasks for a user: assigned to them, or to their role's pool. CEO also sees Commercial Manager approvals.</summary>
    public async Task<List<WorkTask>> GetTasksAsync(AppUser user, bool onlyMine = true, bool includeClosed = false)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Tasks.AsNoTracking().Include(t => t.Project).ThenInclude(p => p!.Customer).Include(t => t.AssignedUser).AsQueryable();
        if (!includeClosed) q = q.Where(t => t.Status == WorkTaskStatus.Open);
        if (onlyMine)
            q = q.Where(t => t.AssignedUserId == user.Id || (t.AssignedUserId == null && t.AssignedRole == user.Role));
        var list = await q.ToListAsync();
        return list.OrderBy(t => t.Status).ThenBy(t => t.DueDate ?? DateOnly.MaxValue).ThenBy(t => t.CreatedAt).ToList();
    }

    public async Task<List<ApprovalRequest>> GetApprovalsAsync(AppUser user, bool pendingOnly)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Approvals.AsNoTracking().Include(a => a.Project).ThenInclude(p => p!.Customer)
            .Include(a => a.RequestedBy).Include(a => a.DecidedBy).AsQueryable();
        if (pendingOnly) q = q.Where(a => a.Status == ApprovalStatus.Pending);
        if (user.Role == Role.CommercialManager) q = q.Where(a => a.RequiredRole == Role.CommercialManager);
        else if (user.Role != Role.Ceo) q = q.Where(a => a.RequestedById == user.Id);
        var list = await q.ToListAsync();
        return list.OrderByDescending(a => a.Status == ApprovalStatus.Pending).ThenByDescending(a => a.RequestedAt).ToList();
    }

    public static bool CanDecide(AppUser user, ApprovalRequest a) =>
        a.Status == ApprovalStatus.Pending && (user.Role == a.RequiredRole || user.Role == Role.Ceo);

    public async Task<List<(Notification N, bool Read)>> GetNotificationsAsync(AppUser user, int take = 30)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var list = await db.Notifications.AsNoTracking()
            .Where(n => n.UserId == user.Id || (n.UserId == null && n.Role == user.Role))
            .OrderByDescending(n => n.Id).Take(take).ToListAsync();
        var ids = list.Select(n => n.Id).ToList();
        var read = (await db.NotificationReads.Where(r => r.UserId == user.Id && ids.Contains(r.NotificationId))
            .Select(r => r.NotificationId).ToListAsync()).ToHashSet();
        return list.Select(n => (n, read.Contains(n.Id))).ToList();
    }

    public async Task<int> GetUnreadCountAsync(AppUser user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Notifications
            .Where(n => n.UserId == user.Id || (n.UserId == null && n.Role == user.Role))
            .CountAsync(n => !db.NotificationReads.Any(r => r.NotificationId == n.Id && r.UserId == user.Id));
    }

    public async Task MarkNotificationsReadAsync(AppUser user)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var unread = await db.Notifications
            .Where(n => n.UserId == user.Id || (n.UserId == null && n.Role == user.Role))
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

    public async Task<(ProjectDocument Doc, Stream Content)?> OpenDocumentAsync(int documentId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var d = await db.Documents.FindAsync(documentId);
        return d is null ? null : (d, files.OpenRead(d.StoragePath));
    }

    public static ProjectLedger Ledger(Project p)
    {
        var gross = p.Contract?.FinalValue is { } v ? v + (p.Contract.VatAmount ?? 0) : p.Instalments.Sum(i => i.GrossAmount);
        var invoiced = p.Instalments.Where(i => i.Invoice != null).Sum(i => i.Invoice!.Amount);
        var collected = p.Instalments.Sum(i => i.PaidAmount);
        var hyundai = p.HyundaiPoValue ?? 0;
        var paid = p.SupplierPayments.Sum(s => s.Amount);
        return new ProjectLedger(gross, invoiced, collected, Math.Max(0, invoiced - collected), Math.Max(0, gross - invoiced),
            hyundai, paid, Math.Max(0, hyundai - paid));
    }

    public static CollectionStatus Collection(ClientInstalment i, DateOnly today, int dueSoonDays)
    {
        if (i.Invoice is null) return CollectionStatus.NotInvoiced;
        if (i.Outstanding <= 0.01m) return CollectionStatus.Paid;
        if (today > i.Invoice.DueDate) return CollectionStatus.Overdue;
        if (i.PaidAmount > 0) return CollectionStatus.PartiallyPaid;
        return today >= i.Invoice.DueDate.AddDays(-dueSoonDays) ? CollectionStatus.Due : CollectionStatus.NotDue;
    }
}
