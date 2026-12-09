using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>
/// Spec v2 ch 4 — Final technical verification. The Technical Manager confirms the accepted configuration from the existing
/// documentation; a site survey or a technical revision is started only when needed. "Technically Verified" is a gate for
/// contract finalization (ch 5) and production activation (ch 6).
/// </summary>
public partial class WorkflowService
{
    private static void RequireVerificationOpen(Project p) =>
        Require(p.IsWon && p.TechnicalStatus is TechnicalStatus.VerificationPending or TechnicalStatus.SiteSurveyRequired or TechnicalStatus.TechnicalDeviation,
            "Technical verification is not open for this project.");

    /// <summary>Site survey measurements (optional unless the Technical Manager requested a site survey).</summary>
    public async Task RecordSiteMeasurementAsync(int actorId, int elevatorId, SiteMeasurementInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, TechnicalRoles);
        var el = await db.Elevators.Include(e => e.SiteMeasurement).FirstOrDefaultAsync(e => e.Id == elevatorId) ?? throw new WorkflowException("Elevator not found.");
        var p = await ProjectAsync(db, el.ProjectId);
        RequireVerificationOpen(p);
        Require(input.ShaftWidthMm > 0 && input.ShaftDepthMm > 0 && input.PitDepthMm > 0 && input.OverheadMm > 0 && input.TravelHeightMm > 0,
            "Enter all measured dimensions (shaft width / depth, pit, overhead, travel height).");

        var m = el.SiteMeasurement ?? new SiteMeasurement { ElevatorId = el.Id };
        m.ShaftWidthMm = input.ShaftWidthMm;
        m.ShaftDepthMm = input.ShaftDepthMm;
        m.PitDepthMm = input.PitDepthMm;
        m.OverheadMm = input.OverheadMm;
        m.TravelHeightMm = input.TravelHeightMm;
        m.Notes = input.Notes;
        m.MeasuredById = actor.Id;
        m.MeasuredOn = Today;
        if (el.SiteMeasurement is null) db.SiteMeasurements.Add(m);
        Log(db, p, actor, "Site measurement recorded",
            $"{el.Number}: shaft {m.ShaftWidthMm}×{m.ShaftDepthMm}, pit {m.PitDepthMm}, overhead {m.OverheadMm}, travel {m.TravelHeightMm} (spec: shaft {el.ShaftWidthMm}×{el.ShaftDepthMm}, pit {el.PitDepthMm}, overhead {el.OverheadMm})");
        await db.SaveChangesAsync();
    }

    public async Task ApproveFinalDrawingAsync(int actorId, int drawingId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, TechnicalRoles);
        var d = await db.Drawings.Include(x => x.Elevator).FirstOrDefaultAsync(x => x.Id == drawingId) ?? throw new WorkflowException("Drawing not found.");
        var p = await ProjectAsync(db, d.ProjectId);
        RequireVerificationOpen(p);
        Require(d.Status is DrawingStatus.Received or DrawingStatus.InternalReview or DrawingStatus.ReadyForCustomer,
            "Only a received, current drawing revision can be approved as final.");
        ApproveDrawing(db, d);
        Log(db, p, actor, "Final drawing approved", $"{d.Elevator!.Number} / Drawing Rev.{d.Revision:00}");
        await db.SaveChangesAsync();
    }

    private void ApproveDrawing(AppDbContext db, Drawing d)
    {
        foreach (var other in db.Drawings.Where(x => x.ElevatorId == d.ElevatorId && x.Id != d.Id && x.Status == DrawingStatus.FinalApproved))
            other.Status = DrawingStatus.Superseded;
        d.Status = DrawingStatus.FinalApproved;
        d.UpdatedAt = Now;
    }

    /// <summary>The latest usable drawing revision of an elevator (final-approved, or the newest one received).</summary>
    public static Drawing? CurrentDrawing(Project p, Elevator el) =>
        p.Drawings.FirstOrDefault(d => d.ElevatorId == el.Id && d.Status == DrawingStatus.FinalApproved)
        ?? p.Drawings.Where(d => d.ElevatorId == el.Id && d.Status is DrawingStatus.Received or DrawingStatus.InternalReview or DrawingStatus.ReadyForCustomer)
            .OrderByDescending(d => d.Revision).FirstOrDefault();

    /// <summary>What still prevents option A (TECHNICALLY CONFIRMED). Site measurements are not required (spec v2 ch 4.3).</summary>
    public static List<string> ValidateVerification(Project p)
    {
        var e = new List<string>();
        if (p.TechnicalStatus == TechnicalStatus.SiteSurveyRequired) e.Add("The requested site survey is not completed yet");
        foreach (var el in p.Elevators.OrderBy(x => x.Number))
            if (CurrentDrawing(p, el) is null) e.Add($"{el.Number}: no current drawing revision — request one from Quotation");
        foreach (var d in p.Deviations.Where(d => d.Stage == DeviationStage.TechnicalVerification))
        {
            if (d.Status != DeviationStatus.Resolved) e.Add($"Technical revision “{d.Subject}” is not resolved");
            if (d.HasCommercialImpact && d.ImpactApproval is not (ApprovalStatus.Approved or ApprovalStatus.Modified))
                e.Add($"Technical revision “{d.Subject}” affects price/deadline/configuration and the CEO has not approved its impact");
        }
        return e;
    }

    /// <summary>
    /// Spec v2 ch 4.4 — the Technical Manager's decision: A TECHNICALLY CONFIRMED, B SITE SURVEY REQUIRED (the survey returns the task
    /// to the Technical Manager) or C TECHNICAL REVISION REQUIRED (the existing revision process; price impact needs the CEO).
    /// </summary>
    public async Task DecideTechnicalVerificationAsync(int actorId, int projectId, TechnicalVerificationInput input)
    {
        Require(input.Decision is not null, "Choose Technically confirmed, Site survey required or Technical revision required.");
        if (input.Decision == TechnicalDecision.TechnicalRevisionRequired)
        {
            Require(input.Revision is not null, "Describe the change that requires a technical revision.");
            await using (var check = await dbf.CreateDbContextAsync())
            {
                await ActorAsync(check, actorId, Role.TechnicalManager);
                RequireVerificationOpen(await ProjectAsync(check, projectId));
            }
            await AddDeviationAsync(actorId, projectId, input.Revision!);
            return;
        }

        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.TechnicalManager);
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent)
            .Include(x => x.Elevators).ThenInclude(e => e.SiteMeasurement).Include(x => x.Drawings).Include(x => x.Deviations)
            .Include(x => x.WonRecord).ThenInclude(w => w!.FinalQuotation)
            .Include(x => x.Instalments).ThenInclude(i => i.Payments)
            .FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        RequireVerificationOpen(p);

        if (input.Decision == TechnicalDecision.SiteSurveyRequired)
        {
            Require(p.TechnicalStatus == TechnicalStatus.VerificationPending, "A site survey or technical revision is already in progress.");
            Require(!string.IsNullOrWhiteSpace(input.Comments), "Say what the site survey must check (missing information or changed site conditions).");
            SetTechnical(db, p, TechnicalStatus.SiteSurveyRequired, actor, input.Comments!.Trim());
            await CompleteTasksAsync(db, p, actor, $"Site survey required: {input.Comments.Trim()}", null, TaskType.FinalTechnicalVerification);
            await OpenTaskAsync(db, p, TaskType.SiteSurvey, Role.SiteEngineer, WorkingDays.Add(Today, settings.TechnicalVerificationWorkingDays),
                "Perform Site Survey", $"Requested by {actor.Name} during final technical verification: {input.Comments.Trim()}\n" +
                "Record the measurements of each elevator and upload the site survey report. The task then returns to the Technical Manager.");
            await db.SaveChangesAsync();
            return;
        }

        // A — TECHNICALLY CONFIRMED
        var errors = ValidateVerification(p);
        if (!input.SpecificationsConfirmed) errors.Add("Confirm that the specifications match the accepted quotation and the site conditions");
        ThrowIfAny(errors, "Technical verification cannot be confirmed yet.");

        var lines = new List<string> { $"Accepted quotation: {p.WonRecord?.FinalQuotation?.Number}" };
        foreach (var el in p.Elevators.OrderBy(x => x.Number))
        {
            var drawing = CurrentDrawing(p, el)!;
            if (drawing.Status != DrawingStatus.FinalApproved) ApproveDrawing(db, drawing);
            lines.Add($"{el.Number}: {el.ShortSpec} · drawing Rev.{drawing.Revision:00}" +
                      (el.SiteMeasurement is { } m ? $" · site survey {m.MeasuredOn:dd MMM yyyy}" : ""));
        }
        p.VerifiedByEngineerId = actor.Id;
        p.VerificationDate = Today;
        p.VerificationNotes = string.IsNullOrWhiteSpace(input.Comments) ? null : input.Comments.Trim();
        p.VerificationSnapshot = string.Join("\n", lines);
        SetTechnical(db, p, TechnicalStatus.TechnicallyVerified, actor, $"TECHNICALLY CONFIRMED by {actor.Name}. {p.VerificationNotes}");
        Log(db, p, actor, "Verified technical configuration", p.VerificationSnapshot);
        await CompleteTasksAsync(db, p, actor, "Technically confirmed", null, TaskType.FinalTechnicalVerification);
        Notify(db, p, null, Role.LegalSpecialist, "Technical configuration verified",
            $"{p.Code} {p.Name}: the contract can now be finalized on the verified technical configuration.");
        await TryOpenHyundaiAdvanceAsync(db, p, actor);
        await db.SaveChangesAsync();
    }

    /// <summary>Option B completed: the site survey report returns the verification to the Technical Manager.</summary>
    public async Task CompleteSiteSurveyAsync(int actorId, int projectId, FileUpload? report, string? notes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, TechnicalRoles);
        var p = await db.Projects.Include(x => x.Elevators).ThenInclude(e => e.SiteMeasurement)
            .FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        Require(p.TechnicalStatus == TechnicalStatus.SiteSurveyRequired, "No site survey has been requested for this project.");
        var errors = p.Elevators.Where(e => e.SiteMeasurement is null).OrderBy(e => e.Number).Select(e => $"{e.Number}: site measurements").ToList();
        if (report is null) errors.Add("Site survey report");
        ThrowIfAny(errors, "The site survey is incomplete.");

        await AddDocumentAsync(db, p, actor, DocumentCategory.SiteMeasurementReport, report!, "Site survey report");
        await CompleteTasksAsync(db, p, actor, $"Site survey completed. {notes}", null, TaskType.SiteSurvey);
        SetTechnical(db, p, TechnicalStatus.VerificationPending, actor, "Site survey completed — back to the Technical Manager");
        await OpenTaskAsync(db, p, TaskType.FinalTechnicalVerification, Role.TechnicalManager, WorkingDays.Add(Today, 2),
            "Final Technical Verification — site survey completed", $"Site survey by {actor.Name}. {notes}");
        await db.SaveChangesAsync();
    }
}
