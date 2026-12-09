using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Elevator> Elevators => Set<Elevator>();
    public DbSet<SiteMeasurement> SiteMeasurements => Set<SiteMeasurement>();
    public DbSet<ProjectDocument> Documents => Set<ProjectDocument>();
    public DbSet<InfoRequest> InfoRequests => Set<InfoRequest>();
    public DbSet<WorkTask> Tasks => Set<WorkTask>();
    public DbSet<ProjectEvent> Events => Set<ProjectEvent>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationRead> NotificationReads => Set<NotificationRead>();
    public DbSet<OutboundMessage> Messages => Set<OutboundMessage>();
    public DbSet<ApprovalRequest> Approvals => Set<ApprovalRequest>();
    public DbSet<Deviation> Deviations => Set<Deviation>();
    public DbSet<Drawing> Drawings => Set<Drawing>();
    public DbSet<Quotation> Quotations => Set<Quotation>();
    public DbSet<QuotationLine> QuotationLines => Set<QuotationLine>();
    public DbSet<Counteroffer> Counteroffers => Set<Counteroffer>();
    public DbSet<LostRecord> LostRecords => Set<LostRecord>();
    public DbSet<WonRecord> WonRecords => Set<WonRecord>();
    public DbSet<Contract> Contracts => Set<Contract>();
    public DbSet<CommercialTermsVersion> CommercialTerms => Set<CommercialTermsVersion>();
    public DbSet<ContractVersion> ContractVersions => Set<ContractVersion>();
    public DbSet<ContractComment> ContractComments => Set<ContractComment>();
    public DbSet<ClientInstalment> Instalments => Set<ClientInstalment>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<ClientPayment> ClientPayments => Set<ClientPayment>();
    public DbSet<SupplierPayment> SupplierPayments => Set<SupplierPayment>();
    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();

    /// <summary>Set by the services for the acting user; changes outside it are refused (see <see cref="AccessScope"/>).
    /// Null for system processes such as the alert job.</summary>
    public AccessScope? Scope { get; set; }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        Scope?.Check(ChangeTracker);
        var created = CreatedProjects();
        var n = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        Scope?.Projects?.UnionWith(created.Select(p => p.Id));   // a project the user just registered is theirs
        return n;
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        Scope?.Check(ChangeTracker);
        var created = CreatedProjects();
        var n = base.SaveChanges(acceptAllChangesOnSuccess);
        Scope?.Projects?.UnionWith(created.Select(p => p.Id));
        return n;
    }

    private List<Project> CreatedProjects() =>
        ChangeTracker.Entries<Project>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // Store every enum as readable text.
        foreach (var enumType in typeof(Role).Assembly.GetTypes().Where(t => t.IsEnum))
        {
            builder.Properties(enumType).HaveConversion<string>().HaveMaxLength(64);
        }
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AppUser>(e =>
        {
            e.HasIndex(u => u.NormalizedEmail).IsUnique();
            e.OwnsMany(u => u.Roles, r =>
            {
                r.ToTable("UserRoles");
                r.WithOwner().HasForeignKey("UserId");
                r.HasKey("UserId", nameof(UserRole.Role));
            });
            e.OwnsMany(u => u.PermissionOverrides, r =>
            {
                r.ToTable("UserPermissions");
                r.WithOwner().HasForeignKey("UserId");
                r.HasKey("UserId", nameof(UserPermission.Permission));
            });
            e.Navigation(u => u.Roles).AutoInclude();
            e.Navigation(u => u.PermissionOverrides).AutoInclude();
        });

        b.Entity<ProjectMember>(e =>
        {
            e.HasIndex(m => new { m.ProjectId, m.UserId, m.Role });
            e.HasOne(m => m.User).WithMany().HasForeignKey(m => m.UserId);
            e.HasOne(m => m.Project).WithMany(p => p.Members).HasForeignKey(m => m.ProjectId);
        });

        b.Entity<AuditEntry>(e =>
        {
            e.HasOne(a => a.Actor).WithMany().HasForeignKey(a => a.ActorId);
            e.HasOne(a => a.SubjectUser).WithMany().HasForeignKey(a => a.SubjectUserId);
        });

        b.Entity<Customer>(e =>
        {
            e.HasIndex(c => c.NormalizedName).IsUnique();
            e.HasIndex(c => c.NormalizedRegistrationNo).IsUnique();
        });

        b.Entity<Project>(e =>
        {
            e.HasIndex(p => p.Code).IsUnique();
            e.HasOne(p => p.Customer).WithMany(c => c.Projects).HasForeignKey(p => p.CustomerId);
            e.HasMany(p => p.LostRecords).WithOne().HasForeignKey(l => l.ProjectId);
            e.Ignore(p => p.LostRecord);
            e.HasOne(p => p.WonRecord).WithOne().HasForeignKey<WonRecord>(w => w.ProjectId);
            e.HasOne(p => p.Contract).WithOne(c => c.Project).HasForeignKey<Contract>(c => c.ProjectId);
        });

        b.Entity<Elevator>(e =>
        {
            e.ComplexProperty(x => x.Pricing);
            e.HasOne(x => x.SiteMeasurement).WithOne().HasForeignKey<SiteMeasurement>(s => s.ElevatorId);
        });

        b.Entity<QuotationLine>().ComplexProperty(x => x.Price);
        b.Entity<Quotation>().HasIndex(q => new { q.ProjectId, q.Revision }).IsUnique();
        b.Entity<WonRecord>().HasOne(w => w.FinalQuotation).WithMany().HasForeignKey(w => w.FinalQuotationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Counteroffer>().HasOne(c => c.Quotation).WithMany().HasForeignKey(c => c.QuotationId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<Drawing>().HasOne(d => d.Document).WithMany().HasForeignKey(d => d.DocumentId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Deviation>().HasOne(d => d.Elevator).WithMany().HasForeignKey(d => d.ElevatorId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<ContractVersion>().HasOne(v => v.Document).WithMany().HasForeignKey(v => v.DocumentId).OnDelete(DeleteBehavior.Restrict);
        b.Entity<ClientInstalment>().HasOne(i => i.Invoice).WithOne().HasForeignKey<Invoice>(i => i.InstalmentId);
        b.Entity<NotificationRead>().HasIndex(r => new { r.NotificationId, r.UserId }).IsUnique();
        b.Entity<WorkTask>().HasIndex(t => new { t.Status, t.AssignedRole });

        // Users are never cascade-deleted through business records.
        foreach (var fk in b.Model.GetEntityTypes().SelectMany(t => t.GetForeignKeys())
                     .Where(fk => fk.PrincipalEntityType.ClrType == typeof(AppUser)))
        {
            fk.DeleteBehavior = DeleteBehavior.Restrict;
        }
    }
}
