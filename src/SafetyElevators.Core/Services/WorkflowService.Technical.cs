using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>Phase 4 — Technical verification. "Technically Verified" is a gate.</summary>
public partial class WorkflowService
{
    private static void RequireVerificationOpen(Project p) =>
        Require(p.IsWon && p.TechnicalStatus is TechnicalStatus.SiteVerification or TechnicalStatus.TechnicalDeviation,
            "Technical verification is not open for this project.");

    public async Task RecordSiteMeasurementAsync(int actorId, int elevatorId, SiteMeasurementInput input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.Engineer);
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
        var actor = await ActorAsync(db, actorId, Role.Engineer);
        var d = await db.Drawings.Include(x => x.Elevator).FirstOrDefaultAsync(x => x.Id == drawingId) ?? throw new WorkflowException("Drawing not found.");
        var p = await ProjectAsync(db, d.ProjectId);
        RequireVerificationOpen(p);
        Require(d.Status is DrawingStatus.Received or DrawingStatus.InternalReview or DrawingStatus.ReadyForCustomer,
            "Only a received, current drawing revision can be approved as final.");
        foreach (var other in await db.Drawings.Where(x => x.ElevatorId == d.ElevatorId && x.Id != d.Id && x.Status == DrawingStatus.FinalApproved).ToListAsync())
            other.Status = DrawingStatus.Superseded;
        d.Status = DrawingStatus.FinalApproved;
        d.UpdatedAt = Now;
        Log(db, p, actor, "Final drawing approved", $"{d.Elevator!.Number} / Drawing Rev.{d.Revision:00}");
        await db.SaveChangesAsync();
    }

    public static List<string> ValidateVerification(Project p)
    {
        var e = new List<string>();
        if (!p.Documents.Any(d => d.Category == DocumentCategory.SiteMeasurementReport)) e.Add("Site Measurement Report uploaded");
        foreach (var el in p.Elevators.OrderBy(x => x.Number))
        {
            if (el.SiteMeasurement is null) e.Add($"{el.Number}: site measurements");
            if (!p.Drawings.Any(d => d.ElevatorId == el.Id && d.Status == DrawingStatus.FinalApproved)) e.Add($"{el.Number}: final approved drawing revision");
        }
        foreach (var d in p.Deviations.Where(d => d.Stage == DeviationStage.TechnicalVerification))
        {
            if (d.Status != DeviationStatus.Resolved) e.Add($"Deviation “{d.Subject}” is not resolved");
            if (d.HasCommercialImpact && d.ImpactApproval is not (ApprovalStatus.Approved or ApprovalStatus.Modified))
                e.Add($"Deviation “{d.Subject}” affects price/deadline/configuration and its impact is not approved");
        }
        return e;
    }

    public async Task MarkTechnicallyVerifiedAsync(int actorId, int projectId, bool finalSpecificationsConfirmed, string? notes)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, Role.Engineer);
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent)
            .Include(x => x.Elevators).ThenInclude(e => e.SiteMeasurement).Include(x => x.Documents).Include(x => x.Drawings).Include(x => x.Deviations)
            .Include(x => x.Instalments).ThenInclude(i => i.Payments)
            .FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        RequireVerificationOpen(p);
        var errors = ValidateVerification(p);
        if (!finalSpecificationsConfirmed) errors.Add("Confirm the final elevator specifications");
        ThrowIfAny(errors, "Technical verification cannot be closed yet.");

        p.VerifiedByEngineerId = actor.Id;
        p.VerificationDate = Today;
        p.VerificationNotes = notes;
        SetTechnical(db, p, TechnicalStatus.TechnicallyVerified, actor, $"Gate passed. Engineer: {actor.Name}. {notes}");
        await CompleteTasksAsync(db, p, actor, "Technically verified", null, TaskType.SiteMeasurementVerification);
        await TryOpenHyundaiAdvanceAsync(db, p, actor);
        await db.SaveChangesAsync();
    }
}
