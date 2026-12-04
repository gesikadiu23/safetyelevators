using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>
/// Phase 6 — Finance (two parallel ledgers: CLIENT → SAFETY and SAFETY → HYUNDAI) and Phase 7 — Production.
/// Financial Gate #1: client advance confirmed → Hyundai 30% advance → production starts.
/// Financial Gate #2: Hyundai 100% paid → factory release / ready for shipment.
/// </summary>
public partial class WorkflowService
{
    private async Task TriggerInstalmentsAsync(AppDbContext db, Project p, AppUser actor, IEnumerable<ClientInstalment> instalments, InstalmentTrigger trigger)
    {
        await db.SaveChangesAsync(); // make sure instalments have ids for task links
        foreach (var i in instalments.Where(i => i.Trigger == trigger && i.State == InstalmentState.Pending).OrderBy(i => i.Sequence))
        {
            i.State = InstalmentState.AwaitingInvoice;
            i.TriggeredOn = Today;
            await OpenTaskAsync(db, p, TaskType.IssueClientInvoice, Role.Finance, WorkingDays.Add(Today, settings.InvoiceWorkingDays),
                $"Issue Client Invoice — {i.Name} ({i.Percent:0.##}%)",
                $"Amount {Labels.Money2(i.NetAmount)} + VAT {Labels.Money2(i.VatAmount)} = {Labels.Money2(i.GrossAmount)}. Trigger: {trigger.Humanize()}.", i.Id);
            Log(db, p, actor, "Client instalment triggered", $"{i.Name}: {Labels.Money2(i.GrossAmount)} ({trigger.Humanize()})");
        }
    }

    private static async Task<ClientInstalment> InstalmentAsync(AppDbContext db, int id) =>
        await db.Instalments.Include(i => i.Invoice).Include(i => i.Payments).FirstOrDefaultAsync(i => i.Id == id)
        ?? throw new WorkflowException("Instalment not found.");

    /// <summary>Task 6.1 — Issue client invoice.</summary>
    public async Task IssueInvoiceAsync(int actorId, int instalmentId, InvoiceInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.Finance);
        var i = await InstalmentAsync(db, instalmentId);
        var p = await ProjectAsync(db, i.ProjectId);
        Require(i.State == InstalmentState.AwaitingInvoice, "This instalment is not waiting for an invoice.");
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(input.InvoiceNo)) errors.Add("Invoice No.");
        if (input.InvoiceDate is null) errors.Add("Invoice date");
        ThrowIfAny(errors, "The invoice is incomplete.");
        Require(!await db.Invoices.AnyAsync(x => x.InvoiceNo == input.InvoiceNo.Trim()), $"Invoice No. {input.InvoiceNo} already exists.");
        var due = input.DueDate ?? input.InvoiceDate!.Value.AddDays(i.PaymentTermDays);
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
        i.State = InstalmentState.Invoiced;
        await CompleteTasksAsync(db, p, actor, $"Invoice {i.Invoice.InvoiceNo} issued", i.Id, TaskType.IssueClientInvoice);
        if (p.FinanceStatus == FinanceStatus.AwaitingInvoice)
            SetFinance(db, p, FinanceStatus.InvoiceIssued, actor, $"CONTRACT SIGNED → INVOICE ISSUED ({i.Invoice.InvoiceNo})");
        Log(db, p, actor, "Invoice issued", $"{i.Invoice.InvoiceNo} · {i.Name} · {Labels.Money2(i.Invoice.Amount)} · due {due:dd MMM yyyy}");
        await OpenTaskAsync(db, p, TaskType.CollectClientPayment, Role.Finance, due,
            $"Collect Client Payment — {i.Invoice.InvoiceNo}", $"{i.Name}: {Labels.Money2(i.Invoice.Amount)} due {due:dd MMM yyyy}.", i.Id);
        await db.SaveChangesAsync();
    }

    /// <summary>Task 6.2 — record a (partial) client payment.</summary>
    public async Task RecordClientPaymentAsync(int actorId, int instalmentId, PaymentInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.Finance);
        var i = await InstalmentAsync(db, instalmentId);
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent).Include(x => x.Instalments).ThenInclude(x => x.Payments)
            .FirstAsync(x => x.Id == i.ProjectId);
        Require(i.State == InstalmentState.Invoiced && i.Invoice is not null, "Payments are recorded against an issued, unpaid invoice.");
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
        Log(db, p, actor, "Client payment recorded", $"{i.Invoice!.InvoiceNo}: {Labels.Money2(input.Amount)} ({input.Reference}). Outstanding {Labels.Money2(i.Outstanding)}");

        if (i.Outstanding <= 0.01m)
        {
            i.State = InstalmentState.Paid;
            await CompleteTasksAsync(db, p, actor, "Paid in full", i.Id, TaskType.CollectClientPayment);
            if (i.IsAdvance && p.Instalments.Where(x => x.IsAdvance).All(x => x.State == InstalmentState.Paid) && p.FinanceStatus < FinanceStatus.ClientAdvanceConfirmed)
            {
                SetFinance(db, p, FinanceStatus.ClientAdvanceConfirmed, actor, "CLIENT ADVANCE PAYMENT CONFIRMED ✓ — Financial Gate #1");
                await TryOpenHyundaiAdvanceAsync(db, p, actor);
            }
        }
        await db.SaveChangesAsync();
    }

    /// <summary>Task 6.3 opens only after Gate #1 (and, by default, after the Technically Verified gate).</summary>
    private async Task TryOpenHyundaiAdvanceAsync(AppDbContext db, Project p, AppUser actor)
    {
        if (p.FinanceStatus != FinanceStatus.ClientAdvanceConfirmed) return;
        if (await db.Tasks.AnyAsync(t => t.ProjectId == p.Id && t.Type == TaskType.PayHyundaiAdvance)) return;
        if (settings.RequireTechnicalVerificationBeforeHyundaiAdvance && p.TechnicalStatus != TechnicalStatus.TechnicallyVerified)
        {
            Log(db, p, actor, "Hyundai advance on hold", "Client advance confirmed — waiting for the Technically Verified gate before ordering production.");
            Notify(db, p, null, Role.Engineer, "Technical verification is now blocking production",
                $"{p.Code}: the client advance is paid. The Hyundai order waits for Technically Verified.", alert: true);
            return;
        }
        var po = p.HyundaiPoValue ?? 0;
        var advance = Math.Round(po * settings.HyundaiAdvancePct / 100m, 2);
        await OpenTaskAsync(db, p, TaskType.PayHyundaiAdvance, Role.Finance, WorkingDays.Add(Today, 2), "PAY HYUNDAI ADVANCE",
            $"Hyundai Contract/PO Value: {Labels.Money2(po)}\nAdvance: {settings.HyundaiAdvancePct:0.##}%\nAmount to Pay: {Labels.Money2(advance)}\n" +
            $"Beneficiary: Hyundai Elevator\nProject ID: {p.Code} / Hyundai ref. {p.HyundaiReference}");
    }

    public decimal HyundaiAdvanceAmount(Project p) => Math.Round((p.HyundaiPoValue ?? 0) * settings.HyundaiAdvancePct / 100m, 2);

    /// <summary>Tasks 6.3 / 6.4 — record a Hyundai payment with its SWIFT confirmation.</summary>
    public async Task RecordHyundaiPaymentAsync(int actorId, int projectId, SupplierPaymentType type, PaymentInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.Finance);
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent).Include(x => x.SupplierPayments).Include(x => x.Instalments)
            .FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        var taskType = type == SupplierPaymentType.Advance ? TaskType.PayHyundaiAdvance : TaskType.PayHyundaiBalance;
        Require(await db.Tasks.AnyAsync(t => t.ProjectId == p.Id && t.Type == taskType && t.Status == WorkTaskStatus.Open),
            type == SupplierPaymentType.Advance
                ? "The Hyundai advance can only be paid after the client advance is confirmed (Financial Gate #1)."
                : "The Hyundai balance is paid once production has requested it.");
        var errors = new List<string>();
        if (input.PaidOn is null) errors.Add("Payment date");
        if (input.Amount is not > 0) errors.Add("Amount");
        if (string.IsNullOrWhiteSpace(input.Reference)) errors.Add("SWIFT reference");
        if (input.Proof is null) errors.Add("SWIFT / payment confirmation upload");
        ThrowIfAny(errors, "The Hyundai payment is incomplete.");

        var po = p.HyundaiPoValue ?? 0;
        var paidBefore = p.SupplierPayments.Sum(s => s.Amount);
        Require(paidBefore + input.Amount <= po + 0.01m, $"This would pay Hyundai more than the PO value ({Labels.Money2(po)}).");

        var doc = await AddDocumentAsync(db, p, actor, DocumentCategory.PaymentProof, input.Proof!, $"Hyundai {type.Humanize()} SWIFT {input.Reference}");
        await db.SaveChangesAsync();
        var payment = new SupplierPayment
        {
            ProjectId = p.Id, Type = type, PaidOn = input.PaidOn!.Value, Amount = input.Amount!.Value, SwiftReference = input.Reference.Trim(),
            DocumentId = doc.Id, RecordedById = actor.Id, RecordedAt = Now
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
            await OpenTaskAsync(db, p, TaskType.MonitorProduction, Role.Production, p.ExpectedProductionCompletion,
                "Monitor production with Hyundai",
                $"Expected completion ~{p.ExpectedProductionCompletion:dd MMM yyyy}. Request the balance payment when production is near completion.");
        }
        else if (type == SupplierPaymentType.Balance && paid >= po - 0.01m)
        {
            await CompleteTasksAsync(db, p, actor, "Hyundai paid 100%", null, TaskType.PayHyundaiBalance);
            SetFinance(db, p, FinanceStatus.HyundaiFullyPaid, actor, "HYUNDAI 100% PAID ✓ — Financial Gate #2");
            await OpenTaskAsync(db, p, TaskType.FactoryRelease, Role.Production, WorkingDays.Add(Today, 3),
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
            ? await ActorAsync(db, actorId, Role.Production, Role.Finance)
            : await ActorAsync(db, actorId, Role.Production);

        switch (next)
        {
            case ProductionStatus.BalancePaymentRequested:
                var po = p.HyundaiPoValue ?? 0;
                var paid = p.SupplierPayments.Sum(s => s.Amount);
                SetProduction(db, p, next, actor, $"PRODUCTION NEAR COMPLETION / BALANCE PAYMENT REQUESTED. {notes}");
                await OpenTaskAsync(db, p, TaskType.PayHyundaiBalance, Role.Finance, WorkingDays.Add(Today, 3), "PAY HYUNDAI BALANCE",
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
        var actor = await ActorAsync(db, actorId, Role.Production);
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

        var invoiced = await db.Instalments.Include(i => i.Invoice).Include(i => i.Payments).Include(i => i.Project)
            .Where(i => i.State == InstalmentState.Invoiced).ToListAsync();
        foreach (var i in invoiced.Where(i => Collection(i, today, settings.PaymentDueSoonDays) == CollectionStatus.Overdue))
        {
            var days = today.DayNumber - i.Invoice!.DueDate.DayNumber;
            var level = days >= settings.OverdueEscalationDays ? 2 : 1;
            if (level <= i.OverdueAlertLevel) continue;
            var msg = $"{i.Project!.Code} · invoice {i.Invoice.InvoiceNo} ({i.Name}) is {days} day(s) overdue. Outstanding {Labels.Money2(i.Outstanding)}.";
            if (i.OverdueAlertLevel < 1) Notify(db, i.Project, null, Role.Finance, "Client payment OVERDUE", msg, alert: true);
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
            Notify(db, p, null, Role.Production, "Production near completion", msg, alert: true);
            Notify(db, p, null, Role.Finance, "Hyundai balance payment coming up", msg, alert: true);
            p.NearCompletionAlertSent = true;
            count++;
        }
        await db.SaveChangesAsync();
        return count;
    }
}
