using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>
/// Phase 5 — Legal / contract management. VALUE + PAYMENT TERMS + DEADLINES are LOCKED COMMERCIAL TERMS:
/// there is deliberately no method that lets Legal edit them; a change goes through the CEO and creates a new version.
/// </summary>
public partial class WorkflowService
{
    private static async Task<Contract> ContractAsync(AppDbContext db, int projectId) =>
        await db.Contracts.Include(c => c.TermsVersions).Include(c => c.Versions).Include(c => c.Comments).FirstOrDefaultAsync(c => c.ProjectId == projectId)
        ?? throw new WorkflowException("No contract has been requested for this project.");

    public async Task UploadContractDraftAsync(int actorId, int projectId, FileUpload file, string? notes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.LegalSpecialist);
        var p = await ProjectAsync(db, projectId);
        Require(p.ContractStatus is ContractStatus.Drafting or ContractStatus.SentToClient or ContractStatus.ClientComments,
            "Drafts can be uploaded while the contract is being drafted or negotiated.");
        var c = await ContractAsync(db, p.Id);
        var no = c.Versions.Count == 0 ? 1 : c.Versions.Max(v => v.VersionNo) + 1;
        var doc = await AddDocumentAsync(db, p, actor, DocumentCategory.ContractDraft, file, $"Contract Draft V{no:00}");
        c.Versions.Add(new ContractVersion { VersionNo = no, Document = doc, Notes = notes, CreatedById = actor.Id, CreatedAt = Now });
        Log(db, p, actor, $"Contract Draft V{no:00} prepared", notes);
        await db.SaveChangesAsync();
    }

    /// <summary>DRAFT READY → SEND TO CLIENT, then TASK 5.3 — follow up the contract review.</summary>
    public async Task SendContractVersionAsync(int actorId, int versionId, string recipient, string message)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.LegalSpecialist);
        var v = await db.ContractVersions.Include(x => x.Document).FirstOrDefaultAsync(x => x.Id == versionId) ?? throw new WorkflowException("Version not found.");
        var c = await db.Contracts.FindAsync(v.ContractId);
        var p = await ProjectAsync(db, c!.ProjectId);
        Require(!v.IsFinal && v.SentAt is null, "This version has already been sent.");
        Require(p.ContractStatus is ContractStatus.Drafting or ContractStatus.SentToClient or ContractStatus.ClientComments, "The contract is not in negotiation.");
        Require(!string.IsNullOrWhiteSpace(recipient) && recipient.Contains('@'), "Enter the client's email address.");
        Require(!await db.ContractComments.AnyAsync(x => x.ContractId == c.Id && x.Status == ContractCommentStatus.PendingCeo),
            "A client request is waiting for the CEO's decision.");

        v.SentAt = Now;
        db.Messages.Add(new OutboundMessage
        {
            ProjectId = p.Id, To = recipient.Trim(), Subject = $"{v.Label} — {p.Name}", Body = message,
            Attachments = v.Document!.FileName, SentById = actor.Id, SentAt = Now
        });
        await CompleteTasksAsync(db, p, actor, $"{v.Label} sent to client", null,
            TaskType.PrepareContractDraft, TaskType.ContinueContractNegotiation, TaskType.FollowUpContractReview);
        SetContract(db, p, ContractStatus.SentToClient, actor, $"{v.Label} sent to {recipient}");
        await OpenTaskAsync(db, p, TaskType.FollowUpContractReview, Role.LegalSpecialist, WorkingDays.Add(Today, settings.ContractReviewFollowUpWorkingDays),
            "Await / Follow-up Contract Review (5.3)", $"{v.Label} is with the client. Follow up — it must not stay with the customer without action.", v.Id);
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Spec v2 ch 5.6 — client contract comments: A standard legal change (Legal accepts or rejects) / B material change (the CEO decides).
    /// Changes to the value, payment terms or deadlines go through the commercial terms change, which versions the locked terms.
    /// </summary>
    public async Task RecordContractCommentAsync(int actorId, int projectId, ContractCommentInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.LegalSpecialist);
        var p = await ProjectAsync(db, projectId);
        Require(p.ContractStatus is ContractStatus.SentToClient or ContractStatus.ClientComments, "Client comments are recorded after a draft was sent.");
        var c = await ContractAsync(db, p.Id);

        var errors = new List<string>();
        if (input.Category is null) errors.Add("Category (A standard / B material)");
        if (string.IsNullOrWhiteSpace(input.Clause)) errors.Add("Clause");
        if (string.IsNullOrWhiteSpace(input.ClientRequest)) errors.Add("Client request");
        if (input.Category == ContractCommentCategory.Standard)
        {
            if (input.Accept is null) errors.Add("Legal decision (accept / reject)");
            if (input.Accept == false && string.IsNullOrWhiteSpace(input.LegalResponse)) errors.Add("Reason for rejecting the request");
        }
        if (input.Category == ContractCommentCategory.Material)
        {
            if (input.Area is null) errors.Add("What the change affects");
            else if (input.Area is ContractChangeArea.ContractValue or ContractChangeArea.PaymentTerms or ContractChangeArea.DeliveryDeadlines)
                errors.Add("Value, payment terms and deadlines are approved commercial terms: use “Request commercial terms change” instead");
            if (string.IsNullOrWhiteSpace(input.StandardPosition)) errors.Add("Standard Safety position");
            if (string.IsNullOrWhiteSpace(input.LegalRecommendation)) errors.Add("Legal recommendation");
            if (string.IsNullOrWhiteSpace(input.Risk)) errors.Add("Risk / comment");
        }
        ThrowIfAny(errors, "The client comment is incomplete.");

        var comment = new ContractComment
        {
            ContractId = c.Id, Category = input.Category!.Value, Area = input.Category == ContractCommentCategory.Material ? input.Area : null,
            Clause = input.Clause.Trim(), ClientRequest = input.ClientRequest.Trim(),
            StandardPosition = input.StandardPosition, LegalRecommendation = input.LegalRecommendation, Risk = input.Risk,
            LegalResponse = input.LegalResponse, RecordedById = actor.Id, RecordedAt = Now,
            Status = input.Category == ContractCommentCategory.Material ? ContractCommentStatus.PendingCeo
                : input.Accept == true ? ContractCommentStatus.Accepted : ContractCommentStatus.Rejected
        };
        c.Comments.Add(comment);
        await CompleteTasksAsync(db, p, actor, "Client returned comments", null, TaskType.FollowUpContractReview);
        SetContract(db, p, ContractStatus.ClientComments, actor);
        await db.SaveChangesAsync();

        switch (comment.Status)
        {
            case ContractCommentStatus.Accepted:
                Log(db, p, actor, "Standard change accepted by Legal (A)", $"{comment.Clause}: {comment.ClientRequest}");
                break;
            case ContractCommentStatus.Rejected:
                Log(db, p, actor, "Standard change rejected by Legal (A)", $"{comment.Clause}: {comment.ClientRequest}. Reason: {comment.LegalResponse}");
                db.Messages.Add(new OutboundMessage
                {
                    ProjectId = p.Id, To = p.Customer!.Email, Subject = $"Contract — response on {comment.Clause}", Body = comment.LegalResponse!,
                    SentById = actor.Id, SentAt = Now
                });
                break;
            case ContractCommentStatus.PendingCeo:
                var value = c.CurrentTerms!.ContractValue;
                await CreateApprovalAsync(db, p, actor, ApprovalType.ContractClause, Role.Ceo, $"Material contract change — {comment.Clause}",
                    $"Project: {p.Name}\nContract: {Labels.Money(value)}\nAffects: {comment.Area!.Value.Humanize()}\nClient Request: {comment.ClientRequest}\nStandard Safety Position: {comment.StandardPosition}\n" +
                    $"Legal Recommendation: {comment.LegalRecommendation}\nRisk/Comment: {comment.Risk}",
                    comment.Id, requestedValue: value, standardPosition: comment.StandardPosition, recommendation: comment.LegalRecommendation, risk: comment.Risk);
                break;
        }
        if (comment.Category != ContractCommentCategory.Material &&
            !await db.Tasks.AnyAsync(t => t.ProjectId == p.Id && t.Status == WorkTaskStatus.Open && t.Type == TaskType.ContinueContractNegotiation))
            await OpenTaskAsync(db, p, TaskType.ContinueContractNegotiation, Role.LegalSpecialist, WorkingDays.Add(Today, 2),
                "Prepare next contract version and send to client", $"Client comments recorded on {comment.Clause}.");
        await db.SaveChangesAsync();
    }

    /// <summary>COMMERCIAL TERMS CHANGE REQUESTED → CEO / commercial approval. Legal never edits the terms itself.</summary>
    public async Task RequestCommercialTermsChangeAsync(int actorId, int projectId, TermsChangeInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.LegalSpecialist, Role.SalesAgent, Role.SalesManager);
        var p = await ProjectAsync(db, projectId);
        Require(p.ContractStatus is not (ContractStatus.NotStarted or ContractStatus.Signed), "Commercial terms can only be changed before signature.");
        var c = await ContractAsync(db, p.Id);
        Require(!await db.Approvals.AnyAsync(a => a.ProjectId == p.Id && a.Type == ApprovalType.CommercialTermsChange && a.Status == ApprovalStatus.Pending),
            "A commercial terms change is already waiting for approval.");
        var cur = c.CurrentTerms!;
        Require(!string.IsNullOrWhiteSpace(input.Reason), "Describe what the customer requested and why.");
        Require(input.NewContractValue is not null || !string.IsNullOrWhiteSpace(input.NewPaymentTerms) || input.NewDeliveryDeadline is not null || input.NewInstallationDeadline is not null,
            "Specify at least one change (value, payment terms or deadlines).");
        Require(input.NewContractValue is null or > 0, "The value must be positive.");

        var payload = new CommercialTermsPayload(
            input.NewContractValue ?? cur.ContractValue,
            string.IsNullOrWhiteSpace(input.NewPaymentTerms) ? cur.PaymentTerms : input.NewPaymentTerms.Trim(),
            input.NewDeliveryDeadline ?? cur.DeliveryDeadline,
            input.NewInstallationDeadline ?? cur.InstallationDeadline,
            input.Reason.Trim());
        var changes = new List<string>();
        if (payload.ContractValue != cur.ContractValue) changes.Add($"Value {Labels.Money(cur.ContractValue)} → {Labels.Money(payload.ContractValue)}");
        if (payload.PaymentTerms != cur.PaymentTerms) changes.Add($"Payment terms “{cur.PaymentTerms}” → “{payload.PaymentTerms}”");
        if (payload.DeliveryDeadline != cur.DeliveryDeadline) changes.Add($"Delivery {cur.DeliveryDeadline:dd MMM yyyy} → {payload.DeliveryDeadline:dd MMM yyyy}");
        if (payload.InstallationDeadline != cur.InstallationDeadline) changes.Add($"Installation {cur.InstallationDeadline:dd MMM yyyy} → {payload.InstallationDeadline:dd MMM yyyy}");
        Require(changes.Count > 0, "The requested terms are the same as the current ones.");

        Log(db, p, actor, "COMMERCIAL TERMS CHANGE REQUESTED", string.Join("; ", changes));
        await CreateApprovalAsync(db, p, actor, ApprovalType.CommercialTermsChange, Role.Ceo, $"Commercial terms change — {p.Name}",
            $"Current terms: version {cur.Version}\n{string.Join("\n", changes)}\nReason: {payload.Reason}",
            c.Id, requestedValue: payload.ContractValue, payload: JsonSerializer.Serialize(payload));
        await db.SaveChangesAsync();
    }

    /// <summary>5.4 — CONTRACT AGREED: Legal uploads the final contract and starts the signature process (AWAITING SIGNATURE).</summary>
    public async Task MarkContractAgreedAsync(int actorId, int projectId, FileUpload finalContract, string? notes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.LegalSpecialist);
        var p = await ProjectAsync(db, projectId);
        Require(p.ContractStatus is ContractStatus.SentToClient or ContractStatus.ClientComments, "A draft must have been sent to and agreed by the client.");
        Require(p.TechnicalStatus == TechnicalStatus.TechnicallyVerified,
            "The contract can only be finalized on the verified technical configuration — waiting for the Technical Manager's final technical verification.");
        var c = await ContractAsync(db, p.Id);
        Require(c.Comments.All(x => x.Status != ContractCommentStatus.PendingCeo), "A client request is still waiting for the CEO's decision.");
        Require(!await db.Approvals.AnyAsync(a => a.ProjectId == p.Id && a.Type == ApprovalType.CommercialTermsChange && a.Status == ApprovalStatus.Pending),
            "A commercial terms change is still waiting for approval.");

        var no = c.Versions.Count == 0 ? 1 : c.Versions.Max(v => v.VersionNo) + 1;
        var doc = await AddDocumentAsync(db, p, actor, DocumentCategory.ContractDraft, finalContract, $"Final Contract V{no:00}");
        c.Versions.Add(new ContractVersion { VersionNo = no, IsFinal = true, Document = doc, Notes = notes, CreatedById = actor.Id, CreatedAt = Now });
        SetContract(db, p, ContractStatus.ContractAgreed, actor, $"Final Contract V{no:00} (terms version {c.CurrentTerms!.Version})");
        SetContract(db, p, ContractStatus.AwaitingSignature, actor, "Signature process started");
        await CompleteTasksAsync(db, p, actor, "Contract agreed", null,
            TaskType.PrepareContractDraft, TaskType.ContinueContractNegotiation, TaskType.FollowUpContractReview);
        await OpenTaskAsync(db, p, TaskType.ObtainContractSignatures, Role.LegalSpecialist, WorkingDays.Add(Today, 5),
            "Obtain signatures and register signed contract", $"Final Contract V{no:00}");
        await db.SaveChangesAsync();
    }

    public static List<string> ValidateSignature(SignContractInput i)
    {
        var e = new List<string>();
        if (i.SignedContract is null) e.Add("Signed contract (upload)");
        if (string.IsNullOrWhiteSpace(i.ContractNumber)) e.Add("Contract number");
        if (i.ContractDate is null) e.Add("Contract date");
        if (i.EffectiveDate is null) e.Add("Effective date");
        if (i.VatRatePct is < 0 or > 100) e.Add("VAT rate");
        if (i.Schedule.Count == 0) e.Add("Payment schedule");
        else
        {
            if (Math.Abs(i.Schedule.Sum(s => s.Percent) - 100m) > 0.001m) e.Add($"Payment schedule must total 100% (now {i.Schedule.Sum(s => s.Percent):0.##}%)");
            if (i.Schedule.Any(s => s.Percent <= 0)) e.Add("Every instalment needs a percentage above 0");
            if (i.Schedule.Any(s => string.IsNullOrWhiteSpace(s.Name))) e.Add("Every instalment needs a name");
            if (i.Schedule.Any(s => s.PaymentTermDays < 0)) e.Add("Payment term days cannot be negative");
            if (!i.Schedule.Any(s => s.Trigger == InstalmentTrigger.ContractSigning)) e.Add("At least one advance instalment triggered at contract signing");
        }
        return e;
    }

    /// <summary>CONTRACT SIGNED: mandatory data, Phase 5 closes, Finance (Phase 6) starts with the client payment schedule.</summary>
    public async Task MarkContractSignedAsync(int actorId, int projectId, SignContractInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.LegalSpecialist);
        var p = await ProjectAsync(db, projectId);
        Require(p.ContractStatus == ContractStatus.AwaitingSignature, "The contract is not awaiting signature.");
        Require(p.TechnicalStatus == TechnicalStatus.TechnicallyVerified,
            "The contract can only be finalized on the verified technical configuration — waiting for the Technical Manager's final technical verification.");
        ThrowIfAny(ValidateSignature(input), "The signed contract cannot be registered yet.");
        var c = await ContractAsync(db, p.Id);
        var terms = c.CurrentTerms!;

        var doc = await AddDocumentAsync(db, p, actor, DocumentCategory.SignedContract, input.SignedContract!, $"Signed contract {input.ContractNumber}");
        await db.SaveChangesAsync();
        c.ContractNumber = input.ContractNumber.Trim();
        c.ContractDate = input.ContractDate;
        c.EffectiveDate = input.EffectiveDate;
        c.VatRatePct = input.VatRatePct;
        c.VatTreatment = input.VatTreatment;
        c.FinalValue = terms.ContractValue;           // locked: always the approved commercial terms
        c.VatAmount = Math.Round(terms.ContractValue * input.VatRatePct / 100m, 2);
        c.SignedDocumentId = doc.Id;
        c.SignedAt = Now;

        SetContract(db, p, ContractStatus.Signed, actor,
            $"CONTRACT SIGNED — {c.ContractNumber}, {Labels.Money(c.FinalValue)} + VAT {Labels.Money(c.VatAmount)}, delivery {terms.DeliveryDeadline:dd MMM yyyy}. Phase 5 closed.");
        await CompleteTasksAsync(db, p, actor, "Contract signed", null,
            TaskType.ObtainContractSignatures, TaskType.ContinueContractNegotiation, TaskType.FollowUpContractReview, TaskType.PrepareContractDraft);

        // Client Payment Schedule — each instalment becomes due (with a collection task) when its trigger occurs.
        var seq = 1;
        // The last instalment absorbs rounding so net, VAT and gross add up exactly to the contract.
        decimal allocatedNet = 0, allocatedVat = 0;
        var instalments = new List<ClientInstalment>();
        foreach (var s in input.Schedule)
        {
            var last = seq == input.Schedule.Count;
            var net = last ? terms.ContractValue - allocatedNet : Math.Round(terms.ContractValue * s.Percent / 100m, 2);
            var vat = last ? c.VatAmount.Value - allocatedVat : Math.Round(net * input.VatRatePct / 100m, 2);
            allocatedNet += net;
            allocatedVat += vat;
            instalments.Add(new ClientInstalment
            {
                ProjectId = p.Id, Sequence = seq++, Name = s.Name.Trim(), Percent = s.Percent, Trigger = s.Trigger, PaymentTermDays = s.PaymentTermDays,
                NetAmount = net, VatAmount = vat, State = InstalmentState.Pending
            });
        }
        db.Instalments.AddRange(instalments);
        SetFinance(db, p, FinanceStatus.AwaitingClientAdvance, actor, "Contract signed — client payment schedule created");
        await TriggerInstalmentsAsync(db, p, actor, instalments, InstalmentTrigger.ContractSigning);
        await TryOpenHyundaiAdvanceAsync(db, p, actor);
        await db.SaveChangesAsync();
    }
}
