namespace SafetyElevators.Core.Domain;

/// <summary>The 17 functional roles of spec chapter 0.2.1. One person may hold several; several people may hold one.</summary>
public enum Role
{
    Ceo,
    SalesManager,
    SalesAgent,
    QuotationSpecialist,
    SupplyChainSpecialist,
    TechnicalManager,
    InstallationEngineer,
    SiteEngineer,
    CertificationCoordinator,
    MaintenanceManager,
    MaintenanceCoordinator,
    MaintenanceTechnician,
    ServiceManager,
    LegalSpecialist,
    FinanceSpecialist,
    MarketingSpecialist,
    SparePartsManager
}

public enum Department
{
    Management, Sales, Commercial, SupplyChain, Technical, QualityCertification, Maintenance, Service, Legal, Finance, Marketing, Warehouse
}

/// <summary>Spec 0.4: USER REGISTRATION → CEO APPROVAL → ROLE ASSIGNMENT → ACCESS ACTIVATION.</summary>
public enum UserStatus { PendingApproval, Active, Rejected, Deactivated }

/// <summary>
/// Capabilities checked on the server (spec 0.5: VIEW / CREATE / EDIT / APPROVE / ASSIGN / EXPORT by role, project, information
/// type and action). Only permissions that a working feature checks are listed; supplier-payment approval and EXPORT arrive with
/// their modules (stages 2 and 4). A user gets the defaults of their roles; the CEO can grant or revoke single permissions per user.
/// Nothing is allowed unless a role or a grant gives it (DEFAULT ACCESS → DENIED).
/// </summary>
public enum Permission
{
    /// <summary>VIEW every project, not only the projects the user is assigned to.</summary>
    ViewAllProjects,
    /// <summary>CREATE / EDIT customers and register projects.</summary>
    ManageCustomers,
    /// <summary>VIEW purchase prices, internal costs and profit margins.</summary>
    ViewPurchaseCosts,
    /// <summary>EDIT the Price Builder (purchase costs and proposed margins).</summary>
    EditPricing,
    /// <summary>APPROVE prices, margins and counteroffers.</summary>
    ApprovePrices,
    /// <summary>APPROVE changes to locked commercial terms and material contract clauses.</summary>
    ApproveContractChanges,
    /// <summary>APPROVE supplier payments before Finance pays them (spec v2 ch 6.11).</summary>
    ApprovePayments,
    /// <summary>VIEW receivables, invoices, supplier payments and cash flow.</summary>
    ViewFinancials,
    /// <summary>ASSIGN / transfer tasks to people holding roles of the user's own department.</summary>
    AssignTasks,
    /// <summary>VIEW management reports and analytics.</summary>
    ViewReports,
    /// <summary>Approve registrations, activate / deactivate users, assign roles and permissions. CEO only — cannot be granted.</summary>
    ManageUsers
}

public sealed record RoleInfo(Role Role, int Number, Department Department, string Name, string MainFunction, Permission[] Defaults);

public static class RoleCatalog
{
    private static readonly Permission[] All = Enum.GetValues<Permission>();

    public static readonly IReadOnlyList<RoleInfo> Roles =
    [
        new(Role.Ceo, 1, Department.Management, "CEO", "Business management & authorization control", All),
        new(Role.SalesManager, 2, Department.Sales, "Sales Manager", "Sales team management",
            [Permission.ViewAllProjects, Permission.ManageCustomers, Permission.AssignTasks, Permission.ViewReports]),
        new(Role.SalesAgent, 3, Department.Sales, "Sales Agent", "Customer acquisition & sales management", [Permission.ManageCustomers]),
        new(Role.QuotationSpecialist, 4, Department.Commercial, "Quotation Specialist", "Technical & commercial quotation preparation",
            [Permission.ViewPurchaseCosts, Permission.EditPricing]),
        new(Role.SupplyChainSpecialist, 5, Department.SupplyChain, "Supply Chain Specialist", "Production, logistics & documentation management", []),
        new(Role.TechnicalManager, 6, Department.Technical, "Technical Manager", "Technical management & engineering control", [Permission.AssignTasks]),
        new(Role.InstallationEngineer, 7, Department.Technical, "Installation Engineer", "Installation planning & supervision", []),
        new(Role.SiteEngineer, 8, Department.Technical, "Site Engineer", "Site measurements & technical verification", []),
        new(Role.CertificationCoordinator, 9, Department.QualityCertification, "Final Inspection & Certification Coordinator",
            "Inspection coordination & certification documentation", []),
        new(Role.MaintenanceManager, 10, Department.Maintenance, "Maintenance Manager", "Maintenance operations management", [Permission.AssignTasks]),
        new(Role.MaintenanceCoordinator, 11, Department.Maintenance, "Maintenance Coordinator & Quality Analyst",
            "Documentation, quality control & performance analysis", [Permission.ViewReports]),
        new(Role.MaintenanceTechnician, 12, Department.Maintenance, "Maintenance Technician", "Preventive maintenance & technical interventions", []),
        new(Role.ServiceManager, 13, Department.Service, "Service Manager", "Breakdown & service request management", [Permission.AssignTasks]),
        new(Role.LegalSpecialist, 14, Department.Legal, "Legal Specialist", "Contract management & legal documentation", []),
        new(Role.FinanceSpecialist, 15, Department.Finance, "Finance Specialist", "Invoicing, collection & payments",
            [Permission.ViewFinancials, Permission.ViewReports]),
        new(Role.MarketingSpecialist, 16, Department.Marketing, "Marketing Specialist", "Social media, content creation & brand communication", []),
        new(Role.SparePartsManager, 17, Department.Warehouse, "Spare Parts & Storage Manager", "Inventory control, spare parts & warehouse operations", []),
    ];

    private static readonly Dictionary<Role, RoleInfo> ByRole = Roles.ToDictionary(r => r.Role);

    public static RoleInfo Info(Role role) => ByRole[role];
    public static string Name(Role role) => ByRole[role].Name;
    public static Department DepartmentOf(Role role) => ByRole[role].Department;

    public static string DepartmentName(Department d) => d switch
    {
        Department.SupplyChain => "Supply Chain",
        Department.QualityCertification => "Quality & Certification",
        Department.Warehouse => "Warehouse & Spare Parts",
        _ => d.ToString()
    };

    /// <summary>Permissions that only the CEO role carries and that cannot be granted to anyone else.</summary>
    public static bool IsCeoOnly(Permission p) => p == Permission.ManageUsers;
}

/// <summary>A role held by a user. <see cref="IsDefaultAssignee"/> marks the person who receives new tasks of that role
/// when no project-specific responsible exists (spec 0.6: "CEO assigns Quotation Specialist → Employee A").</summary>
public class UserRole
{
    public Role Role { get; set; }
    public bool IsDefaultAssignee { get; set; }
    public DateTime AssignedAt { get; set; }
}

/// <summary>A per-user exception to the role defaults, set by the CEO.</summary>
public class UserPermission
{
    public Permission Permission { get; set; }
    public bool IsGranted { get; set; }
}

/// <summary>Who is responsible for a project in a given role (spec 0.2.3: same role ≠ same projects).</summary>
public class ProjectMember
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project? Project { get; set; }
    public int UserId { get; set; }
    public AppUser? User { get; set; }
    public Role Role { get; set; }
    public DateTime AssignedAt { get; set; }
    public int? AssignedById { get; set; }
    public DateTime? EndedAt { get; set; }
    public bool IsActive => EndedAt is null;
}

/// <summary>System-wide activity log for administrative and critical actions (project history stays in ProjectEvent).</summary>
public class AuditEntry
{
    public int Id { get; set; }
    public DateTime At { get; set; }
    public int? ActorId { get; set; }
    public AppUser? Actor { get; set; }
    public string Action { get; set; } = "";
    public string? Details { get; set; }
    public int? SubjectUserId { get; set; }
    public AppUser? SubjectUser { get; set; }
    public int? ProjectId { get; set; }
}

public static class Access
{
    /// <summary>Effective permissions: defaults of the user's roles + CEO grants − CEO revocations. Inactive users have none.</summary>
    public static HashSet<Permission> PermissionsOf(AppUser u)
    {
        if (u.Status != UserStatus.Active) return [];
        var set = u.Roles.SelectMany(r => RoleCatalog.Info(r.Role).Defaults).ToHashSet();
        foreach (var o in u.PermissionOverrides)
        {
            if (RoleCatalog.IsCeoOnly(o.Permission)) continue;
            if (o.IsGranted) set.Add(o.Permission); else set.Remove(o.Permission);
        }
        if (!u.HasRole(Role.Ceo)) set.Remove(Permission.ManageUsers);
        return set;
    }

    public static bool Can(AppUser? u, Permission p) => u is not null && PermissionsOf(u).Contains(p);
}
