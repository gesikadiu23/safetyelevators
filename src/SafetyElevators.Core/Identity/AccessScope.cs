using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Services;

namespace SafetyElevators.Core.Domain;

/// <summary>
/// The user a unit of work runs for, and the projects they may touch (spec 0.2.3 / 0.5: access by project assignment,
/// DEFAULT ACCESS → DENIED, enforced on the server). <see cref="AppDbContext"/> refuses to save a change to project data
/// outside the scope, whichever service method made it.
/// </summary>
public sealed class AccessScope
{
    public required AppUser User { get; init; }
    /// <summary>Null = every project (CEO, Sales Manager or anyone the CEO granted "view all projects").</summary>
    public HashSet<int>? Projects { get; init; }

    public bool Allows(int projectId) => Projects is null || Projects.Contains(projectId);

    /// <summary>Projects a user may open: theirs as Sales Agent, active responsibilities, and projects with a task assigned to them.</summary>
    public static async Task<AccessScope> ForAsync(AppDbContext db, AppUser u)
    {
        if (!u.IsActive) return new AccessScope { User = u, Projects = [] };
        if (Access.Can(u, Permission.ViewAllProjects)) return new AccessScope { User = u };
        var ids = new HashSet<int>();
        if (u.HasRole(Role.SalesAgent))
            ids.UnionWith(await db.Projects.Where(p => p.SalesAgentId == u.Id).Select(p => p.Id).ToListAsync());
        ids.UnionWith(await db.ProjectMembers.Where(m => m.UserId == u.Id && m.EndedAt == null).Select(m => m.ProjectId).ToListAsync());
        ids.UnionWith(await db.Tasks.Where(t => t.AssignedUserId == u.Id && t.Status == WorkTaskStatus.Open).Select(t => t.ProjectId).ToListAsync());
        return new AccessScope { User = u, Projects = ids };
    }

    internal void Check(ChangeTracker tracker)
    {
        if (Projects is null) return;
        var entries = tracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();
        var newProjects = entries.Where(e => e is { Entity: Project, State: EntityState.Added }).Select(e => (int)e.Property(nameof(Project.Id)).CurrentValue!).ToHashSet();
        foreach (var e in entries)
        {
            int? projectId = e.Entity switch
            {
                Project p => e.State == EntityState.Added ? null : p.Id,
                _ when e.Metadata.FindProperty("ProjectId") is not null => e.Property("ProjectId").CurrentValue as int?,
                _ => null
            };
            if (projectId is { } id && !newProjects.Contains(id) && !Projects.Contains(id))
                throw new WorkflowException("You are not assigned to this project. Access is given by the CEO through project responsibilities.");
        }
    }
}
