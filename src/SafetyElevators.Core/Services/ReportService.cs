using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

public record CountRow(string Label, int Total, int Confirmed, int Assumed);
public record AgentRow(string Agent, int Won, int Lost, int Open, decimal WonValue, decimal? AvgLossPriceDiffPct);
public record PipelineRow(ProjectStatus Status, int Count, decimal QuotedValue);
public record ExposureRow(int ProjectId, string Code, string Project, string Client, ProjectLedger Ledger, FinanceStatus Finance, ProductionStatus Production);
public record LossDetailRow(int ProjectId, string Code, string Project, string Agent, LossReason Reason, Competitor Competitor, bool Confirmed,
    InformationSource Source, decimal? OurPrice, decimal? WinningPrice, decimal? DiffPct, DateTime RecordedAt);

public record LossReport(
    int TotalLost,
    int Confirmed,
    List<CountRow> ByReason,
    List<CountRow> ByCompetitor,
    List<CountRow> BySource,
    decimal? AvgPriceDiffPct,
    List<LossDetailRow> Rows);

public class ReportService(IDbContextFactory<AppDbContext> dbf)
{
    /// <param name="projectIds">Limit to these projects (the viewer's own); null = the whole company.</param>
    public async Task<List<PipelineRow>> PipelineAsync(IReadOnlySet<int>? projectIds = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.Projects.AsNoTracking().Include(p => p.Quotations).AsQueryable();
        if (projectIds is not null) q = q.Where(p => projectIds.Contains(p.Id));
        var projects = await q.ToListAsync();
        return Enum.GetValues<ProjectStatus>().Select(s =>
        {
            var inStatus = projects.Where(p => p.Status == s).ToList();
            var value = inStatus.Sum(p => p.Quotations.Where(q => q.SentAt != null || q.Status == QuotationStatus.Released)
                .OrderByDescending(q => q.Revision).Select(q => q.TotalSellingPrice).FirstOrDefault());
            return new PipelineRow(s, inStatus.Count, value);
        }).ToList();
    }

    /// <summary>
    /// Loss analysis by reason, competitor, agent and price difference. Confirmed (stated by the client) and assumed
    /// (agent's belief) reasons are always reported separately.
    /// </summary>
    public async Task<LossReport> LossesAsync(DateOnly? from = null, DateOnly? to = null, int? agentId = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var q = db.LostRecords.AsNoTracking().Where(l => l.ReopenedAt == null).Join(db.Projects.Include(p => p.SalesAgent), l => l.ProjectId, p => p.Id, (l, p) => new { l, p });
        var rows = (await q.ToListAsync())
            .Where(x => from is null || DateOnly.FromDateTime(x.l.RecordedAt) >= from)
            .Where(x => to is null || DateOnly.FromDateTime(x.l.RecordedAt) <= to)
            .Where(x => agentId is null || x.p.SalesAgentId == agentId)
            .Select(x => new LossDetailRow(x.p.Id, x.p.Code, x.p.Name, x.p.SalesAgent!.Name, x.l.PrimaryReason, x.l.WinningCompetitor,
                x.l.ReasonStatedByClient, x.l.InformationSource, x.l.OurPrice, x.l.WinningPrice, x.l.DifferencePct, x.l.RecordedAt))
            .OrderByDescending(r => r.RecordedAt).ToList();

        static List<CountRow> Group<T>(IEnumerable<LossDetailRow> src, Func<LossDetailRow, T> key, Func<T, string> label) =>
            src.GroupBy(key).Select(g => new CountRow(label(g.Key), g.Count(), g.Count(r => r.Confirmed), g.Count(r => !r.Confirmed)))
                .OrderByDescending(r => r.Total).ToList();

        var diffs = rows.Where(r => r.DiffPct is not null).Select(r => r.DiffPct!.Value).ToList();
        return new LossReport(
            rows.Count, rows.Count(r => r.Confirmed),
            Group(rows, r => r.Reason, r => r.Humanize()),
            Group(rows, r => r.Competitor, c => c.Humanize()),
            Group(rows, r => r.Source, s => s.Humanize()),
            diffs.Count == 0 ? null : Math.Round(diffs.Average(), 1),
            rows);
    }

    public async Task<List<AgentRow>> AgentsAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        var projects = await db.Projects.AsNoTracking().Include(p => p.SalesAgent).Include(p => p.WonRecord).Include(p => p.LostRecords).ToListAsync();
        return projects.GroupBy(p => p.SalesAgent!.Name).Select(g =>
        {
            var diffs = g.Where(p => p.LostRecord?.DifferencePct is not null).Select(p => p.LostRecord!.DifferencePct!.Value).ToList();
            return new AgentRow(g.Key,
                g.Count(p => p.Status == ProjectStatus.CommercialWon),
                g.Count(p => p.Status == ProjectStatus.ClosedLost),
                g.Count(p => !p.IsWon && !p.IsClosed),
                g.Where(p => p.WonRecord != null).Sum(p => p.WonRecord!.FinalAgreedValue),
                diffs.Count == 0 ? null : Math.Round(diffs.Average(), 1));
        }).OrderByDescending(r => r.WonValue).ToList();
    }

    /// <summary>Cash exposure per project: CLIENT → SAFETY vs SAFETY → HYUNDAI.</summary>
    public async Task<List<ExposureRow>> CashExposureAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        var projects = await db.Projects.AsNoTracking().AsSplitQuery()
            .Include(p => p.Customer).Include(p => p.Contract)
            .Include(p => p.Instalments).ThenInclude(i => i.Invoice)
            .Include(p => p.Instalments).ThenInclude(i => i.Payments)
            .Include(p => p.SupplierPayments)
            .Where(p => p.ContractStatus == ContractStatus.Signed).ToListAsync();
        return projects.Select(p => new ExposureRow(p.Id, p.Code, p.Name, p.Customer!.CompanyName, WorkflowService.Ledger(p), p.FinanceStatus, p.ProductionStatus))
            .OrderBy(r => r.Ledger.NetCashPosition).ToList();
    }
}
