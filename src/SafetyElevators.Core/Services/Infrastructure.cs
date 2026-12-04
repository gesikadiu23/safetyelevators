using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>Business rules that the company may want to tune. Bound from the "Workflow" config section.</summary>
public class WorkflowSettings
{
    public string CountryCode { get; set; } = "AL";
    public string QuotationPrefix { get; set; } = "SE";

    /// <summary>Margins at or above this need no approval.</summary>
    public decimal StandardMinMarginPct { get; set; } = 25m;
    /// <summary>Margins at or above this (but below standard) need the Commercial Manager; below it the CEO.</summary>
    public decimal CommercialManagerMinMarginPct { get; set; } = 20m;

    public int QuotationPrepWorkingDays { get; set; } = 5;
    public int FollowUpWorkingDays { get; set; } = 3;
    public int NoResponseFollowUpWorkingDays { get; set; } = 3;
    public int ApprovalWorkingDays { get; set; } = 2;
    public int ContractDraftWorkingDays { get; set; } = 5;
    public int ContractReviewFollowUpWorkingDays { get; set; } = 5;
    public int SiteVerificationWorkingDays { get; set; } = 10;
    public int InvoiceWorkingDays { get; set; } = 2;

    public decimal DefaultVatRatePct { get; set; } = 20m;
    public decimal HyundaiAdvancePct { get; set; } = 30m;
    public int ProductionLeadTimeDays { get; set; } = 60;
    public int NearCompletionAlertDays { get; set; } = 10;
    public int PaymentDueSoonDays { get; set; } = 7;
    public int OverdueEscalationDays { get; set; } = 15;

    /// <summary>Treat "Technically Verified" as a gate before the Hyundai advance (production order).</summary>
    public bool RequireTechnicalVerificationBeforeHyundaiAdvance { get; set; } = true;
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
    public static Role? RequiredApprover(decimal marginPct, WorkflowSettings s, decimal? alreadyApprovedMinMargin = null)
    {
        if (marginPct >= s.StandardMinMarginPct) return null;
        if (alreadyApprovedMinMargin is { } approved && marginPct >= approved - 0.005m) return null;
        return marginPct >= s.CommercialManagerMinMarginPct ? Role.CommercialManager : Role.Ceo;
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
    public static string Humanize<T>(this T value) where T : struct, Enum => Humanize(value.ToString());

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
