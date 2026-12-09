using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>
/// Responsibility management (spec 0.4.4, 0.6, 0.8): who is responsible for a project per role, and who owns a task.
/// Only the CEO transfers projects and tasks; a user the CEO granted "assign tasks" may give an UNASSIGNED task of their own
/// department to a colleague. Every transfer is logged in the project history and in the audit log.
/// </summary>
public partial class WorkflowService
{
    public async Task TransferTaskAsync(int actorId, int taskId, int toUserId, string? reason)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId);
        var t = await db.Tasks.FindAsync(taskId) ?? throw new WorkflowException("Task not found.");
        Require(t.IsOpen, "Only open tasks can be transferred.");
        var ceo = Access.Can(actor, Permission.ManageUsers);
        if (!ceo)
        {
            Require(Access.Can(actor, Permission.AssignTasks) && actor.Roles.Any(r => RoleCatalog.DepartmentOf(r.Role) == RoleCatalog.DepartmentOf(t.AssignedRole)),
                "Only the CEO can transfer responsibility for a task.");
            Require(t.AssignedUserId is null, "This task already has a responsible person — only the CEO can transfer it.");
            db.Scope = null;   // authorized for the department's unassigned tasks, even on projects the manager is not a member of
        }
        var to = await db.Users.FindAsync(toUserId) ?? throw new WorkflowException("User not found.");
        Require(to.IsActive, $"{to.Name}'s account is not active.");
        Require(to.HasRole(t.AssignedRole), $"{to.Name} does not hold the role {RoleCatalog.Name(t.AssignedRole)}. Assign the role first.");
        Require(t.AssignedUserId != to.Id, $"{to.Name} is already responsible for this task.");

        var p = await ProjectAsync(db, t.ProjectId);
        var from = t.AssignedUserId is { } fid ? await db.Users.FindAsync(fid) : null;
        t.AssignedUserId = to.Id;
        await TaskAssignment.EnsureMemberAsync(db, p.Id, to.Id, t.AssignedRole, Now, actor.Id);
        var details = $"{t.Title}: {from?.Name ?? "unassigned"} → {to.Name}{(string.IsNullOrWhiteSpace(reason) ? "" : $". {reason.Trim()}")}";
        Log(db, p, actor, "Task transferred", details);
        db.Audit.Add(new AuditEntry { At = Now, ActorId = actor.Id, Action = "Task transferred", SubjectUserId = to.Id, ProjectId = p.Id, Details = details });
        Notify(db, p, to.Id, null, $"Task assigned to you: {t.Title}", $"{p.Code} · {p.Name}{(t.DueDate is { } d ? $" · due {d:dd MMM yyyy}" : "")}");
        if (from is not null && from.Id != actor.Id)
            Notify(db, p, from.Id, null, $"Task transferred: {t.Title}", $"{p.Code} · {p.Name}: now with {to.Name}.");
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// CEO sets who is responsible for a project in a role: earlier responsibles for that role are ended, the open tasks of
    /// the role move to the new person, and for Sales Agent the project's owner changes too (spec 0.4.4 "transfer projects").
    /// </summary>
    public async Task SetProjectResponsibleAsync(int actorId, int projectId, Role role, int userId, string? reason)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId);
        Require(Access.Can(actor, Permission.ManageUsers), "Only the CEO can assign or transfer project responsibilities.");
        var p = await ProjectAsync(db, projectId);
        var to = await db.Users.FindAsync(userId) ?? throw new WorkflowException("User not found.");
        Require(to.IsActive, $"{to.Name}'s account is not active.");
        Require(to.HasRole(role), $"{to.Name} does not hold the role {RoleCatalog.Name(role)}.");

        var previous = await db.ProjectMembers.Include(m => m.User)
            .Where(m => m.ProjectId == p.Id && m.Role == role && m.EndedAt == null && m.UserId != to.Id).ToListAsync();
        foreach (var m in previous) m.EndedAt = Now;
        await TaskAssignment.EnsureMemberAsync(db, p.Id, to.Id, role, Now, actor.Id);

        var moved = 0;
        foreach (var t in await db.Tasks.Where(t => t.ProjectId == p.Id && t.Status == WorkTaskStatus.Open && t.AssignedRole == role && t.AssignedUserId != to.Id).ToListAsync())
        {
            t.AssignedUserId = to.Id;
            moved++;
        }
        if (role == Role.SalesAgent && p.SalesAgentId != to.Id)
        {
            var old = p.SalesAgent?.Name;
            p.SalesAgentId = to.Id;
            Log(db, p, actor, "Project transferred", $"Sales Agent: {old} → {to.Name}");
        }
        var details = $"{RoleCatalog.Name(role)}: {(previous.Count == 0 ? "—" : string.Join(", ", previous.Select(m => m.User!.Name)))} → {to.Name}" +
                      $"{(moved > 0 ? $"; {moved} open task(s) moved" : "")}{(string.IsNullOrWhiteSpace(reason) ? "" : $". {reason.Trim()}")}";
        Log(db, p, actor, "Responsible changed", details);
        db.Audit.Add(new AuditEntry { At = Now, ActorId = actor.Id, Action = "Project responsibility changed", SubjectUserId = to.Id, ProjectId = p.Id, Details = $"{p.Code}: {details}" });
        Notify(db, p, to.Id, null, $"You are now responsible ({RoleCatalog.Name(role)})", $"{p.Code} · {p.Name}{(moved > 0 ? $" — {moved} open task(s) are yours now" : "")}");
        await db.SaveChangesAsync();
    }

    /// <summary>Ends a responsibility without a successor (open tasks of the role become UNASSIGNED unless someone else covers the role).</summary>
    public async Task EndProjectResponsibilityAsync(int actorId, int memberId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId);
        Require(Access.Can(actor, Permission.ManageUsers), "Only the CEO can change project responsibilities.");
        var m = await db.ProjectMembers.Include(x => x.User).FirstOrDefaultAsync(x => x.Id == memberId) ?? throw new WorkflowException("Not found.");
        Require(m.IsActive, "This responsibility has already ended.");
        var p = await ProjectAsync(db, m.ProjectId);
        Require(!(m.Role == Role.SalesAgent && p.SalesAgentId == m.UserId), "A project always has a Sales Agent — transfer it to another agent instead.");
        m.EndedAt = Now;
        await db.SaveChangesAsync();
        var tasks = await db.Tasks.Where(t => t.ProjectId == p.Id && t.Status == WorkTaskStatus.Open && t.AssignedUserId == m.UserId && t.AssignedRole == m.Role).ToListAsync();
        foreach (var t in tasks)
        {
            t.AssignedUserId = await TaskAssignment.ResolveAsync(db, p, t.AssignedRole, excludeUserId: m.UserId);
            if (t.AssignedUserId is { } uid) await TaskAssignment.EnsureMemberAsync(db, p.Id, uid, t.AssignedRole, Now, actor.Id);
            else db.Notifications.Add(TaskAssignment.UnassignedAlert(t, p, Now));
        }
        Log(db, p, actor, "Responsibility ended", $"{RoleCatalog.Name(m.Role)}: {m.User!.Name}{(tasks.Count > 0 ? $"; {tasks.Count} open task(s) reassigned" : "")}");
        db.Audit.Add(new AuditEntry { At = Now, ActorId = actor.Id, Action = "Project responsibility ended", SubjectUserId = m.UserId, ProjectId = p.Id, Details = $"{p.Code}: {RoleCatalog.Name(m.Role)}" });
        await db.SaveChangesAsync();
    }
}
