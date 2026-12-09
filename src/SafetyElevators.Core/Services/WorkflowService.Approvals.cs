using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>CEO decisions (spec v2): APPROVE | MODIFY | REJECT — for prices, REJECT means RETURN FOR COST REVISION.</summary>
public partial class WorkflowService
{
    private async Task<ApprovalRequest> CreateApprovalAsync(AppDbContext db, Project p, AppUser actor, ApprovalType type, Role approver,
        string title, string summary, int? relatedId, decimal? requestedValue = null, decimal? requestedMargin = null,
        string? standardPosition = null, string? recommendation = null, string? risk = null, string? payload = null)
    {
        var a = new ApprovalRequest
        {
            ProjectId = p.Id, Type = type, RequiredRole = approver, Status = ApprovalStatus.Pending, Title = title, Summary = summary,
            RelatedId = relatedId, RequestedValue = requestedValue, RequestedMarginPct = requestedMargin, StandardPosition = standardPosition,
            Recommendation = recommendation, Risk = risk, Payload = payload, RequestedById = actor.Id, RequestedAt = Now
        };
        db.Approvals.Add(a);
        await db.SaveChangesAsync();
        await OpenTaskAsync(db, p, TaskType.ApprovalDecision, approver, WorkingDays.Add(Today, settings.ApprovalWorkingDays),
            $"{RoleCatalog.Name(approver)} approval: {title}", summary, a.Id);
        Log(db, p, actor, $"{RoleCatalog.Name(approver)} approval requested", title);
        return a;
    }

    public async Task DecideAsync(int actorId, int approvalId, ApprovalDecision decision, string? comment, decimal? modifiedValue = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId);
        var a = await db.Approvals.FindAsync(approvalId) ?? throw new WorkflowException("Approval not found.");
        Require(CanDecide(actor, a), a.Status != ApprovalStatus.Pending ? "This approval has already been decided." : $"This decision belongs to the {a.RequiredRole.Humanize()}.");
        var p = await ProjectAsync(db, a.ProjectId);

        if (decision == ApprovalDecision.Modify)
        {
            var needsValue = a.Type is ApprovalType.QuotationPrice or ApprovalType.Counteroffer or ApprovalType.SupplierPayment;
            Require(!needsValue || modifiedValue is > 0, a.Type switch
            {
                ApprovalType.QuotationPrice => "Enter the margin % you approve.",
                ApprovalType.SupplierPayment => "Enter the amount you approve.",
                _ => "Enter the price you approve."
            });
            Require(a.Type != ApprovalType.SupplierPayment || modifiedValue <= a.RequestedValue,
                "The approved amount cannot be higher than the amount requested by Finance.");
            Require(needsValue || !string.IsNullOrWhiteSpace(comment) || modifiedValue is not null, "Describe the modification.");
        }
        if (decision == ApprovalDecision.Reject)
            Require(!string.IsNullOrWhiteSpace(comment), a.Type == ApprovalType.QuotationPrice ? "Say what must be revised in the costs." : "Give a reason for the rejection.");

        a.Status = decision switch
        {
            ApprovalDecision.Approve => ApprovalStatus.Approved,
            ApprovalDecision.Reject => ApprovalStatus.Rejected,
            _ => ApprovalStatus.Modified
        };
        a.DecidedById = actor.Id;
        a.DecidedAt = Now;
        a.DecisionComment = comment;
        a.ModifiedValue = modifiedValue;
        await CompleteTasksAsync(db, p, actor, a.Status.Humanize(), a.Id, TaskType.ApprovalDecision);
        Log(db, p, actor, $"{a.Title}: {decision.ToString().ToUpperInvariant()}",
            string.Join(" ", new[] { modifiedValue is null ? null : $"Modified value: {modifiedValue:N2}.", comment }.OfType<string>()),
            confidential: a.Type == ApprovalType.QuotationPrice && modifiedValue is not null);

        switch (a.Type)
        {
            case ApprovalType.QuotationPrice: await ApplyMarginDecisionAsync(db, p, a, actor, decision, modifiedValue); break;
            case ApprovalType.Counteroffer: await ApplyCounterofferDecisionAsync(db, p, a, actor, decision, modifiedValue); break;
            case ApprovalType.ContractClause: await ApplyClauseDecisionAsync(db, p, a, actor, decision, comment); break;
            case ApprovalType.CommercialTermsChange: await ApplyTermsDecisionAsync(db, p, a, actor, decision, modifiedValue); break;
            case ApprovalType.DeviationImpact: await ApplyDeviationDecisionAsync(db, p, a, decision, comment); break;
            case ApprovalType.SupplierPayment: ApplySupplierPaymentDecision(db, p, a, decision); break;
        }
        await db.SaveChangesAsync();
    }

    private void ApplySupplierPaymentDecision(AppDbContext db, Project p, ApprovalRequest a, ApprovalDecision decision)
    {
        var amount = a.ModifiedValue ?? a.RequestedValue;
        if (decision == ApprovalDecision.Reject)
            Notify(db, p, null, Role.FinanceSpecialist, "Supplier payment rejected by the CEO", $"{p.Code} · {a.Title}: {a.DecisionComment}", alert: true);
        else
            Notify(db, p, null, Role.FinanceSpecialist, "Supplier payment approved — record the payment",
                $"{p.Code} · {a.Title}: approved {Labels.Money2(amount)}. {a.DecisionComment}");
    }

    private async Task ApplyMarginDecisionAsync(AppDbContext db, Project p, ApprovalRequest a, AppUser actor, ApprovalDecision decision, decimal? modifiedMargin)
    {
        var q = await db.Quotations.Include(x => x.Lines).FirstAsync(x => x.Id == a.RelatedId);
        if (q.Status != QuotationStatus.PendingApproval) return;
        if (decision == ApprovalDecision.Reject)
        {
            q.Status = QuotationStatus.ReturnedForCostRevision;
            Notify(db, p, null, Role.QuotationSpecialist, $"Returned for cost revision — {q.Number}",
                $"{a.DecisionComment}. Revise the costs in the Price Builder and submit again.");
            return;
        }
        if (decision == ApprovalDecision.Modify)
        {
            Require(modifiedMargin is > 0 and < 100, "The approved margin must be between 0% and 100%.");
            foreach (var l in q.Lines)
            {
                var price = l.Price.Clone();
                price.MarginPct = modifiedMargin!.Value;
                l.Price = price;
                l.SellingPrice = PriceCalculator.SellingPrice(price);
            }
            q.TotalSellingPrice = q.Lines.Sum(l => l.SellingPrice);
            q.MarginPct = PriceCalculator.MarginPct(q.TotalCost, q.TotalSellingPrice);
            foreach (var el in await db.Elevators.Where(e => e.ProjectId == p.Id).ToListAsync())
            {
                var sheet = el.Pricing.Clone();
                sheet.MarginPct = modifiedMargin!.Value;
                el.Pricing = sheet;
            }
        }
        q.Status = QuotationStatus.Approved;
        q.ApprovedById = actor.Id;
        q.ApprovedAt = Now;
        Notify(db, p, null, Role.QuotationSpecialist, $"Price approved — {q.Number}",
            $"Margin {q.MarginPct:0.##}%, selling {Labels.Money(q.TotalSellingPrice)}. You can now release the quotation to Sales.");
    }

    private async Task ApplyCounterofferDecisionAsync(AppDbContext db, Project p, ApprovalRequest a, AppUser actor, ApprovalDecision decision, decimal? modifiedPrice)
    {
        var co = await db.Counteroffers.Include(c => c.Quotation).FirstAsync(c => c.Id == a.RelatedId);
        if (decision == ApprovalDecision.Reject)
        {
            co.Status = ApprovalStatus.Rejected;
            await OpenTaskAsync(db, p, TaskType.FollowUpClient, Role.SalesAgent, WorkingDays.Add(Today, settings.FollowUpWorkingDays),
                "Follow Up Client — counteroffer rejected",
                $"The counteroffer of {Labels.Money(co.RequestedPrice)} was rejected: {a.DecisionComment}. Inform the client; quotation {co.Quotation!.Number} stands.");
            return;
        }
        var price = decision == ApprovalDecision.Modify ? modifiedPrice!.Value : co.RequestedPrice;
        Require(price > 0, "The approved price must be positive.");
        co.Status = decision == ApprovalDecision.Modify ? ApprovalStatus.Modified : ApprovalStatus.Approved;
        co.ApprovedPrice = price;
        p.RevisionTargetPrice = price;
        p.ApprovedCostBasis = co.Quotation!.TotalCost;
        await OpenTaskAsync(db, p, TaskType.ReviseQuotation, Role.QuotationSpecialist, WorkingDays.Add(Today, 2),
            "Revise quotation — approved counteroffer",
            $"{actor.Name} {(decision == ApprovalDecision.Modify ? "modified" : "approved")} the counteroffer: price {Labels.Money(price)}. " +
            "Generate the next revision — the system applies this price; changing costs needs a new CEO approval.", co.Id);
    }

    private async Task ApplyClauseDecisionAsync(AppDbContext db, Project p, ApprovalRequest a, AppUser actor, ApprovalDecision decision, string? comment)
    {
        var c = await db.ContractComments.FirstAsync(x => x.Id == a.RelatedId);
        c.Status = decision switch
        {
            ApprovalDecision.Approve => ContractCommentStatus.CeoApproved,
            ApprovalDecision.Reject => ContractCommentStatus.CeoRejected,
            _ => ContractCommentStatus.CeoModified
        };
        c.CeoDecisionComment = comment;
        await OpenTaskAsync(db, p, TaskType.ContinueContractNegotiation, Role.LegalSpecialist, WorkingDays.Add(Today, 2),
            "Continue contract negotiation — CEO decision received",
            $"{c.Clause}: CEO decision {c.Status.Humanize()}. {comment}", c.Id);
    }

    private async Task ApplyTermsDecisionAsync(AppDbContext db, Project p, ApprovalRequest a, AppUser actor, ApprovalDecision decision, decimal? modifiedValue)
    {
        var contract = await db.Contracts.Include(c => c.TermsVersions).FirstAsync(c => c.ProjectId == p.Id);
        if (decision == ApprovalDecision.Reject)
        {
            await OpenTaskAsync(db, p, TaskType.ContinueContractNegotiation, Role.LegalSpecialist, WorkingDays.Add(Today, 2),
                "Continue contract — commercial terms change rejected",
                $"Proceed with the existing commercial terms (version {contract.CurrentTerms!.Version}). {a.DecisionComment}");
            return;
        }
        var proposed = JsonSerializer.Deserialize<CommercialTermsPayload>(a.Payload!)!;
        var current = contract.CurrentTerms!;
        var v = new CommercialTermsVersion
        {
            ContractId = contract.Id, Version = current.Version + 1,
            ContractValue = decision == ApprovalDecision.Modify && modifiedValue is { } mv ? mv : proposed.ContractValue,
            PaymentTerms = proposed.PaymentTerms, DeliveryDeadline = proposed.DeliveryDeadline, InstallationDeadline = proposed.InstallationDeadline,
            Source = $"Commercial terms change {(decision == ApprovalDecision.Modify ? "modified" : "approved")} by {actor.Name}: {proposed.Reason}",
            ApprovedById = actor.Id, CreatedAt = Now
        };
        contract.TermsVersions.Add(v);
        Log(db, p, actor, $"Commercial terms version {v.Version} created",
            $"Value {Labels.Money(v.ContractValue)}; payment: {v.PaymentTerms}; delivery {v.DeliveryDeadline:dd MMM yyyy}");
        await OpenTaskAsync(db, p, TaskType.ContinueContractNegotiation, Role.LegalSpecialist, WorkingDays.Add(Today, 2),
            "Continue contract — new commercial terms approved",
            $"Use commercial terms version {v.Version}: {Labels.Money(v.ContractValue)}, {v.PaymentTerms}, delivery {v.DeliveryDeadline:dd MMM yyyy}.");
    }

    private async Task ApplyDeviationDecisionAsync(AppDbContext db, Project p, ApprovalRequest a, ApprovalDecision decision, string? comment)
    {
        var dev = await db.Deviations.FirstAsync(d => d.Id == a.RelatedId);
        dev.ImpactApproval = decision switch
        {
            ApprovalDecision.Approve => ApprovalStatus.Approved,
            ApprovalDecision.Reject => ApprovalStatus.Rejected,
            _ => ApprovalStatus.Modified
        };
        Notify(db, p, null, Role.TechnicalManager, $"Deviation impact {dev.ImpactApproval.Humanize()}", $"{p.Code} · {dev.Subject}. {comment}");
    }
}
