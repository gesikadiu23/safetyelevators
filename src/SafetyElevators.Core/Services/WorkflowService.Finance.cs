using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>
/// Phase 6 — Finance (two parallel ledgers: CLIENT → SAFETY and SAFETY → HYUNDAI) and Phase 7 — Production.
/// Spec v2 ch 6: instalments fall due from their trigger (an invoice is optional); every supplier payment is reviewed by Finance and
/// approved by the CEO before it is recorded. Production activation (Hyundai advance) needs the signed contract and Technically Verified;
/// the client's advance is shown to the CEO but is no longer a gate. Hyundai 100% paid → factory release / ready for shipment.
/// </summary>
public partial class WorkflowService
{
    private async Task TriggerInstalmentsAsync(AppDbContext db, Project p, AppUser actor, IEnumerable<ClientInstalment> instalments, InstalmentTrigger trigger)
    {
        await db.SaveChangesAsync(); // make sure instalments have ids for task links
        foreach (var i in instalments.Where(i => i.Trigger == trigger && i.State == InstalmentState.Pending).OrderBy(i => i.Sequence))
        {
            i.State = InstalmentState.Due;
            i.TriggeredOn = Today;
            i.DueDate = Today.AddDays(i.PaymentTermDays);
            await OpenTaskAsync(db, p, TaskType.CollectClientPayment, Role.FinanceSpecialist, i.DueDate,
                $"Collect Client Payment — {i.Name} ({i.Percent:0.##}%)",
                $"Amount {Labels.Money2(i.NetAmount)} + VAT {Labels.Money2(i.VatAmount)} = {Labels.Money2(i.GrossAmount)}, due {i.DueDate:dd MMM yyyy} " +
                $"(trigger: {trigger.Humanize()} + {i.PaymentTermDays} days). Record the invoice too if one is issued (optional).", i.Id);
            Log(db, p, actor, "Client instalment due", $"{i.Name}: {Labels.Money2(i.GrossAmount)} due {i.DueDate:dd MMM yyyy} ({trigger.Humanize()})");
        }
    }

    private static async Task<ClientInstalment> InstalmentAsync(AppDbContext db, int id) =>
        await db.Instalments.Include(i => i.Invoice).Include(i => i.Payments).FirstOrDefaultAsync(i => i.Id == id)
        ?? throw new WorkflowException("Instalment not found.");

    /// <summary>Optional — record the invoice issued for a due instalment (number, date, file). It is not a condition for payment.</summary>
    public async Task IssueInvoiceAsync(int actorId, int instalmentId, InvoiceInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.FinanceSpecialist);
        var i = await InstalmentAsync(db, instalmentId);
        var p = await ProjectAsync(db, i.ProjectId);
        Require(i.State != InstalmentState.Pending, "The instalment's trigger has not been reached yet.");
        Require(i.Invoice is null, "An invoice is already recorded for this instalment.");
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(input.InvoiceNo)) errors.Add("Invoice No.");
        if (input.InvoiceDate is null) errors.Add("Invoice date");
        ThrowIfAny(errors, "The invoice is incomplete.");
        Require(!await db.Invoices.AnyAsync(x => x.InvoiceNo == input.InvoiceNo.Trim()), $"Invoice No. {input.InvoiceNo} already exists.");
        var due = input.DueDate ?? i.DueDate ?? input.InvoiceDate!.Value.AddDays(i.PaymentTermDays);
        Require(due >= input.InvoiceDate, "The due date cannot be before the invoice date.");

        int? docId = null;
        if (input.File is { } f)
        {
            var doc = await AddDocumentAsync(db, p, actor, DocumentCategory.Invoice, f, $"Invoice {input.InvoiceNo}");
            await db.SaveChangesAsync();
            docId = doc.Id;
        }
        i.Invoice = new Invoice
        {
            InvoiceNo = input.InvoiceNo.Trim(), InvoiceDate = input.InvoiceDate!.Value, Amount = i.GrossAmount, DueDate = due,
            DocumentId = docId, IssuedById = actor.Id, IssuedAt = Now
        };
        if (due != i.DueDate)
        {
            i.DueDate = due;
            i.OverdueAlertLevel = 0;
            foreach (var t in await db.Tasks.Where(t => t.ProjectId == p.Id && t.Type == TaskType.CollectClientPayment && t.RelatedId == i.Id && t.Status == WorkTaskStatus.Open).ToListAsync())
                t.DueDate = due;
        }
        Log(db, p, actor, "Invoice recorded", $"{i.Invoice.InvoiceNo} · {i.Name} · {Labels.Money2(i.Invoice.Amount)} · due {due:dd MMM yyyy}");
        await db.SaveChangesAsync();
    }

    /// <summary>Task 6.2 — record a (partial) client payment.</summary>
    public async Task RecordClientPaymentAsync(int actorId, int instalmentId, PaymentInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.FinanceSpecialist);
        var i = await InstalmentAsync(db, instalmentId);
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent).Include(x => x.Instalments).ThenInclude(x => x.Payments)
            .FirstAsync(x => x.Id == i.ProjectId);
        Require(i.State == InstalmentState.Due, i.State == InstalmentState.Paid ? "This instalment is already paid." : "The instalment is not due yet — its trigger has not been reached.");
        var errors = new List<string>();
        if (input.PaidOn is null) errors.Add("Payment date");
        if (input.Amount is not > 0) errors.Add("Amount");
        if (string.IsNullOrWhiteSpace(input.Reference)) errors.Add("Bank transaction reference");
        ThrowIfAny(errors, "The payment is incomplete.");
        Require(input.Amount <= i.Outstanding + 0.01m, $"The amount exceeds the outstanding {Labels.Money2(i.Outstanding)}.");

        int? docId = null;
        if (input.Proof is { } f)
        {
            var doc = await AddDocumentAsync(db, p, actor, DocumentCategory.PaymentProof, f, $"Bank transaction {input.Reference}");
            await db.SaveChangesAsync();
            docId = doc.Id;
        }
        i.Payments.Add(new ClientPayment
        {
            PaidOn = input.PaidOn!.Value, Amount = input.Amount!.Value, BankReference = input.Reference.Trim(), DocumentId = docId,
            RecordedById = actor.Id, RecordedAt = Now
        });
        Log(db, p, actor, "Client payment recorded", $"{i.Name}{(i.Invoice is null ? "" : $" ({i.Invoice.InvoiceNo})")}: {Labels.Money2(input.Amount)} ({input.Reference}). Outstanding {Labels.Money2(i.Outstanding)}");

        if (i.Outstanding <= 0.01m)
        {
            i.State = InstalmentState.Paid;
            await CompleteTasksAsync(db, p, actor, "Paid in full", i.Id, TaskType.CollectClientPayment);
            if (i.IsAdvance && p.Instalments.Where(x => x.IsAdvance).All(x => x.State == InstalmentState.Paid))
            {
                if (p.FinanceStatus < FinanceStatus.ClientAdvanceConfirmed)
                    SetFinance(db, p, FinanceStatus.ClientAdvanceConfirmed, actor, "CLIENT ADVANCE PAYMENT CONFIRMED ✓");
                else
                    Log(db, p, actor, "Client advance received in full", i.Name);
            }
        }
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Task 6.3 — production activation. Spec v2 ch 6.10: the Hyundai advance opens once the contract is signed and the project is
    /// Technically Verified. The client's advance is not a gate any more (D2): the CEO sees its status in the payment approval (D3).
    /// </summary>
    private async Task TryOpenHyundaiAdvanceAsync(AppDbContext db, Project p, AppUser actor)
    {
        if (p.ContractStatus != ContractStatus.Signed || p.TechnicalStatus != TechnicalStatus.TechnicallyVerified) return;
        if (await db.Tasks.AnyAsync(t => t.ProjectId == p.Id && t.Type == TaskType.PayHyundaiAdvance)) return;
        var po = p.HyundaiPoValue ?? 0;
        var advance = Math.Round(po * settings.HyundaiAdvancePct / 100m, 2);
        await OpenTaskAsync(db, p, TaskType.PayHyundaiAdvance, Role.FinanceSpecialist, WorkingDays.Add(Today, 2), "PAY HYUNDAI ADVANCE",
            $"Hyundai Contract/PO Value: {Labels.Money2(po)}\nAdvance: {settings.HyundaiAdvancePct:0.##}%\nAmount to Pay: {Labels.Money2(advance)}\n" +
            $"Beneficiary: Hyundai Elevator\nProject ID: {p.Code} / Hyundai ref. {p.HyundaiReference}\n" +
            "Review the payment and request the CEO's approval; record it (SWIFT reference) once approved.");
    }

    public decimal HyundaiAdvanceAmount(Project p) => Math.Round((p.HyundaiPoValue ?? 0) * settings.HyundaiAdvancePct / 100m, 2);

    private static decimal SupplierAmountDue(Project p, SupplierPaymentType type, decimal advanceAmount)
    {
        var paid = p.SupplierPayments.Sum(s => s.Amount);
        return type == SupplierPaymentType.Advance ? advanceAmount - paid : (p.HyundaiPoValue ?? 0) - paid;
    }

    private static async Task<decimal> ApprovedSupplierAmountAsync(AppDbContext db, int projectId, SupplierPaymentType type) =>
        (await db.Approvals.Where(a => a.ProjectId == projectId && a.Type == ApprovalType.SupplierPayment && a.RelatedId == (int)type &&
                                       (a.Status == ApprovalStatus.Approved || a.Status == ApprovalStatus.Modified)).ToListAsync())
        .Sum(a => a.ModifiedValue ?? a.RequestedValue ?? 0);

    /// <summary>
    /// Spec v2 ch 6.11 — REVIEW SUPPLIER PAYMENT (Finance) → APPROVE SUPPLIER PAYMENT (CEO). The request shows the CEO the client's advance
    /// and the project's cash position; Finance records the payment only after the approval.
    /// </summary>
    public async Task RequestSupplierPaymentApprovalAsync(int actorId, int projectId, SupplierPaymentType type, string? notes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.FinanceSpecialist);
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent).Include(x => x.SupplierPayments)
            .Include(x => x.Instalments).ThenInclude(i => i.Payments)
            .FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        await RequireSupplierPaymentOpenAsync(db, p, type);
        Require(!await db.Approvals.AnyAsync(a => a.ProjectId == p.Id && a.Type == ApprovalType.SupplierPayment && a.RelatedId == (int)type && a.Status == ApprovalStatus.Pending),
            "This payment is already waiting for the CEO's approval.");
        var paidOfType = p.SupplierPayments.Where(s => s.Type == type).Sum(s => s.Amount);
        var approvedOpen = await ApprovedSupplierAmountAsync(db, p.Id, type) - paidOfType;
        Require(approvedOpen <= 0.01m, $"The CEO has already approved {Labels.Money2(approvedOpen)} — record the payment.");
        var amount = SupplierAmountDue(p, type, HyundaiAdvanceAmount(p));
        Require(amount > 0.01m, "Nothing is left to pay for this payment.");

        var advance = p.Instalments.Where(i => i.IsAdvance).ToList();
        var advanceText = advance.Count == 0 ? "no advance in the client payment schedule"
            : $"{Labels.Money2(advance.Sum(i => i.PaidAmount))} of {Labels.Money2(advance.Sum(i => i.GrossAmount))} received" +
              (advance.All(i => i.State == InstalmentState.Paid) ? " ✓" : " — NOT fully received");
        var collected = p.Instalments.Sum(i => i.PaidAmount);
        var paidHyundai = p.SupplierPayments.Sum(s => s.Amount);
        var summary =
            $"Supplier: Hyundai Elevator (ref. {p.HyundaiReference})\nPayment: {(type == SupplierPaymentType.Advance ? $"Advance {settings.HyundaiAdvancePct:0.##}% (production order)" : "Balance (before factory release)")}\n" +
            $"Amount: {Labels.Money2(amount)}\nHyundai PO value: {Labels.Money2(p.HyundaiPoValue)} · already paid {Labels.Money2(paidHyundai)}\n" +
            $"Client advance: {advanceText}\nCollected from the client: {Labels.Money2(collected)} · net cash position after this payment: {Labels.Money2(collected - paidHyundai - amount)}" +
            (string.IsNullOrWhiteSpace(notes) ? "" : $"\nFinance: {notes.Trim()}");
        await CreateApprovalAsync(db, p, actor, ApprovalType.SupplierPayment, Role.Ceo,
            $"Supplier payment — Hyundai {type.Humanize().ToLowerInvariant()} {Labels.Money2(amount)}", summary, (int)type,
            requestedValue: amount, recommendation: notes);
        await db.SaveChangesAsync();
    }

    private static async Task RequireSupplierPaymentOpenAsync(AppDbContext db, Project p, SupplierPaymentType type)
    {
        var taskType = type == SupplierPaymentType.Advance ? TaskType.PayHyundaiAdvance : TaskType.PayHyundaiBalance;
        Require(await db.Tasks.AnyAsync(t => t.ProjectId == p.Id && t.Type == taskType && t.Status == WorkTaskStatus.Open),
            type == SupplierPaymentType.Advance
                ? "The Hyundai advance becomes payable once the contract is signed and the project is technically verified."
                : "The Hyundai balance is paid once production has requested it.");
    }

    /// <summary>Tasks 6.3 / 6.4 — record a CEO-approved Hyundai payment (SWIFT reference; the confirmation file is optional).</summary>
    public async Task RecordHyundaiPaymentAsync(int actorId, int projectId, SupplierPaymentType type, PaymentInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.FinanceSpecialist);
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent).Include(x => x.SupplierPayments).Include(x => x.Instalments)
            .FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        await RequireSupplierPaymentOpenAsync(db, p, type);
        var errors = new List<string>();
        if (input.PaidOn is null) errors.Add("Payment date");
        if (input.Amount is not > 0) errors.Add("Amount");
        if (string.IsNullOrWhiteSpace(input.Reference)) errors.Add("SWIFT reference");
        ThrowIfAny(errors, "The Hyundai payment is incomplete.");
        var approved = await ApprovedSupplierAmountAsync(db, p.Id, type) - p.SupplierPayments.Where(s => s.Type == type).Sum(s => s.Amount);
        Require(approved > 0.01m, "The CEO must approve this supplier payment first — request the CEO's approval.");
        Require(input.Amount <= approved + 0.01m, $"The CEO approved {Labels.Money2(approved)} — the amount is higher.");

        var po = p.HyundaiPoValue ?? 0;
        var paidBefore = p.SupplierPayments.Sum(s => s.Amount);
        Require(paidBefore + input.Amount <= po + 0.01m, $"This would pay Hyundai more than the PO value ({Labels.Money2(po)}).");

        ProjectDocument? doc = null;
        if (input.Proof is { } proof)
        {
            doc = await AddDocumentAsync(db, p, actor, DocumentCategory.PaymentProof, proof, $"Hyundai {type.Humanize()} SWIFT {input.Reference}");
            await db.SaveChangesAsync();
        }
        var payment = new SupplierPayment
        {
            ProjectId = p.Id, Type = type, PaidOn = input.PaidOn!.Value, Amount = input.Amount!.Value, SwiftReference = input.Reference.Trim(),
            DocumentId = doc?.Id, RecordedById = actor.Id, RecordedAt = Now
        };
        p.SupplierPayments.Add(payment);
        var paid = paidBefore + payment.Amount;
        Log(db, p, actor, $"Hyundai {type.Humanize()} payment recorded", $"{Labels.Money2(payment.Amount)} SWIFT {payment.SwiftReference}. Paid to Hyundai: {Labels.Money2(paid)} of {Labels.Money2(po)}");

        if (type == SupplierPaymentType.Advance && paid >= HyundaiAdvanceAmount(p) - 0.01m)
        {
            await CompleteTasksAsync(db, p, actor, "Hyundai advance paid", null, TaskType.PayHyundaiAdvance);
            SetFinance(db, p, FinanceStatus.HyundaiAdvancePaid, actor, $"HYUNDAI {settings.HyundaiAdvancePct:0.##}% ADVANCE PAID ✓");
            // This event triggers Phase 7 — Production. Finance has no active task during production.
            p.ProductionStartDate = payment.PaidOn;
            p.ProductionLeadTimeDays = settings.ProductionLeadTimeDays;
            p.ExpectedProductionCompletion = payment.PaidOn.AddDays(p.ProductionLeadTimeDays);
            SetProduction(db, p, ProductionStatus.ProductionStarted, actor,
                $"Advance paid {payment.PaidOn:dd MMM} · lead time ~{p.ProductionLeadTimeDays} days · expected completion ~{p.ExpectedProductionCompletion:dd MMM yyyy}");
            await OpenTaskAsync(db, p, TaskType.MonitorProduction, Role.SupplyChainSpecialist, p.ExpectedProductionCompletion,
                "Monitor production with Hyundai",
                $"Expected completion ~{p.ExpectedProductionCompletion:dd MMM yyyy}. Request the balance payment when production is near completion.");
        }
        else if (type == SupplierPaymentType.Balance && paid >= po - 0.01m)
        {
            await CompleteTasksAsync(db, p, actor, "Hyundai paid 100%", null, TaskType.PayHyundaiBalance);
            SetFinance(db, p, FinanceStatus.HyundaiFullyPaid, actor, "HYUNDAI 100% PAID ✓ — Financial Gate #2");
            await OpenTaskAsync(db, p, TaskType.FactoryRelease, Role.SupplyChainSpecialist, WorkingDays.Add(Today, 3),
                "Factory release / ready for shipment", "Hyundai is paid in full — the factory release is now allowed.");
        }
        await db.SaveChangesAsync();
    }

    public static readonly IReadOnlyDictionary<ProductionStatus, ProductionStatus> NextProductionStep = new Dictionary<ProductionStatus, ProductionStatus>
    {
        [ProductionStatus.ProductionStarted] = ProductionStatus.InProduction,
        [ProductionStatus.InProduction] = ProductionStatus.BalancePaymentRequested,
        [ProductionStatus.BalancePaymentRequested] = ProductionStatus.ReadyForShipment,
        [ProductionStatus.ReadyForShipment] = ProductionStatus.Shipped,
        [ProductionStatus.Shipped] = ProductionStatus.Delivered,
        [ProductionStatus.Delivered] = ProductionStatus.Installed,
    };

    /// <summary>Phase 7 — advance production one step. Balance request re-activates Finance; factory release needs Gate #2.</summary>
    public async Task AdvanceProductionAsync(int actorId, int projectId, string? notes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent).Include(x => x.Instalments).Include(x => x.SupplierPayments)
            .FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        Require(NextProductionStep.TryGetValue(p.ProductionStatus, out var next), "Production has not started or is already complete.");
        var actor = next == ProductionStatus.BalancePaymentRequested
            ? await ActorAsync(db, actorId, Role.SupplyChainSpecialist, Role.FinanceSpecialist)
            : await ActorAsync(db, actorId, Role.SupplyChainSpecialist);

        switch (next)
        {
            case ProductionStatus.BalancePaymentRequested:
                var po = p.HyundaiPoValue ?? 0;
                var paid = p.SupplierPayments.Sum(s => s.Amount);
                SetProduction(db, p, next, actor, $"PRODUCTION NEAR COMPLETION / BALANCE PAYMENT REQUESTED. {notes}");
                await OpenTaskAsync(db, p, TaskType.PayHyundaiBalance, Role.FinanceSpecialist, WorkingDays.Add(Today, 3), "PAY HYUNDAI BALANCE",
                    $"Hyundai Value: {Labels.Money2(po)}\nAdvance Paid: {Labels.Money2(paid)}\nBalance: {Labels.Money2(po - paid)}\nRequired: Before Factory Release");
                await TriggerInstalmentsAsync(db, p, actor, p.Instalments, InstalmentTrigger.BeforeShipment);
                break;
            case ProductionStatus.ReadyForShipment:
                Require(p.FinanceStatus == FinanceStatus.HyundaiFullyPaid, "Factory release is blocked until Hyundai is paid 100% (Financial Gate #2).");
                SetProduction(db, p, next, actor, $"FACTORY RELEASE / READY FOR SHIPMENT. {notes}");
                await CompleteTasksAsync(db, p, actor, "Factory released", null, TaskType.MonitorProduction, TaskType.FactoryRelease);
                break;
            case ProductionStatus.Delivered:
                SetProduction(db, p, next, actor, notes);
                await TriggerInstalmentsAsync(db, p, actor, p.Instalments, InstalmentTrigger.Delivery);
                break;
            case ProductionStatus.Installed:
                SetProduction(db, p, next, actor, notes);
                await TriggerInstalmentsAsync(db, p, actor, p.Instalments, InstalmentTrigger.Installation);
                break;
            default:
                SetProduction(db, p, next, actor, notes);
                break;
        }
        await db.SaveChangesAsync();
    }

    public async Task UpdateExpectedCompletionAsync(int actorId, int projectId, DateOnly expected, string reason)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.SupplyChainSpecialist);
        var p = await ProjectAsync(db, projectId);
        Require(p.ProductionStatus is ProductionStatus.ProductionStarted or ProductionStatus.InProduction, "Production is not running.");
        Require(!string.IsNullOrWhiteSpace(reason), "Give a reason for the change.");
        Log(db, p, actor, "Expected production completion changed", $"{p.ExpectedProductionCompletion:dd MMM yyyy} → {expected:dd MMM yyyy}. {reason}");
        p.ExpectedProductionCompletion = expected;
        p.NearCompletionAlertSent = false;
        foreach (var t in await db.Tasks.Where(t => t.ProjectId == p.Id && t.Type == TaskType.MonitorProduction && t.Status == WorkTaskStatus.Open).ToListAsync())
            t.DueDate = expected;
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- alerts

    /// <summary>
    /// Periodic checks: overdue client payments (alert Finance, escalate to the CEO after N days), overdue tasks,
    /// and production nearing completion (re-activate Finance before shipment).
    /// </summary>
    public async Task<int> RunAlertsAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        var today = Today;
        var count = 0;

        var dueInstalments = await db.Instalments.Include(i => i.Invoice).Include(i => i.Payments).Include(i => i.Project)
            .Where(i => i.State == InstalmentState.Due).ToListAsync();
        foreach (var i in dueInstalments.Where(i => Collection(i, today, settings.PaymentDueSoonDays) == CollectionStatus.Overdue))
        {
            var days = today.DayNumber - i.DueDate!.Value.DayNumber;
            var level = days >= settings.OverdueEscalationDays ? 2 : 1;
            if (level <= i.OverdueAlertLevel) continue;
            var invoice = i.Invoice is null ? "" : $" (invoice {i.Invoice.InvoiceNo})";
            var msg = $"{i.Project!.Code} · instalment {i.Name}{invoice} is {days} day(s) overdue. Outstanding {Labels.Money2(i.Outstanding)}.";
            if (i.OverdueAlertLevel < 1) Notify(db, i.Project, null, Role.FinanceSpecialist, "Client payment OVERDUE", msg, alert: true);
            if (level == 2) Notify(db, i.Project, null, Role.Ceo, "Escalation: client payment overdue", msg, alert: true);
            i.OverdueAlertLevel = level;
            count++;
        }

        var overdueTasks = await db.Tasks.Include(t => t.Project)
            .Where(t => t.Status == WorkTaskStatus.Open && !t.OverdueNotified && t.DueDate != null).ToListAsync();
        foreach (var t in overdueTasks.Where(t => t.DueDate < today))
        {
            Notify(db, t.Project, t.AssignedUserId, t.AssignedUserId is null ? t.AssignedRole : null, $"Overdue task: {t.Title}",
                $"{t.Project!.Code} · was due {t.DueDate:dd MMM yyyy}", alert: true);
            t.OverdueNotified = true;
            count++;
        }

        var running = await db.Projects.Where(p => !p.NearCompletionAlertSent && p.ExpectedProductionCompletion != null &&
                                                   (p.ProductionStatus == ProductionStatus.ProductionStarted || p.ProductionStatus == ProductionStatus.InProduction)).ToListAsync();
        foreach (var p in running.Where(p => p.ExpectedProductionCompletion!.Value.DayNumber - today.DayNumber <= settings.NearCompletionAlertDays))
        {
            var msg = $"{p.Code}: production expected to complete {p.ExpectedProductionCompletion:dd MMM yyyy}. Request the Hyundai balance payment before factory release.";
            Notify(db, p, null, Role.SupplyChainSpecialist, "Production near completion", msg, alert: true);
            Notify(db, p, null, Role.FinanceSpecialist, "Hyundai balance payment coming up", msg, alert: true);
            p.NearCompletionAlertSent = true;
            count++;
        }
        await db.SaveChangesAsync();
        return count;
    }
}
