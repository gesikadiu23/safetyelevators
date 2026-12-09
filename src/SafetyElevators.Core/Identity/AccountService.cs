using System.Net.Mail;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

public sealed record RegistrationInput(string Name, string Email, string Phone, string Password);
public sealed record RoleAssignment(Role Role, bool IsDefaultAssignee = false);
public sealed record AccessInput(IReadOnlyList<RoleAssignment> Roles, IReadOnlyList<UserPermission>? Overrides = null);

public enum SignInStatus { Success, InvalidCredentials, LockedOut, PendingApproval, Rejected, Deactivated }
public sealed record SignInResult(SignInStatus Status, AppUser? User = null, DateTime? LockedUntil = null);

public sealed record RoleCoverage(RoleInfo Role, List<AppUser> Holders, AppUser? DefaultAssignee);

/// <summary>
/// Personal accounts and access administration (spec chapter 0.4 / 0.5 / 0.8). Only the CEO approves registrations,
/// assigns roles and permissions, and activates or deactivates users. Every change is written to the audit log.
/// </summary>
public class AccountService(IDbContextFactory<AppDbContext> dbf, TimeProvider clock, IPasswordHasher<AppUser> hasher)
{
    public const int MinPasswordLength = 10;
    public const int MaxFailedSignIns = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public static string NormalizeEmail(string email) => email.Trim().ToUpperInvariant();

    public static List<string> ValidatePassword(string? password)
    {
        var errors = new List<string>();
        if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
            errors.Add($"The password must be at least {MinPasswordLength} characters long.");
        else if (!password.Any(char.IsLetter) || !password.Any(c => !char.IsLetter(c)))
            errors.Add("The password must contain letters and at least one digit or symbol.");
        return errors;
    }

    private static bool IsEmail(string s)
    {
        try { return new MailAddress(s).Address.Equals(s, StringComparison.OrdinalIgnoreCase); }
        catch (FormatException) { return false; }
    }

    private void Audit(AppDbContext db, AppUser? actor, string action, AppUser? subject, string? details = null) =>
        db.Audit.Add(new AuditEntry { At = Now, ActorId = actor?.Id, Action = action, SubjectUserId = subject?.Id, Details = details });

    private static async Task<AppUser> CeoAsync(AppDbContext db, int ceoId)
    {
        var u = await db.Users.FindAsync(ceoId) ?? throw new WorkflowException("Unknown user.");
        if (!Access.Can(u, Permission.ManageUsers)) throw new WorkflowException("Only the CEO can manage users and access.");
        return u;
    }

    private static async Task<AppUser> UserAsync(AppDbContext db, int userId) =>
        await db.Users.FindAsync(userId) ?? throw new WorkflowException("User not found.");

    // ---------------------------------------------------------------- registration & sign-in

    public async Task<AppUser> RegisterAsync(RegistrationInput input)
    {
        var errors = new List<string>();
        var name = input.Name?.Trim() ?? "";
        var email = input.Email?.Trim() ?? "";
        if (name.Length < 3) errors.Add("Full name is required.");
        if (!IsEmail(email)) errors.Add("A valid e-mail address is required.");
        if (string.IsNullOrWhiteSpace(input.Phone)) errors.Add("Telephone is required.");
        errors.AddRange(ValidatePassword(input.Password));
        if (errors.Count > 0) throw new WorkflowException("The registration is incomplete.", errors);

        await using var db = await dbf.CreateDbContextAsync();
        var normalized = NormalizeEmail(email);
        if (await db.Users.AnyAsync(u => u.NormalizedEmail == normalized))
            throw new WorkflowException("An account with this e-mail address already exists.");

        var user = new AppUser
        {
            Name = name, Email = email, NormalizedEmail = normalized, Phone = input.Phone.Trim(),
            Status = UserStatus.PendingApproval, RegisteredAt = Now, SecurityStamp = Guid.NewGuid().ToString("N")
        };
        user.PasswordHash = hasher.HashPassword(user, input.Password);
        db.Users.Add(user);
        await db.SaveChangesAsync();

        Audit(db, user, "User registered", user, $"{user.Name} <{user.Email}>, {user.Phone}");
        db.Notifications.Add(new Notification
        {
            Role = Role.Ceo, CreatedAt = Now, IsAlert = true, Link = "/admin",
            Title = "NEW USER REGISTRATION — APPROVAL REQUIRED",
            Body = $"{user.Name} <{user.Email}> registered and is waiting for approval, roles and access."
        });
        await db.SaveChangesAsync();
        return user;
    }

    /// <summary>Checks the password first, so a wrong password never reveals whether an account is pending or deactivated.</summary>
    public async Task<SignInResult> SignInAsync(string email, string password)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var normalized = NormalizeEmail(email ?? "");
        var u = await db.Users.FirstOrDefaultAsync(x => x.NormalizedEmail == normalized);
        if (u?.PasswordHash is null) return new(SignInStatus.InvalidCredentials);
        if (u.LockoutEnd is { } until && until > Now) return new(SignInStatus.LockedOut, null, until);

        var verdict = hasher.VerifyHashedPassword(u, u.PasswordHash, password ?? "");
        if (verdict == PasswordVerificationResult.Failed)
        {
            u.FailedSignInCount++;
            if (u.FailedSignInCount >= MaxFailedSignIns)
            {
                u.LockoutEnd = Now.Add(LockoutDuration);
                u.FailedSignInCount = 0;
                Audit(db, null, "Account locked after failed sign-ins", u);
            }
            await db.SaveChangesAsync();
            return u.LockoutEnd > Now ? new(SignInStatus.LockedOut, null, u.LockoutEnd) : new(SignInStatus.InvalidCredentials);
        }

        if (verdict == PasswordVerificationResult.SuccessRehashNeeded) u.PasswordHash = hasher.HashPassword(u, password!);
        u.FailedSignInCount = 0;
        u.LockoutEnd = null;
        var status = u.Status switch
        {
            UserStatus.PendingApproval => SignInStatus.PendingApproval,
            UserStatus.Rejected => SignInStatus.Rejected,
            UserStatus.Deactivated => SignInStatus.Deactivated,
            _ => SignInStatus.Success
        };
        if (status == SignInStatus.Success) u.LastSignInAt = Now;
        await db.SaveChangesAsync();
        return new(status, status == SignInStatus.Success ? u : null);
    }

    /// <summary>Used on every request / periodically by the circuit: is this session still allowed?</summary>
    public async Task<bool> IsSessionValidAsync(int userId, string? securityStamp)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Users.AnyAsync(u => u.Id == userId && u.Status == UserStatus.Active && u.SecurityStamp == securityStamp);
    }

    public async Task ChangeOwnPasswordAsync(int userId, string current, string next)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var u = await UserAsync(db, userId);
        if (u.PasswordHash is null || hasher.VerifyHashedPassword(u, u.PasswordHash, current) == PasswordVerificationResult.Failed)
            throw new WorkflowException("The current password is not correct.");
        var errors = ValidatePassword(next);
        if (errors.Count > 0) throw new WorkflowException("The new password is not strong enough.", errors);
        u.PasswordHash = hasher.HashPassword(u, next);
        u.SecurityStamp = Guid.NewGuid().ToString("N");
        Audit(db, u, "Password changed", u);
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- CEO administration

    public async Task ApproveAsync(int ceoId, int userId, AccessInput access)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ceo = await CeoAsync(db, ceoId);
        var u = await UserAsync(db, userId);
        if (u.Status != UserStatus.PendingApproval) throw new WorkflowException("This registration is not waiting for approval.");
        if (access.Roles.Count == 0) throw new WorkflowException("Assign at least one role — access is only activated after roles are configured.");

        ApplyAccess(u, access);
        u.Status = UserStatus.Active;
        u.ApprovedAt = Now;
        u.ApprovedById = ceo.Id;
        Audit(db, ceo, "Registration approved", u, "Roles: " + string.Join(", ", u.Roles.Select(r => RoleCatalog.Name(r.Role))));
        db.Notifications.Add(new Notification
        {
            UserId = u.Id, CreatedAt = Now, Link = "/",
            Title = "Your account is active",
            Body = "Roles: " + string.Join(", ", u.Roles.Select(r => RoleCatalog.Name(r.Role)))
        });
        await db.SaveChangesAsync();
    }

    public async Task RejectAsync(int ceoId, int userId, string? reason)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ceo = await CeoAsync(db, ceoId);
        var u = await UserAsync(db, userId);
        if (u.Status != UserStatus.PendingApproval) throw new WorkflowException("This registration is not waiting for approval.");
        u.Status = UserStatus.Rejected;
        u.SecurityStamp = Guid.NewGuid().ToString("N");
        Audit(db, ceo, "Registration rejected", u, reason);
        await db.SaveChangesAsync();
    }

    /// <summary>Adds / removes roles and permission exceptions. Open tasks of removed roles move to the next responsible person.</summary>
    public async Task UpdateAccessAsync(int ceoId, int userId, AccessInput access)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ceo = await CeoAsync(db, ceoId);
        var u = await UserAsync(db, userId);
        if (u.Status != UserStatus.Active) throw new WorkflowException("Only active users can be changed — approve or reactivate first.");
        if (access.Roles.Count == 0) throw new WorkflowException("An active user needs at least one role. Deactivate the account instead.");
        if (u.HasRole(Role.Ceo) && access.Roles.All(r => r.Role != Role.Ceo) &&
            !await db.Users.AnyAsync(x => x.Id != u.Id && x.Status == UserStatus.Active && x.Roles.Any(r => r.Role == Role.Ceo)))
            throw new WorkflowException("The company must keep at least one active CEO.");

        var before = u.Roles.Select(r => r.Role).ToHashSet();
        var beforeOverrides = string.Join(", ", u.PermissionOverrides.Select(Describe));
        ApplyAccess(u, access);
        var after = u.Roles.Select(r => r.Role).ToHashSet();
        var removed = before.Except(after).ToList();
        var added = after.Except(before).ToList();

        if (added.Count > 0) Audit(db, ceo, "Roles added", u, string.Join(", ", added.Select(RoleCatalog.Name)));
        if (removed.Count > 0)
        {
            Audit(db, ceo, "Roles removed", u, string.Join(", ", removed.Select(RoleCatalog.Name)));
            foreach (var m in await db.ProjectMembers.Where(m => m.UserId == u.Id && m.EndedAt == null && removed.Contains(m.Role)).ToListAsync())
                m.EndedAt = Now;
            await db.SaveChangesAsync();
            await TaskAssignment.ReassignOpenTasksAsync(db, u.Id, removed, ceo, Now, $"{u.Name} no longer holds the role");
        }
        var afterOverrides = string.Join(", ", u.PermissionOverrides.Select(Describe));
        if (afterOverrides != beforeOverrides) Audit(db, ceo, "Permissions changed", u, afterOverrides.Length == 0 ? "Role defaults only" : afterOverrides);
        var defaults = string.Join(", ", u.Roles.Where(r => r.IsDefaultAssignee).Select(r => RoleCatalog.Name(r.Role)));
        Audit(db, ceo, "Responsibilities updated", u, defaults.Length == 0 ? "Not a default assignee" : $"Default assignee for: {defaults}");
        await db.SaveChangesAsync();
    }

    public async Task DeactivateAsync(int ceoId, int userId, string? reason)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ceo = await CeoAsync(db, ceoId);
        var u = await UserAsync(db, userId);
        if (u.Id == ceo.Id) throw new WorkflowException("You cannot deactivate your own account.");
        if (u.Status != UserStatus.Active) throw new WorkflowException("Only active users can be deactivated.");
        if (u.HasRole(Role.Ceo) && !await db.Users.AnyAsync(x => x.Id != u.Id && x.Status == UserStatus.Active && x.Roles.Any(r => r.Role == Role.Ceo)))
            throw new WorkflowException("The company must keep at least one active CEO.");

        u.Status = UserStatus.Deactivated;
        u.DeactivatedAt = Now;
        u.SecurityStamp = Guid.NewGuid().ToString("N");   // ends existing sessions
        foreach (var m in await db.ProjectMembers.Where(m => m.UserId == u.Id && m.EndedAt == null).ToListAsync()) m.EndedAt = Now;
        await db.SaveChangesAsync();
        var moved = await TaskAssignment.ReassignOpenTasksAsync(db, u.Id, null, ceo, Now, $"{u.Name} was deactivated");
        Audit(db, ceo, "User deactivated", u, $"{reason}{(string.IsNullOrWhiteSpace(reason) ? "" : " · ")}{moved} open task(s) transferred. History and documents are kept.");
        await db.SaveChangesAsync();
    }

    public async Task ReactivateAsync(int ceoId, int userId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ceo = await CeoAsync(db, ceoId);
        var u = await UserAsync(db, userId);
        if (u.Status != UserStatus.Deactivated) throw new WorkflowException("Only deactivated users can be reactivated.");
        if (u.Roles.Count == 0) throw new WorkflowException("The user has no roles — assign roles first.");
        u.Status = UserStatus.Active;
        u.DeactivatedAt = null;
        Audit(db, ceo, "User reactivated", u);
        await db.SaveChangesAsync();
    }

    /// <summary>CEO sets a new password (e.g. a forgotten password). Existing sessions of the user end.</summary>
    public async Task SetPasswordAsync(int ceoId, int userId, string password)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var ceo = await CeoAsync(db, ceoId);
        var u = await UserAsync(db, userId);
        var errors = ValidatePassword(password);
        if (errors.Count > 0) throw new WorkflowException("The password is not strong enough.", errors);
        u.PasswordHash = hasher.HashPassword(u, password);
        u.SecurityStamp = Guid.NewGuid().ToString("N");
        u.FailedSignInCount = 0;
        u.LockoutEnd = null;
        Audit(db, ceo, "Password reset by CEO", u);
        await db.SaveChangesAsync();
    }

    /// <summary>Creates the first CEO account from configuration when it does not exist yet. Never overwrites an existing account.</summary>
    public async Task<bool> EnsureAdminAsync(string email, string name, string password)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var normalized = NormalizeEmail(email);
        if (await db.Users.AnyAsync(u => u.NormalizedEmail == normalized)) return false;
        var errors = ValidatePassword(password);
        if (errors.Count > 0) throw new WorkflowException("Admin:Password is not strong enough.", errors);
        var u = new AppUser
        {
            Name = name, Email = email.Trim(), NormalizedEmail = normalized, Phone = "", Status = UserStatus.Active,
            RegisteredAt = Now, ApprovedAt = Now, SecurityStamp = Guid.NewGuid().ToString("N"),
            Roles = [new UserRole { Role = Role.Ceo, IsDefaultAssignee = true, AssignedAt = Now }]
        };
        u.PasswordHash = hasher.HashPassword(u, password);
        db.Users.Add(u);
        await db.SaveChangesAsync();
        Audit(db, null, "Administrator account created from configuration", u);
        await db.SaveChangesAsync();
        return true;
    }

    // ---------------------------------------------------------------- queries

    public async Task<List<AppUser>> ListUsersAsync(UserStatus? status = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Users.AsNoTracking();
        if (status is not null) q = q.Where(u => u.Status == status);
        return await q.OrderBy(u => u.Name).ToListAsync();
    }

    public async Task<AppUser?> GetAsync(int userId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
    }

    public async Task<List<RoleCoverage>> CoverageAsync()
    {
        var users = await ListUsersAsync(UserStatus.Active);
        return RoleCatalog.Roles.Select(r =>
        {
            var holders = users.Where(u => u.HasRole(r.Role)).ToList();
            var designated = holders.FirstOrDefault(u => u.Roles.Any(x => x.Role == r.Role && x.IsDefaultAssignee));
            return new RoleCoverage(r, holders, designated ?? (holders.Count == 1 ? holders[0] : null));
        }).ToList();
    }

    public async Task<List<AuditEntry>> AuditAsync(int take = 200, int? subjectUserId = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Audit.AsNoTracking().Include(a => a.Actor).Include(a => a.SubjectUser).AsQueryable();
        if (subjectUserId is not null) q = q.Where(a => a.SubjectUserId == subjectUserId);
        return await q.OrderByDescending(a => a.Id).Take(take).ToListAsync();
    }

    public async Task<List<ProjectMember>> MembershipsAsync(int userId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        return await db.ProjectMembers.AsNoTracking().Include(m => m.Project)
            .Where(m => m.UserId == userId && m.EndedAt == null).OrderBy(m => m.Project!.Code).ToListAsync();
    }

    // ---------------------------------------------------------------- helpers

    private void ApplyAccess(AppUser u, AccessInput access)
    {
        var roles = access.Roles.GroupBy(r => r.Role).Select(g => g.First()).ToList();
        var existing = u.Roles.ToDictionary(r => r.Role);
        u.Roles = roles.Select(r => new UserRole
        {
            Role = r.Role, IsDefaultAssignee = r.IsDefaultAssignee,
            AssignedAt = existing.TryGetValue(r.Role, out var old) ? old.AssignedAt : Now
        }).ToList();
        u.PermissionOverrides = (access.Overrides ?? u.PermissionOverrides)
            .Where(o => !RoleCatalog.IsCeoOnly(o.Permission))
            .GroupBy(o => o.Permission).Select(g => new UserPermission { Permission = g.Key, IsGranted = g.Last().IsGranted })
            .ToList();
    }

    private static string Describe(UserPermission o) => $"{(o.IsGranted ? "+" : "−")}{o.Permission}";
}
