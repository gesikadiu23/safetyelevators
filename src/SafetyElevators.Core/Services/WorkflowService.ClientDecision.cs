using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>Phase 3 — Sales Agent / client decision.</summary>
public partial class WorkflowService
{
    private static readonly ProjectStatus[] AwaitingClientStatuses =
    [
        ProjectStatus.QuotationSent, ProjectStatus.AwaitingClientFeedback, ProjectStatus.UnderEvaluation, ProjectStatus.CommercialNegotiation
    ];

    /// <summary>States in which the client's final decision (won / lost) can be recorded.</summary>
    private static readonly ProjectStatus[] DecisionStatuses = [.. AwaitingClientStatuses, ProjectStatus.DecisionPostponed];

    /// <summary>
    /// TASK 3.1 — Spec v2 ch 3: the quotation counts as sent only once delivery is recorded. The system does not deliver e-mail yet, so the
    /// Sales Agent marks it as sent with recipient, date and method; the follow-up deadline runs from that date.
    /// </summary>
    public async Task MarkQuotationSentAsync(int actorId, int quotationId, QuotationSentInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var q = await db.Quotations.Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == quotationId) ?? throw new WorkflowException("Quotation not found.");
        var p = await ProjectAsync(db, q.ProjectId);
        RequireSalesOwner(p, actor);
        RequireStatus(p, ProjectStatus.QuotationReady);
        Require(q.Status == QuotationStatus.Released, "Only the released quotation can be sent.");
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(input.Recipient)) errors.Add("Recipient (person and e-mail or address)");
        if (input.SentOn is null) errors.Add("Date sent");
        else if (input.SentOn > Today) errors.Add("The date sent cannot be in the future");
        else if (q.ReleasedAt is { } released && input.SentOn < DateOnly.FromDateTime(released)) errors.Add("The date sent cannot be before the quotation was released");
        if (input.Method is null) errors.Add("How it was sent");
        ThrowIfAny(errors, "Record how the quotation reached the client.");
        var sentOn = input.SentOn!.Value;
        var method = input.Method!.Value;
        var recipient = input.Recipient.Trim();

        q.Status = QuotationStatus.Sent;
        q.SentAt = sentOn == Today ? Now : sentOn.ToDateTime(new TimeOnly(12, 0));
        var attachments = new List<string> { $"{q.Number}.pdf", "Technical specifications" };
        attachments.AddRange(q.Lines.Where(l => l.DrawingRef != null).Select(l => l.DrawingRef!));
        db.Messages.Add(new OutboundMessage
        {
            ProjectId = p.Id, To = recipient, Subject = $"Quotation {q.Number} — {p.Name}", Body = input.Notes ?? "", Method = method,
            Attachments = string.Join("; ", attachments), SentById = actor.Id, SentAt = q.SentAt.Value
        });
        var how = $"{q.Number} sent to {recipient} ({method.Humanize()}, {sentOn:dd MMM yyyy})";
        await CompleteTasksAsync(db, p, actor, how, null, TaskType.SendQuotationToClient);
        SetStatus(db, p, ProjectStatus.QuotationSent, actor, how);
        var due = WorkingDays.Add(sentOn, settings.FollowUpWorkingDays);
        await OpenTaskAsync(db, p, TaskType.FollowUpClient, Role.SalesAgent, due < Today ? Today : due,
            "Follow Up Client", $"Follow up quotation {q.Number}. This task can only be closed by recording the outcome.", q.Id);
        await db.SaveChangesAsync();
    }

    /// <summary>TASK 3.2 — cannot be closed without a follow-up outcome.</summary>
    public async Task RecordFollowUpAsync(int actorId, int taskId, FollowUpInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var task = await db.Tasks.FindAsync(taskId) ?? throw new WorkflowException("Task not found.");
        Require(task.Type == TaskType.FollowUpClient && task.IsOpen, "This is not an open follow-up task.");
        var p = await ProjectAsync(db, task.ProjectId);
        RequireSalesOwner(p, actor);
        RequireStatus(p, AwaitingClientStatuses);
        Require(input.Outcome is not null, "Select the follow-up outcome. A follow-up cannot be closed without one.");

        var lastSent = await db.Quotations.Where(q => q.ProjectId == p.Id && q.SentAt != null).OrderByDescending(q => q.Revision).FirstOrDefaultAsync()
                       ?? throw new WorkflowException("No quotation has been sent yet.");
        string outcomeText;

        switch (input.Outcome)
        {
            case FollowUpOutcome.NoResponse:
                outcomeText = "No response";
                SetStatus(db, p, ProjectStatus.AwaitingClientFeedback, actor, input.Notes);
                await OpenTaskAsync(db, p, TaskType.FollowUpClient, Role.SalesAgent, WorkingDays.Add(Today, settings.NoResponseFollowUpWorkingDays),
                    "Follow Up Client (no response yet)", $"Previous follow-up: no response. {input.Notes}", lastSent.Id);
                break;

            case FollowUpOutcome.UnderEvaluation:
                Require(input.ExpectedDecisionDate is { } d && d >= Today, "Enter the expected client decision date (today or later).");
                outcomeText = $"Under evaluation — decision expected {input.ExpectedDecisionDate:dd MMM yyyy}";
                SetStatus(db, p, ProjectStatus.UnderEvaluation, actor, outcomeText);
                await OpenTaskAsync(db, p, TaskType.FollowUpClient, Role.SalesAgent, input.ExpectedDecisionDate,
                    "Follow Up Client — expected decision date", input.Notes, lastSent.Id);
                break;

            case FollowUpOutcome.TechnicalChange:
                Require(!string.IsNullOrWhiteSpace(input.TechnicalChange), "Describe the technical clarification / change the client asked for.");
                outcomeText = $"Technical change requested: {input.TechnicalChange}";
                SetStatus(db, p, ProjectStatus.TechnicalRevisionRequired, actor, input.TechnicalChange);
                await OpenTaskAsync(db, p, TaskType.ReviseQuotation, Role.QuotationSpecialist, WorkingDays.Add(Today, 3),
                    "Revise quotation — technical change requested by client", input.TechnicalChange);
                break;

            case FollowUpOutcome.DecisionPostponed:
                // Spec v2 ch 3: DECISION POSTPONED is not a loss — the project stays active with a re-contact date.
                Require(input.RecontactDate is { } rd && rd > Today, "Enter the re-contact date (after today).");
                outcomeText = $"Decision postponed — re-contact {input.RecontactDate:dd MMM yyyy}";
                SetStatus(db, p, ProjectStatus.DecisionPostponed, actor, outcomeText);
                await OpenTaskAsync(db, p, TaskType.RecontactClient, Role.SalesAgent, input.RecontactDate,
                    $"Re-contact Client: {input.RecontactDate:dd MMMM yyyy}", $"Client decision postponed. {input.Notes}", lastSent.Id);
                break;

            case FollowUpOutcome.Counteroffer:
                Require(input.CounterofferPrice is > 0, "Enter the client's counteroffer price.");
                var price = input.CounterofferPrice!.Value;
                var margin = PriceCalculator.MarginPct(lastSent.TotalCost, price);
                const Role approver = Role.Ceo;   // spec v2 ch 3: every commercial revision is approved by the CEO
                outcomeText = $"Counteroffer {Labels.Money(price)}";
                SetStatus(db, p, ProjectStatus.CommercialNegotiation, actor, outcomeText);

                var co = new Counteroffer
                {
                    ProjectId = p.Id, QuotationId = lastSent.Id, RequestedPrice = price, ImpliedMarginPct = margin, Notes = input.Notes,
                    RequiredApprover = approver, Status = ApprovalStatus.Pending,
                    RecordedById = actor.Id, RecordedAt = Now
                };
                db.Counteroffers.Add(co);
                await db.SaveChangesAsync();

                {
                    await CreateApprovalAsync(db, p, actor, ApprovalType.Counteroffer, approver, $"Counteroffer — {p.Name}",
                        $"Client: {p.Customer!.CompanyName}\nQuoted: {Labels.Money(lastSent.TotalSellingPrice)} ({lastSent.Number}, margin {lastSent.MarginPct:0.##}%)\n" +
                        $"Counteroffer: {Labels.Money(price)} → margin {margin:0.##}%\nSales notes: {input.Notes}",
                        co.Id, requestedValue: price, requestedMargin: margin);
                }
                break;

            default:
                throw new WorkflowException("Unknown outcome.");
        }

        task.Status = WorkTaskStatus.Completed;
        task.CompletedAt = Now;
        task.CompletedById = actor.Id;
        task.Outcome = string.IsNullOrWhiteSpace(input.Notes) ? outcomeText : $"{outcomeText}. {input.Notes}";
        Log(db, p, actor, "Follow-up recorded", task.Outcome);
        await db.SaveChangesAsync();
    }

    public static List<string> ValidateLost(LostInput i)
    {
        var e = new List<string>();
        if (i.PrimaryReason is null) e.Add("Primary loss reason");
        if (i.WinningCompetitor is null) e.Add("Winning competitor (choose Unknown if not known)");
        if (i.ReasonStatedByClient is null) e.Add("Reason stated directly by client? (Yes / No)");
        if (i.InformationSource is null) e.Add("Source of information");
        if (string.IsNullOrWhiteSpace(i.Comments)) e.Add("Sales Agent comments");
        if (i.WinningPrice is < 0) e.Add("Winning price cannot be negative");
        if (i.PrimaryReason == LossReason.ProjectPostponed && i.RecontactDate is null) e.Add("Re-contact date (project postponed)");
        if (i.PrimaryReason == LossReason.Other && string.IsNullOrWhiteSpace(i.Comments)) e.Add("Describe the 'Other' reason in the comments");
        return e;
    }

    /// <summary>E — the quotation is rejected. A Lost Opportunity Form is mandatory; the agent cannot just mark it "Lost".</summary>
    public async Task MarkLostAsync(int actorId, int projectId, LostInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var p = await ProjectAsync(db, projectId);
        RequireSalesOwner(p, actor);
        Require(!p.IsClosed && !p.IsWon, "The project is already closed.");
        ThrowIfAny(ValidateLost(input), "The Lost Opportunity Form is incomplete.");
        if (input.PrimaryReason == LossReason.ProjectPostponed) Require(input.RecontactDate > Today, "The re-contact date must be in the future.");

        var ours = await db.Quotations.Where(q => q.ProjectId == p.Id && q.SentAt != null).OrderByDescending(q => q.Revision)
            .Select(q => (decimal?)q.TotalSellingPrice).FirstOrDefaultAsync();
        var rec = new LostRecord
        {
            ProjectId = p.Id, PrimaryReason = input.PrimaryReason!.Value, WinningCompetitor = input.WinningCompetitor!.Value,
            WinningBrand = input.WinningBrand, WinningPrice = input.WinningPrice, OurPrice = ours,
            WinningTechnicalSolution = input.WinningTechnicalSolution, WinningPaymentTerms = input.WinningPaymentTerms,
            ReasonStatedByClient = input.ReasonStatedByClient!.Value, InformationSource = input.InformationSource!.Value,
            Comments = input.Comments.Trim(), RecontactDate = input.RecontactDate, RecordedById = actor.Id, RecordedAt = Now
        };
        if (ours is { } o && input.WinningPrice is { } w && o > 0)
        {
            rec.DifferenceAmount = o - w;
            rec.DifferencePct = Math.Round((o - w) / o * 100m, 2);
        }
        db.LostRecords.Add(rec);

        await CancelOpenTasksAsync(db, p, actor, "Project closed lost");
        foreach (var a in await db.Approvals.Where(a => a.ProjectId == p.Id && a.Status == ApprovalStatus.Pending).ToListAsync())
        {
            a.Status = ApprovalStatus.Cancelled;
            a.DecisionComment = "Project closed lost";
        }
        SetStatus(db, p, ProjectStatus.ClosedLost, actor,
            $"{rec.PrimaryReason.Humanize()} — {(rec.ReasonStatedByClient ? "confirmed by client" : "agent's assessment")}");

        if (rec.PrimaryReason == LossReason.ProjectPostponed)
            await OpenTaskAsync(db, p, TaskType.RecontactClient, Role.SalesAgent, rec.RecontactDate,
                $"Re-contact Client: {rec.RecontactDate:dd MMMM yyyy}", $"Project postponed. {rec.Comments}");
        await db.SaveChangesAsync();
    }

    /// <summary>Re-contact after a postponement: reopen the opportunity, postpone again, or close for good.</summary>
    public async Task RecordRecontactAsync(int actorId, int taskId, bool reopen, DateOnly? postponeTo, string notes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var task = await db.Tasks.FindAsync(taskId) ?? throw new WorkflowException("Task not found.");
        Require(task.Type == TaskType.RecontactClient && task.IsOpen, "This is not an open re-contact task.");
        var p = await ProjectAsync(db, task.ProjectId);
        RequireSalesOwner(p, actor);
        Require(!string.IsNullOrWhiteSpace(notes), "Record what the client said.");
        var postponed = p.Status == ProjectStatus.DecisionPostponed;
        Require(!postponed || reopen || postponeTo is not null,
            "The project is still active. To close it, record it as lost with the Lost Opportunity Form.");

        task.Status = WorkTaskStatus.Completed;
        task.CompletedAt = Now;
        task.CompletedById = actor.Id;

        if (reopen && postponed)
        {
            // The client is ready to decide: follow-up resumes on the quotation, or a refresh if it has expired.
            var sent = await db.Quotations.Where(q => q.ProjectId == p.Id && q.SentAt != null).OrderByDescending(q => q.Revision).FirstAsync();
            var expired = sent.SentAt!.Value.AddDays(sent.ValidityDays) < Now;
            task.Outcome = $"Client decision resumed. {notes}";
            if (expired)
            {
                SetStatus(db, p, ProjectStatus.TechnicalRevisionRequired, actor, $"Decision resumed — {sent.Number} has expired and must be refreshed");
                await OpenTaskAsync(db, p, TaskType.ReviseQuotation, Role.QuotationSpecialist, WorkingDays.Add(Today, 3),
                    "Revise quotation — validity expired while the decision was postponed", notes);
            }
            else
            {
                SetStatus(db, p, ProjectStatus.AwaitingClientFeedback, actor, "Client decision resumed");
                await OpenTaskAsync(db, p, TaskType.FollowUpClient, Role.SalesAgent, WorkingDays.Add(Today, settings.FollowUpWorkingDays),
                    "Follow Up Client — decision resumed", notes, sent.Id);
            }
        }
        else if (reopen)
        {
            // Nothing is deleted: the loss record is archived and no longer counts in the loss reports.
            foreach (var lost in await db.LostRecords.Where(l => l.ProjectId == p.Id && l.ReopenedAt == null).ToListAsync())
            {
                lost.ReopenedAt = Now;
                lost.ReopenedById = actor.Id;
                Log(db, p, actor, "Lost record archived on reopening",
                    $"{lost.PrimaryReason.Humanize()} recorded {lost.RecordedAt:dd MMM yyyy}: {lost.Comments}");
            }
            var sent = await db.Quotations.Where(q => q.ProjectId == p.Id && q.SentAt != null).OrderByDescending(q => q.Revision).FirstOrDefaultAsync();
            task.Outcome = $"Opportunity reopened. {notes}";
            if (sent is not null)
            {
                SetStatus(db, p, ProjectStatus.TechnicalRevisionRequired, actor, "Reopened after postponement — quotation to be refreshed");
                await OpenTaskAsync(db, p, TaskType.ReviseQuotation, Role.QuotationSpecialist, WorkingDays.Add(Today, 3),
                    "Revise quotation — postponed project reopened", notes);
            }
            else
            {
                SetStatus(db, p, ProjectStatus.Draft, actor, "Reopened after postponement");
                await OpenTaskAsync(db, p, TaskType.CompleteProjectRegistration, Role.SalesAgent, null,
                    "Complete project registration & submit for quotation", notes);
            }
        }
        else if (postponeTo is { } date)
        {
            Require(date > Today, "The new re-contact date must be in the future.");
            task.Outcome = $"Postponed again to {date:dd MMM yyyy}. {notes}";
            await OpenTaskAsync(db, p, TaskType.RecontactClient, Role.SalesAgent, date, $"Re-contact Client: {date:dd MMMM yyyy}", notes);
        }
        else
        {
            task.Outcome = $"Closed — no further follow-up. {notes}";
        }
        Log(db, p, actor, "Re-contact recorded", task.Outcome);
        await db.SaveChangesAsync();
    }

    public static List<string> ValidateWon(WonInput i)
    {
        var e = new List<string>();
        if (i.FinalAgreedValue is not > 0) e.Add("Final agreed value");
        if (i.FinalQuotationId is null) e.Add("Final quotation revision");
        if (string.IsNullOrWhiteSpace(i.PaymentTerms)) e.Add("Payment terms agreed");
        if (i.ExpectedContractDate is null) e.Add("Expected contract date");
        if (i.ExpectedDelivery is null) e.Add("Expected delivery");
        if (i.WrittenConfirmation is null && i.PurchaseOrder is null)
            e.Add("Documentary proof of acceptance (written confirmation, signed quotation or purchase order)");
        return e;
    }

    /// <summary>
    /// F — CLIENT CONFIRMED / WON → COMMERCIAL WON: closes Sales and opens Legal (Phase 5) and Technical Verification (Phase 4).
    /// Spec v2 ch 3: documentary proof is mandatory and the accepted price must be the CEO-approved price of the quotation.
    /// </summary>
    public async Task MarkWonAsync(int actorId, int projectId, WonInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var p = await ProjectAsync(db, projectId);
        RequireSalesOwner(p, actor);
        RequireStatus(p, DecisionStatuses);
        ThrowIfAny(ValidateWon(input), "The won confirmation is incomplete.");
        var q = await db.Quotations.Include(x => x.Lines).FirstOrDefaultAsync(x => x.Id == input.FinalQuotationId && x.ProjectId == p.Id)
                ?? throw new WorkflowException("Choose a quotation revision of this project.");
        Require(q.Status == QuotationStatus.Sent, "The accepted quotation must be the current revision sent to the client.");
        Require(Math.Abs(input.FinalAgreedValue!.Value - q.TotalSellingPrice) <= 1m,
            $"The agreed value must be the CEO-approved price of {q.Number} ({Labels.Money(q.TotalSellingPrice)}). " +
            "A different price is a counteroffer — record it as a follow-up so the CEO can approve it.");
        Require(input.ExpectedDelivery >= input.ExpectedContractDate, "Expected delivery must be after the expected contract date.");

        var rec = new WonRecord
        {
            ProjectId = p.Id, FinalAgreedValue = input.FinalAgreedValue!.Value, FinalQuotationId = q.Id, PaymentTerms = input.PaymentTerms.Trim(),
            ExpectedContractDate = input.ExpectedContractDate!.Value, ExpectedDelivery = input.ExpectedDelivery!.Value,
            SpecialConditions = input.SpecialConditions, WrittenConfirmationAttached = input.WrittenConfirmation is not null,
            RecordedById = actor.Id, RecordedAt = Now
        };
        if (input.WrittenConfirmation is { } wc)
        {
            var doc = await AddDocumentAsync(db, p, actor, DocumentCategory.ClientConfirmation, wc, "Written client confirmation");
            await db.SaveChangesAsync();
            rec.ConfirmationDocumentId = doc.Id;
        }
        if (input.PurchaseOrder is { } po)
        {
            var doc = await AddDocumentAsync(db, p, actor, DocumentCategory.PurchaseOrder, po, "Customer PO / tender award");
            await db.SaveChangesAsync();
            rec.PurchaseOrderDocumentId = doc.Id;
        }
        db.WonRecords.Add(rec);
        q.Status = QuotationStatus.Accepted;

        await CompleteTasksAsync(db, p, actor, "Client confirmed / won", null, TaskType.FollowUpClient, TaskType.SendQuotationToClient);
        await CancelOpenTasksAsync(db, p, actor, "Client confirmed — superseded", TaskType.ReviseQuotation, TaskType.CustomerTechnicalApproval);
        foreach (var a in await db.Approvals.Where(a => a.ProjectId == p.Id && a.Status == ApprovalStatus.Pending && a.Type == ApprovalType.Counteroffer).ToListAsync())
        {
            a.Status = ApprovalStatus.Cancelled;
            a.DecisionComment = "Client confirmed the quotation";
        }
        SetStatus(db, p, ProjectStatus.CommercialWon, actor, $"COMMERCIAL WON — {Labels.Money(rec.FinalAgreedValue)} on {q.Number}");
        p.HyundaiPoValue = q.Lines.Sum(l => l.Price.HyundaiPrice);

        // Locked commercial terms v1 + Legal package (Phase 5).
        var contract = new Contract
        {
            ProjectId = p.Id, VatRatePct = settings.DefaultVatRatePct, Warranty = q.Warranty,
            TermsVersions =
            [
                new CommercialTermsVersion
                {
                    Version = 1, ContractValue = rec.FinalAgreedValue, PaymentTerms = rec.PaymentTerms, DeliveryDeadline = rec.ExpectedDelivery,
                    InstallationDeadline = p.ExpectedInstallationDate, Source = $"Client confirmation recorded by {actor.Name}",
                    ApprovedById = actor.Id, CreatedAt = Now
                }
            ]
        };
        db.Contracts.Add(contract);
        SetContract(db, p, ContractStatus.Drafting, actor, "Contract requested");
        var approvals = await db.Approvals.Where(a => a.ProjectId == p.Id && (a.Status == ApprovalStatus.Approved || a.Status == ApprovalStatus.Modified)).CountAsync();
        await OpenTaskAsync(db, p, TaskType.PrepareContractDraft, Role.LegalSpecialist, WorkingDays.Add(Today, settings.ContractDraftWorkingDays),
            "Prepare / Review Contract (5.1 — contract draft)",
            $"Attached in the system: client information, project information, final quotation {q.Number}, final technical specification, " +
            $"drawings, negotiated commercial conditions ({rec.PaymentTerms}), {approvals} CEO / commercial approval(s), client confirmation." +
            (string.IsNullOrWhiteSpace(rec.SpecialConditions) ? "" : $"\nSpecial conditions: {rec.SpecialConditions}"));

        // Phase 4 — technical verification starts in parallel.
        SetTechnical(db, p, TechnicalStatus.VerificationPending, actor, "Customer confirmed — final technical verification required");
        await OpenTaskAsync(db, p, TaskType.FinalTechnicalVerification, Role.TechnicalManager, WorkingDays.Add(Today, settings.TechnicalVerificationWorkingDays),
            "Final Technical Verification",
            $"Review the accepted quotation {q.Number}, the approved specifications, the latest drawings and any site survey, then choose: " +
            "Technically confirmed, Site survey required or Technical revision required. A site visit is needed only if the information is insufficient.");
        await db.SaveChangesAsync();
    }
}
