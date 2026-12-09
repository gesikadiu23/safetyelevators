using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>Business rules that the company may want to tune. Bound from the "Workflow" config section.</summary>
public class WorkflowSettings
{
    public string CountryCode { get; set; } = "AL";
    public string QuotationPrefix { get; set; } = "SE";

    /// <summary>Default margin the system applies to new cost calculations (spec v2 ch 2: set by the CEO). The Quotation Specialist
    /// records costs only; the CEO approves every price and may modify the margin.</summary>
    public decimal DefaultMarginPct { get; set; } = 25m;

    public int QuotationPrepWorkingDays { get; set; } = 5;
    public int FollowUpWorkingDays { get; set; } = 3;
    public int NoResponseFollowUpWorkingDays { get; set; } = 3;
    public int ApprovalWorkingDays { get; set; } = 2;
    public int ContractDraftWorkingDays { get; set; } = 5;
    public int ContractReviewFollowUpWorkingDays { get; set; } = 5;
    public int TechnicalVerificationWorkingDays { get; set; } = 5;

    public decimal DefaultVatRatePct { get; set; } = 20m;
    public decimal HyundaiAdvancePct { get; set; } = 30m;
    public int ProductionLeadTimeDays { get; set; } = 60;
    public int NearCompletionAlertDays { get; set; } = 10;
    public int PaymentDueSoonDays { get; set; } = 7;
    public int OverdueEscalationDays { get; set; } = 15;

    /// <summary>Treat "Technically Verified" as a gate before the Hyundai advance (production order).</summary>
}

public class WorkflowException(string message, IReadOnlyList<string>? errors = null) : Exception(message)
{
    public IReadOnlyList<string> Errors { get; } = errors ?? [];
}

public interface IFileStore
{
    Task<string> SaveAsync(Stream content, string fileName, CancellationToken ct = default);
    Stream OpenRead(string storagePath);
}

public record FileUpload(string FileName, string ContentType, long Size, Func<Stream> Open);

public static class WorkingDays
{
    public static DateOnly Add(DateOnly start, int days)
    {
        var d = start;
        var added = 0;
        while (added < days)
        {
            d = d.AddDays(1);
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) added++;
        }
        return d;
    }
}

public static class PriceCalculator
{
    public static decimal TotalCost(PriceSheet p) =>
        p.HyundaiPrice + p.Freight + p.Customs + p.LocalTransport + p.Installation +
        p.TestingCertification + p.OtherDirectCosts + p.AllocatedOperatingCost + p.Contingency;

    /// <summary>Margin is a gross margin on the selling price: 36,000 cost at 25% sells for 48,000.</summary>
    public static decimal SellingPrice(PriceSheet p)
    {
        var cost = TotalCost(p);
        if (p.MarginPct >= 100m) throw new WorkflowException("Margin must be below 100%.");
        return Math.Round(cost / (1m - p.MarginPct / 100m), 2, MidpointRounding.AwayFromZero);
    }

    public static decimal MarginPct(decimal cost, decimal sellingPrice) =>
        sellingPrice <= 0 ? 0 : Math.Round((sellingPrice - cost) / sellingPrice * 100m, 2, MidpointRounding.AwayFromZero);

    /// <summary>The margin that turns a cost into a given selling price.</summary>
    public static decimal MarginForTarget(decimal cost, decimal targetPrice) => MarginPct(cost, targetPrice);

    /// <summary>Who must approve a given margin: null when no approval is needed.</summary>
    /// <summary>
    /// Spec v2 ch 2–3: the CEO approves every price. The only exception is a revision at a price the CEO has already approved
    /// (an approved counteroffer) on unchanged costs — any cost change needs a new approval.
    /// </summary>
    public static Role? RequiredApprover(decimal sellingPrice, decimal totalCost, decimal? approvedPrice = null, decimal? approvedCostBasis = null, int lines = 1)
    {
        var preApproved = approvedPrice is { } price && approvedCostBasis is { } basis
                          && Math.Abs(sellingPrice - price) <= Math.Max(1, lines) && Math.Abs(totalCost - basis) <= 0.5m;
        return preApproved ? null : Role.Ceo;
    }
}

public static class Labels
{
    private static readonly Dictionary<string, string> Overrides = new()
    {
        ["Ceo"] = "CEO", ["MRL"] = "MRL (machine-room-less)", ["MachineRoom"] = "Machine room", ["BOQ"] = "BOQ",
        ["KONE"] = "KONE", ["TK"] = "TK Elevator", ["CompetitorBrand"] = "Competitor / Brand",
        ["CustomerFinancingBudget"] = "Customer financing / budget", ["RelationshipExistingSupplier"] = "Relationship / existing supplier",
        ["AlternativeSolution"] = "Customer chose alternative solution", ["SubmittedToHyundai"] = "Submitted to Hyundai",
        ["PayHyundaiAdvance"] = "Pay Hyundai advance", ["PayHyundaiBalance"] = "Pay Hyundai balance",
        ["HyundaiAdvancePaid"] = "Hyundai 30% advance paid", ["HyundaiFullyPaid"] = "Hyundai 100% paid",
        ["ClientAdvanceConfirmed"] = "Client advance confirmed", ["TechnicallyVerified"] = "Technically verified",
    };

    /// <summary>"QuotationRequested" → "Quotation requested".</summary>
    public static string Humanize<T>(this T value) where T : struct, Enum => value is Role r ? RoleCatalog.Name(r) : Humanize(value.ToString());

    public static string Humanize(string name)
    {
        if (Overrides.TryGetValue(name, out var o)) return o;
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            if (i > 0 && char.IsUpper(c) && !char.IsUpper(name[i - 1])) sb.Append(' ').Append(char.ToLowerInvariant(c));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public static string Money(decimal? v) => v is null ? "—" : $"€{v.Value:N0}";
    public static string Money2(decimal? v) => v is null ? "—" : $"€{v.Value:N2}";
}
