using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>
/// Who receives a task (spec 0.6). Order: the project's responsible person for the role → the person the CEO designated
/// as default for the role → the only active holder of the role → nobody (task UNASSIGNED, CEO notified).
/// </summary>
internal static class TaskAssignment
{
    public static async Task<int?> ResolveAsync(AppDbContext db, Project p, Role role, int? excludeUserId = null)
    {
        if (role == Role.SalesAgent && p.SalesAgentId != excludeUserId &&
            await db.Users.AnyAsync(u => u.Id == p.SalesAgentId && u.Status == UserStatus.Active && u.Roles.Any(r => r.Role == role)))
            return p.SalesAgentId;

        var member = await db.ProjectMembers
            .Where(m => m.ProjectId == p.Id && m.Role == role && m.EndedAt == null && m.UserId != excludeUserId)
            .Where(m => m.User!.Status == UserStatus.Active && m.User.Roles.Any(r => r.Role == role))
            .OrderByDescending(m => m.AssignedAt).Select(m => (int?)m.UserId).FirstOrDefaultAsync();
        if (member is not null) return member;

        var holders = await db.Users
            .Where(u => u.Status == UserStatus.Active && u.Id != excludeUserId && u.Roles.Any(r => r.Role == role))
            .Select(u => new { u.Id, IsDefault = u.Roles.Any(r => r.Role == role && r.IsDefaultAssignee) })
            .ToListAsync();
        var designated = holders.Where(h => h.IsDefault).Select(h => (int?)h.Id).FirstOrDefault();
        if (designated is not null) return designated;
        return holders.Count == 1 ? holders[0].Id : null;
    }

    /// <summary>Makes the user a responsible member of the project for the role (gives them access to it).</summary>
    public static async Task EnsureMemberAsync(AppDbContext db, int projectId, int userId, Role role, DateTime now, int? assignedById = null)
    {
        var exists = db.ProjectMembers.Local.Any(m => m.ProjectId == projectId && m.UserId == userId && m.Role == role && m.EndedAt == null)
                     || await db.ProjectMembers.AnyAsync(m => m.ProjectId == projectId && m.UserId == userId && m.Role == role && m.EndedAt == null);
        if (!exists)
            db.ProjectMembers.Add(new ProjectMember { ProjectId = projectId, UserId = userId, Role = role, AssignedAt = now, AssignedById = assignedById });
    }

    public static Notification UnassignedAlert(WorkTask t, Project p, DateTime now) => new()
    {
        Role = Role.Ceo, ProjectId = p.Id, IsAlert = true, CreatedAt = now, Link = "/admin?tab=tasks",
        Title = $"UNASSIGNED TASK — {t.Title}",
        Body = $"{p.Code} · {p.Name}: no active {RoleCatalog.Name(t.AssignedRole)} is responsible. Assign someone in the administration panel."
    };

    /// <summary>
    /// Moves a user's open tasks (optionally only those of some roles) to the next responsible person — used when a user is
    /// deactivated or loses a role (spec 0.4.5: active tasks are transferred or go back for reassignment).
    /// </summary>
    public static async Task<int> ReassignOpenTasksAsync(AppDbContext db, int userId, IReadOnlyCollection<Role>? roles, AppUser actor, DateTime now, string reason)
    {
        var q = db.Tasks.Include(t => t.Project).Where(t => t.AssignedUserId == userId && t.Status == WorkTaskStatus.Open);
        if (roles is { Count: > 0 }) q = q.Where(t => roles.Contains(t.AssignedRole));
        var tasks = await q.ToListAsync();
        foreach (var t in tasks)
        {
            var p = t.Project!;
            var next = await ResolveAsync(db, p, t.AssignedRole, excludeUserId: userId);
            t.AssignedUserId = next;
            db.Events.Add(new ProjectEvent
            {
                ProjectId = p.Id, At = now, ActorId = actor.Id, Action = "Task reassigned",
                Details = $"{t.Title}: {reason} → {(next is null ? "unassigned" : "reassigned")}"
            });
            if (next is { } uid)
            {
                await EnsureMemberAsync(db, p.Id, uid, t.AssignedRole, now, actor.Id);
                db.Notifications.Add(new Notification
                {
                    UserId = uid, ProjectId = p.Id, CreatedAt = now, Link = $"/projects/{p.Id}",
                    Title = $"Task transferred to you: {t.Title}", Body = $"{p.Code} · {p.Name}{(t.DueDate is { } d ? $" · due {d:dd MMM yyyy}" : "")}"
                });
            }
            else db.Notifications.Add(UnassignedAlert(t, p, now));
        }
        return tasks.Count;
    }
}
