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
        b.Entity<Customer>(e =>
        {
            e.HasIndex(c => c.NormalizedName).IsUnique();
            e.HasIndex(c => c.NormalizedRegistrationNo).IsUnique();
        });

        b.Entity<Project>(e =>
        {
            e.HasIndex(p => p.Code).IsUnique();
            e.HasOne(p => p.Customer).WithMany(c => c.Projects).HasForeignKey(p => p.CustomerId);
            e.HasOne(p => p.LostRecord).WithOne().HasForeignKey<LostRecord>(l => l.ProjectId);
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
