using SafetyElevators.Core.Data;
using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>Section 2 — Quotation Specialist.</summary>
public partial class WorkflowService
{
    private static readonly ProjectStatus[] PricingStatuses =
        [ProjectStatus.SubmittedToHyundai, ProjectStatus.TechnicalRevisionRequired, ProjectStatus.CommercialNegotiation];

    // ---- 1. Request review -------------------------------------------------------------------

    public async Task RequestAdditionalInfoAsync(int actorId, int projectId, string whatIsMissing)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.QuotationSpecialist);
        var p = await ProjectAsync(db, projectId);
        RequireStatus(p, ProjectStatus.QuotationRequested, ProjectStatus.SubmittedToHyundai);
        Require(!string.IsNullOrWhiteSpace(whatIsMissing), "Specify what is missing.");

        var req = new InfoRequest
        {
            ProjectId = p.Id, RequestText = whatIsMissing.Trim(), RequestedById = actor.Id, RequestedAt = Now, ReturnToStatus = p.Status
        };
        db.InfoRequests.Add(req);
        await CompleteTasksAsync(db, p, actor, "Returned to Sales — additional information requested", null, TaskType.PrepareQuotation);
        SetStatus(db, p, ProjectStatus.AdditionalInfoRequested, actor, whatIsMissing);
        await db.SaveChangesAsync();

        await OpenTaskAsync(db, p, TaskType.ProvideAdditionalInformation, Role.SalesAgent, WorkingDays.Add(Today, 2),
            "Provide additional information to Quotation", $"Requested by {actor.Name}: {req.RequestText}", req.Id);
        await db.SaveChangesAsync();
    }

    public async Task ProvideAdditionalInfoAsync(int actorId, int infoRequestId, string response)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var req = await db.InfoRequests.FindAsync(infoRequestId) ?? throw new WorkflowException("Request not found.");
        var p = await ProjectAsync(db, req.ProjectId);
        RequireSalesOwner(p, actor);
        RequireStatus(p, ProjectStatus.AdditionalInfoRequested);
        Require(req.RespondedAt is null, "This request has already been answered.");
        Require(!string.IsNullOrWhiteSpace(response), "Describe what was provided.");

        req.ResponseText = response.Trim();
        req.RespondedById = actor.Id;
        req.RespondedAt = Now;
        await CompleteTasksAsync(db, p, actor, "Information provided", req.Id, TaskType.ProvideAdditionalInformation);
        SetStatus(db, p, req.ReturnToStatus, actor, "Additional information provided — back to Quotation");

        var due = p.RequestedQuotationDeadline is { } d && d > WorkingDays.Add(Today, 2) ? d : WorkingDays.Add(Today, 2);
        await OpenTaskAsync(db, p, TaskType.PrepareQuotation, Role.QuotationSpecialist, due,
            "Prepare Technical & Commercial Quotation", $"Sales provided the missing information: {req.ResponseText}");
        await db.SaveChangesAsync();
    }

    // ---- 2. Registration with Hyundai ---------------------------------------------------------

    public async Task RegisterWithHyundaiAsync(int actorId, int projectId, HyundaiRegistrationInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.QuotationSpecialist);
        var p = await ProjectAsync(db, projectId);
        RequireStatus(p, ProjectStatus.QuotationRequested);
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(input.Reference)) errors.Add("Hyundai Project / Quotation ID");
        if (input.SubmissionDate is null) errors.Add("Submission date");
        if (input.ExpectedResponseDate is null) errors.Add("Expected response date");
        else if (input.SubmissionDate is { } s && input.ExpectedResponseDate < s) errors.Add("Expected response date must be after submission");
        ThrowIfAny(errors, "Hyundai registration is incomplete.");

        p.HyundaiReference = input.Reference.Trim();
        p.HyundaiSubmissionDate = input.SubmissionDate;
        p.HyundaiExpectedResponseDate = input.ExpectedResponseDate;
        p.HyundaiRegisteredById = actor.Id;
        SetStatus(db, p, ProjectStatus.SubmittedToHyundai, actor, $"Safety Project ID: {p.Code} ↔ Hyundai Reference: {p.HyundaiReference}");
        await db.SaveChangesAsync();
    }

    // ---- 3. Technical clarification / deviations (also used in Phase 4) ------------------------

    public async Task<Deviation> AddDeviationAsync(int actorId, int projectId, DeviationInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, [Role.QuotationSpecialist, .. TechnicalRoles]);
        var p = await ProjectAsync(db, projectId);
        var technical = p.IsWon;
        if (technical)
            Require(p.TechnicalStatus is TechnicalStatus.VerificationPending or TechnicalStatus.TechnicalDeviation,
                "Technical verification is already closed.");
        else
        {
            Require(actor.HasRole(Role.QuotationSpecialist), "During quotation, deviations are recorded by the Quotation Specialist.");
            RequireStatus(p, ProjectStatus.QuotationRequested, ProjectStatus.SubmittedToHyundai, ProjectStatus.TechnicalRevisionRequired,
                ProjectStatus.CommercialNegotiation);
        }

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(input.Subject)) errors.Add("Subject");
        if (string.IsNullOrWhiteSpace(input.CustomerRequirement)) errors.Add("Customer requirement");
        if (!technical && string.IsNullOrWhiteSpace(input.HyundaiProposedSolution)) errors.Add("Hyundai proposed solution");
        if (string.IsNullOrWhiteSpace(input.Difference)) errors.Add("Deviation (the difference)");
        ThrowIfAny(errors, "The deviation is incomplete.");
        if (input.ElevatorId is { } eid) Require(await db.Elevators.AnyAsync(e => e.Id == eid && e.ProjectId == p.Id), "Unknown elevator.");

        var dev = new Deviation
        {
            ProjectId = p.Id, ElevatorId = input.ElevatorId, Stage = technical ? DeviationStage.TechnicalVerification : DeviationStage.Quotation,
            Subject = input.Subject.Trim(), CustomerRequirement = input.CustomerRequirement.Trim(),
            HyundaiProposedSolution = input.HyundaiProposedSolution.Trim(), Difference = input.Difference.Trim(),
            Status = DeviationStatus.Open, RequiresCustomerApproval = input.RequiresCustomerApproval,
            CustomerDecision = input.RequiresCustomerApproval ? CustomerDecision.Pending : CustomerDecision.NotRequired,
            ImpactsPrice = technical && input.ImpactsPrice, ImpactsDeadline = technical && input.ImpactsDeadline,
            ImpactsConfiguration = technical && input.ImpactsConfiguration,
            NeedsQuotationSpecialist = technical && input.NeedsQuotationSpecialist,
            CreatedById = actor.Id, CreatedAt = Now
        };
        dev.ImpactApproval = dev.HasCommercialImpact ? ApprovalStatus.Pending : ApprovalStatus.NotRequired;
        db.Deviations.Add(dev);
        await db.SaveChangesAsync();

        var elevatorLabel = input.ElevatorId is null ? "" : $" ({(await db.Elevators.FindAsync(input.ElevatorId))!.Number})";
        Log(db, p, actor, technical ? "TECHNICAL DEVIATION raised" : "Deviation recorded",
            $"{dev.Subject}{elevatorLabel}: customer requirement “{dev.CustomerRequirement}” → Hyundai “{dev.HyundaiProposedSolution}”");

        if (technical) SetTechnical(db, p, TechnicalStatus.TechnicalDeviation, actor, dev.Subject);

        if (dev.RequiresCustomerApproval)
            await OpenTaskAsync(db, p, TaskType.CustomerTechnicalApproval, Role.SalesAgent, WorkingDays.Add(Today, 3),
                "Customer Technical Approval Required",
                $"{dev.Subject}{elevatorLabel}\nCustomer requirement: {dev.CustomerRequirement}\nHyundai proposed: {dev.HyundaiProposedSolution}\nDeviation: {dev.Difference}",
                dev.Id);

        if (dev.NeedsQuotationSpecialist)
            await OpenTaskAsync(db, p, TaskType.ResolveTechnicalDeviation, Role.QuotationSpecialist, WorkingDays.Add(Today, 3),
                "Resolve technical deviation with Hyundai", $"{dev.Subject}{elevatorLabel}: {dev.Difference}", dev.Id);

        if (dev.HasCommercialImpact)
        {
            var impacts = string.Join(", ", new[] { dev.ImpactsPrice ? "price" : null, dev.ImpactsDeadline ? "deadline" : null, dev.ImpactsConfiguration ? "configuration sold" : null }.OfType<string>());
            await CreateApprovalAsync(db, p, actor, ApprovalType.DeviationImpact, Role.Ceo,
                $"Deviation impact — {dev.Subject}",
                $"Technical deviation affects the {impacts}.\nCustomer requirement: {dev.CustomerRequirement}\nDeviation: {dev.Difference}",
                dev.Id);
        }
        await db.SaveChangesAsync();
        return dev;
    }

    public async Task RecordCustomerDecisionAsync(int actorId, int deviationId, CustomerDecision decision, string notes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var dev = await db.Deviations.FindAsync(deviationId) ?? throw new WorkflowException("Deviation not found.");
        var p = await ProjectAsync(db, dev.ProjectId);
        RequireSalesOwner(p, actor);
        Require(dev.CustomerDecision == CustomerDecision.Pending, "No customer decision is pending on this deviation.");
        Require(decision is CustomerDecision.Approved or CustomerDecision.Rejected or CustomerDecision.AlternativeRequested, "Choose Approved, Rejected or Alternative Requested.");
        Require(decision == CustomerDecision.Approved || !string.IsNullOrWhiteSpace(notes), "Explain what the customer said.");

        dev.CustomerDecision = decision;
        dev.CustomerDecisionNotes = notes;
        if (decision == CustomerDecision.Approved && dev.Stage == DeviationStage.Quotation)
        {
            dev.Status = DeviationStatus.Resolved;
            dev.Resolution = "Customer approved the Hyundai proposed solution";
            dev.ResolvedAt = Now;
        }
        await CompleteTasksAsync(db, p, actor, $"Customer: {decision.Humanize()}", dev.Id, TaskType.CustomerTechnicalApproval);
        Log(db, p, actor, $"Customer technical decision: {decision.Humanize()}", $"{dev.Subject}. {notes}");
        var owner = dev.Stage == DeviationStage.Quotation ? Role.QuotationSpecialist : Role.TechnicalManager;
        Notify(db, p, null, owner, $"Customer decision: {decision.Humanize()}", $"{p.Code} · {dev.Subject}. {notes}");
        await db.SaveChangesAsync();
    }

    /// <summary>Quotation Specialist records Hyundai's answer for a Phase-4 deviation and returns it to the Engineer.</summary>
    public async Task ProposeDeviationSolutionAsync(int actorId, int deviationId, string hyundaiSolution)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.QuotationSpecialist);
        var dev = await db.Deviations.FindAsync(deviationId) ?? throw new WorkflowException("Deviation not found.");
        var p = await ProjectAsync(db, dev.ProjectId);
        Require(dev.Status == DeviationStatus.Open, "The deviation is not open.");
        Require(!string.IsNullOrWhiteSpace(hyundaiSolution), "Describe the Hyundai solution.");
        dev.HyundaiProposedSolution = hyundaiSolution.Trim();
        dev.Status = DeviationStatus.SolutionProposed;
        await CompleteTasksAsync(db, p, actor, "Hyundai solution recorded — returned to the Technical Manager", dev.Id, TaskType.ResolveTechnicalDeviation);
        Log(db, p, actor, "Deviation solution proposed", $"{dev.Subject}: {dev.HyundaiProposedSolution}");
        Notify(db, p, null, Role.TechnicalManager, "Deviation returned for re-verification", $"{p.Code} · {dev.Subject}: {dev.HyundaiProposedSolution}");
        await db.SaveChangesAsync();
    }

    public async Task ResolveDeviationAsync(int actorId, int deviationId, string resolution)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, [Role.QuotationSpecialist, .. TechnicalRoles]);
        var dev = await db.Deviations.FindAsync(deviationId) ?? throw new WorkflowException("Deviation not found.");
        var p = await ProjectAsync(db, dev.ProjectId);
        Require(dev.Status != DeviationStatus.Resolved, "Already resolved.");
        Require(dev.Stage == DeviationStage.Quotation ? actor.HasRole(Role.QuotationSpecialist) : actor.HasAnyRole(TechnicalRoles),
            dev.Stage == DeviationStage.Quotation ? "Quotation deviations are resolved by the Quotation Specialist." : "Technical deviations are closed by the technical team (Technical Manager / Site Engineer) after re-verification.");
        Require(dev.CustomerDecision != CustomerDecision.Pending, "The customer's decision is still pending.");
        Require(!dev.HasCommercialImpact || dev.ImpactApproval is ApprovalStatus.Approved or ApprovalStatus.Modified,
            "This deviation affects price, deadline or configuration: it cannot be closed until the impact has been approved.");
        Require(!string.IsNullOrWhiteSpace(resolution), "Describe the resolution.");

        dev.Status = DeviationStatus.Resolved;
        dev.Resolution = resolution.Trim();
        dev.ResolvedAt = Now;
        await CompleteTasksAsync(db, p, actor, "Deviation resolved", dev.Id, TaskType.ResolveTechnicalDeviation);
        Log(db, p, actor, "Deviation resolved", $"{dev.Subject}: {dev.Resolution}");

        if (dev.Stage == DeviationStage.TechnicalVerification &&
            !await db.Deviations.AnyAsync(d => d.ProjectId == p.Id && d.Id != dev.Id && d.Stage == DeviationStage.TechnicalVerification && d.Status != DeviationStatus.Resolved))
            SetTechnical(db, p, TechnicalStatus.VerificationPending, actor, "All technical deviations resolved — verification repeated");
        await db.SaveChangesAsync();
    }

    // ---- 4. Drawings ------------------------------------------------------------------------------

    public async Task RequestDrawingAsync(int actorId, int projectId, int elevatorId, string? notes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.QuotationSpecialist);
        var p = await ProjectAsync(db, projectId);
        Require(p.Status is not (ProjectStatus.Draft or ProjectStatus.ReadyForQuotation or ProjectStatus.ClosedLost), "Drawings are requested once the project is with Quotation.");
        Require(p.TechnicalStatus != TechnicalStatus.TechnicallyVerified, "Technical verification is closed.");
        var el = await db.Elevators.FirstOrDefaultAsync(e => e.Id == elevatorId && e.ProjectId == p.Id) ?? throw new WorkflowException("Unknown elevator.");
        var rev = await db.Drawings.Where(d => d.ElevatorId == el.Id).Select(d => (int?)d.Revision).MaxAsync() is { } max ? max + 1 : 0;
        db.Drawings.Add(new Drawing
        {
            ProjectId = p.Id, ElevatorId = el.Id, Revision = rev, Status = DrawingStatus.Requested, Notes = notes,
            RequestedAt = Now, UpdatedAt = Now
        });
        Log(db, p, actor, "Drawing requested from Hyundai", $"{el.Number} / Drawing Rev.{rev:00}{(string.IsNullOrWhiteSpace(notes) ? "" : $" — {notes}")}");
        await db.SaveChangesAsync();
    }

    /// <summary>Drawing Requested → Received → Internal Review → Ready for Customer (→ Final Approved by the Engineer).</summary>
    public async Task AdvanceDrawingAsync(int actorId, int drawingId, FileUpload? file = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var drawing = await db.Drawings.Include(d => d.Elevator).FirstOrDefaultAsync(d => d.Id == drawingId) ?? throw new WorkflowException("Drawing not found.");
        var p = await ProjectAsync(db, drawing.ProjectId);
        var next = drawing.Status switch
        {
            DrawingStatus.Requested => DrawingStatus.Received,
            DrawingStatus.Received => DrawingStatus.InternalReview,
            DrawingStatus.InternalReview => DrawingStatus.ReadyForCustomer,
            _ => throw new WorkflowException("Use Final Approval (Engineer) for drawings that are ready for the customer.")
        };
        var actor = await ActorAsync(db, actorId, Role.QuotationSpecialist);

        if (next == DrawingStatus.Received)
        {
            Require(file is not null, "Upload the drawing received from Hyundai.");
            var doc = await AddDocumentAsync(db, p, actor, DocumentCategory.Drawing, file!, $"{drawing.Elevator!.Number} / Drawing Rev.{drawing.Revision:00}", drawing.ElevatorId);
            drawing.Document = doc;
            drawing.ReceivedAt = Now;
            // Older revisions for the same elevator are superseded, so nobody works from an old drawing.
            foreach (var old in await db.Drawings.Where(d => d.ElevatorId == drawing.ElevatorId && d.Revision < drawing.Revision && d.Status != DrawingStatus.Superseded).ToListAsync())
                old.Status = DrawingStatus.Superseded;
        }
        drawing.Status = next;
        drawing.UpdatedAt = Now;
        Log(db, p, actor, $"Drawing {next.Humanize()}", $"{drawing.Elevator!.Number} / Drawing Rev.{drawing.Revision:00}");
        await db.SaveChangesAsync();
    }

    // ---- 5. Price builder -----------------------------------------------------------------------

    public async Task SavePricingAsync(int actorId, int projectId, IReadOnlyDictionary<int, PriceSheet> sheets)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.QuotationSpecialist);
        Require(Access.Can(actor, Permission.EditPricing), "You are not authorized to edit the Price Builder.");
        var p = await db.Projects.Include(x => x.Elevators).FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        RequireStatus(p, PricingStatuses);
        foreach (var (elevatorId, sheet) in sheets)
        {
            var el = p.Elevators.FirstOrDefault(e => e.Id == elevatorId) ?? throw new WorkflowException("Unknown elevator.");
            Require(new[] { sheet.HyundaiPrice, sheet.Freight, sheet.Customs, sheet.LocalTransport, sheet.Installation, sheet.TestingCertification,
                sheet.OtherDirectCosts, sheet.AllocatedOperatingCost, sheet.Contingency }.All(v => v >= 0), $"{el.Number}: costs cannot be negative.");
            var next = sheet.Clone();
            // Spec v2 ch 2: the Quotation Specialist registers costs; the margin and the price are the CEO's decision.
            next.MarginPct = el.Pricing.MarginPct;
            el.Pricing = next;
        }
        Log(db, p, actor, "Costs updated in the Price Builder", $"Total cost {Labels.Money(p.Elevators.Sum(e => PriceCalculator.TotalCost(e.Pricing)))}, " +
                                                    $"selling {Labels.Money(p.Elevators.Sum(e => PriceCalculator.SellingPrice(e.Pricing)))}", confidential: true);
        await db.SaveChangesAsync();
    }

    // ---- 6. Automatic quotation generation ------------------------------------------------------

    public async Task<Quotation> GenerateQuotationAsync(int actorId, int projectId, QuotationTermsInput terms)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.QuotationSpecialist);
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent).Include(x => x.Elevators)
            .Include(x => x.Drawings).Include(x => x.Deviations).Include(x => x.Quotations)
            .FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        RequireStatus(p, PricingStatuses);

        var errors = new List<string>();
        errors.AddRange(p.Elevators.Where(e => e.Pricing.HyundaiPrice <= 0).Select(e => $"{e.Number}: Hyundai purchase price not recorded"));
        errors.AddRange(p.Deviations.Where(d => d.CustomerDecision == CustomerDecision.Pending).Select(d => $"Customer decision pending on deviation “{d.Subject}”"));
        if (string.IsNullOrWhiteSpace(terms.PaymentTerms)) errors.Add("Payment terms");
        if (string.IsNullOrWhiteSpace(terms.DeliveryTerms)) errors.Add("Delivery terms");
        if (string.IsNullOrWhiteSpace(terms.Warranty)) errors.Add("Warranty");
        if (terms.ValidityDays <= 0) errors.Add("Validity (days)");
        ThrowIfAny(errors, "The quotation cannot be generated yet.");

        // Unreleased earlier revisions are superseded (kept, never deleted).
        foreach (var old in p.Quotations.Where(q => q.Status is QuotationStatus.Draft or QuotationStatus.PendingApproval or QuotationStatus.Approved or QuotationStatus.ReturnedForCostRevision))
        {
            old.Status = QuotationStatus.Superseded;
            await CancelApprovalsAsync(db, p, actor, ApprovalType.QuotationPrice, old.Id, "Superseded by a newer revision");
        }

        var revision = p.Quotations.Count == 0 ? 0 : p.Quotations.Max(q => q.Revision) + 1;
        var reason = p.Status switch
        {
            ProjectStatus.TechnicalRevisionRequired => "Technical revision",
            ProjectStatus.CommercialNegotiation => "Commercial revision (counteroffer)",
            _ => "Initial quotation"
        };
        var q = new Quotation
        {
            ProjectId = p.Id, Revision = revision, Number = $"{settings.QuotationPrefix}-{p.Code}-R{revision:00}", Reason = reason,
            PaymentTerms = terms.PaymentTerms.Trim(), DeliveryTerms = terms.DeliveryTerms.Trim(), ValidityDays = terms.ValidityDays,
            Warranty = terms.Warranty.Trim(), Notes = terms.Notes, CreatedById = actor.Id, CreatedAt = Now
        };
        // An approved counteroffer price is applied by the system (the Quotation Specialist does not set prices).
        if (p.RevisionTargetPrice is { } target)
        {
            var cost = p.Elevators.Sum(e => PriceCalculator.TotalCost(e.Pricing));
            Require(cost > 0, "Record the costs before generating the revision.");
            var margin = PriceCalculator.MarginForTarget(cost, target);
            foreach (var e in p.Elevators)
            {
                var sheet = e.Pricing.Clone();
                sheet.MarginPct = margin;
                e.Pricing = sheet;
            }
        }
        foreach (var e in p.Elevators.OrderBy(e => e.Number))
        {
            var drawing = p.Drawings.Where(d => d.ElevatorId == e.Id && d.Status != DrawingStatus.Superseded && d.Status != DrawingStatus.Requested)
                .OrderByDescending(d => d.Revision).FirstOrDefault();
            q.Lines.Add(new QuotationLine
            {
                ElevatorId = e.Id, ElevatorNumber = e.Number, SpecSummary = e.ShortSpec, Price = e.Pricing.Clone(),
                DrawingRef = drawing is null ? null : $"{e.Number} / Drawing Rev.{drawing.Revision:00}",
                TotalCost = PriceCalculator.TotalCost(e.Pricing), SellingPrice = PriceCalculator.SellingPrice(e.Pricing)
            });
        }
        q.TotalCost = q.Lines.Sum(l => l.TotalCost);
        q.TotalSellingPrice = q.Lines.Sum(l => l.SellingPrice);
        q.MarginPct = PriceCalculator.MarginPct(q.TotalCost, q.TotalSellingPrice);
        q.RequiredApprover = PriceCalculator.RequiredApprover(q.TotalSellingPrice, q.TotalCost, p.RevisionTargetPrice, p.ApprovedCostBasis, q.Lines.Count);
        q.Status = q.RequiredApprover is null ? QuotationStatus.Approved : QuotationStatus.PendingApproval;
        if (q.RequiredApprover is null) q.ApprovedAt = Now;
        p.Quotations.Add(q);
        await db.SaveChangesAsync();

        Log(db, p, actor, q.RequiredApprover is null ? $"Quotation {q.Number} generated" : $"Quotation {q.Number} submitted for CEO price approval",
            $"{reason}. Selling {Labels.Money(q.TotalSellingPrice)}, margin {q.MarginPct:0.##}%" +
            (q.RequiredApprover is null ? " — at the price the CEO already approved, on unchanged costs" : ""),
            confidential: true);

        if (q.RequiredApprover is { } approver)
            await CreateApprovalAsync(db, p, actor, ApprovalType.QuotationPrice, approver,
                $"Price approval — {q.Number}",
                $"Client: {p.Customer!.CompanyName}\nElevators: {q.Lines.Count}\nTotal cost: {Labels.Money(q.TotalCost)}\n" +
                $"Selling price: {Labels.Money(q.TotalSellingPrice)}\nMargin: {q.MarginPct:0.##}% (default {settings.DefaultMarginPct}%)\n" +
                "APPROVE, MODIFY the margin, or RETURN FOR COST REVISION.",
                q.Id, requestedValue: q.TotalSellingPrice, requestedMargin: q.MarginPct);
        await db.SaveChangesAsync();
        return q;
    }

    // ---- 7. Handover to Sales ---------------------------------------------------------------------

    public async Task ReleaseQuotationAsync(int actorId, int quotationId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.QuotationSpecialist);
        var q = await db.Quotations.FindAsync(quotationId) ?? throw new WorkflowException("Quotation not found.");
        var p = await ProjectAsync(db, q.ProjectId);
        RequireStatus(p, PricingStatuses);
        Require(q.Status == QuotationStatus.Approved, q.Status == QuotationStatus.PendingApproval
            ? "The quotation is waiting for the CEO's price approval." : "Only a CEO-approved quotation can be released.");

        foreach (var old in await db.Quotations.Where(x => x.ProjectId == p.Id && x.Id != q.Id && (x.Status == QuotationStatus.Released || x.Status == QuotationStatus.Sent)).ToListAsync())
            old.Status = QuotationStatus.Superseded;
        q.Status = QuotationStatus.Released;
        q.ReleasedAt = Now;
        p.RevisionTargetPrice = null;
        p.ApprovedCostBasis = null;

        await CompleteTasksAsync(db, p, actor, $"Quotation {q.Number} released to Sales", null, TaskType.PrepareQuotation, TaskType.ReviseQuotation);
        SetStatus(db, p, ProjectStatus.QuotationReady, actor, $"Release Quotation to Sales — {q.Number}");

        var drawings = await db.Drawings.Include(d => d.Elevator)
            .Where(d => d.ProjectId == p.Id && d.Status != DrawingStatus.Superseded && d.Status != DrawingStatus.Requested).ToListAsync();
        await OpenTaskAsync(db, p, TaskType.SendQuotationToClient, Role.SalesAgent, WorkingDays.Add(Today, 1),
            "Present & Follow Up Quotation — send quotation to client",
            $"Quotation {q.Number} ({Labels.Money(q.TotalSellingPrice)}) is ready.\nDrawings: " +
            (drawings.Count == 0 ? "none yet" : string.Join(", ", drawings.Select(d => $"{d.Elevator!.Number} Rev.{d.Revision:00}"))), q.Id);
        await db.SaveChangesAsync();
    }

    private async Task CancelApprovalsAsync(AppDbContext db, Project p, AppUser actor, ApprovalType type, int? relatedId, string reason)
    {
        var pending = await db.Approvals.Where(a => a.ProjectId == p.Id && a.Type == type && a.Status == ApprovalStatus.Pending)
            .Where(a => relatedId == null || a.RelatedId == relatedId).ToListAsync();
        foreach (var a in pending)
        {
            a.Status = ApprovalStatus.Cancelled;
            a.DecisionComment = reason;
            a.DecidedAt = Now;
            foreach (var t in await db.Tasks.Where(t => t.Type == TaskType.ApprovalDecision && t.RelatedId == a.Id && t.Status == WorkTaskStatus.Open).ToListAsync())
            {
                t.Status = WorkTaskStatus.Cancelled;
                t.CompletedAt = Now;
                t.CompletedById = actor.Id;
                t.Outcome = reason;
            }
        }
    }
}
