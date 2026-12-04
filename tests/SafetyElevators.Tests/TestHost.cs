using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;
using SafetyElevators.Core.Services;

namespace SafetyElevators.Tests;

public sealed class FixedTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    public void AdvanceDays(int days) => Now = Now.AddDays(days);
}

public sealed class MemoryFileStore : IFileStore
{
    private readonly Dictionary<string, byte[]> _files = [];

    public async Task<string> SaveAsync(Stream content, string fileName, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await content.CopyToAsync(ms, ct);
        var key = $"{Guid.NewGuid():N}/{fileName}";
        _files[key] = ms.ToArray();
        return key;
    }

    public Stream OpenRead(string storagePath) => new MemoryStream(_files[storagePath]);
}

/// <summary>An isolated in-memory SQLite database with the real services wired up.</summary>
public sealed class TestHost : IDisposable
{
    private readonly SqliteConnection _conn;
    public IDbContextFactory<AppDbContext> Db { get; }
    public FixedTime Clock { get; } = new(new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero)); // a Wednesday
    public WorkflowSettings Settings { get; } = new();
    public WorkflowService Wf { get; }
    public CustomerService Customers { get; }
    public ReportService Reports { get; }
    public DemoSeeder Seeder { get; }
    public Dictionary<Role, int> U { get; private set; } = [];
    public int Sales => U[Role.SalesAgent];
    public int OtherSales { get; private set; }

    public TestHost()
    {
        _conn = new SqliteConnection("Data Source=:memory:");
        _conn.Open();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_conn).Options;
        Db = new Factory(options);
        using (var db = Db.CreateDbContext()) db.Database.EnsureCreated();
        Wf = new WorkflowService(Db, Clock, new MemoryFileStore(), Settings);
        Customers = new CustomerService(Db, Clock);
        Reports = new ReportService(Db);
        Seeder = new DemoSeeder(Db, Wf, Customers);
    }

    public async Task<TestHost> WithUsersAsync()
    {
        await Seeder.SeedUsersAsync();
        await using var db = await Db.CreateDbContextAsync();
        var users = await db.Users.OrderBy(u => u.Id).ToListAsync();
        U = users.GroupBy(u => u.Role).ToDictionary(g => g.Key, g => g.First().Id);
        OtherSales = users.Where(u => u.Role == Role.SalesAgent).Skip(1).First().Id;
        return this;
    }

    public async Task<Customer> NewCustomerAsync(string name = "ABC Development sh.p.k.", string nipt = "L91234567A") =>
        await Seeder.Customer(name, nipt, "Rruga 1, Tirana", $"{CustomerService.NormalizeName(name)}.example", "Erion Dema", "Director",
            $"+355 69 {Random.Shared.Next(1000000, 9999999)}", Sales, "Referral");

    public async Task<Project> ReadyProjectAsync(int elevators = 2)
    {
        var c = await NewCustomerAsync($"Customer {Guid.NewGuid():N}"[..20], $"L{Random.Shared.Next(10000000, 99999999)}X");
        return await Seeder.Project(c, Sales, "Test Tower", "Tirana", elevators, ProjectPhase.Tender);
    }

    public async Task<Project> ReloadAsync(int projectId) => (await Wf.GetProjectAsync(projectId))!;

    public WorkTask OpenTask(Project p, TaskType type) => p.Tasks.Single(t => t.Type == type && t.IsOpen);

    public void Dispose() => _conn.Dispose();

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
