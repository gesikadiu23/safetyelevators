using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;

namespace SafetyElevators.Core.Services;

/// <summary>Section 1 — Sales Agent: project registration, elevators, documents, Submit for Quotation.</summary>
public partial class WorkflowService
{
    private static readonly ProjectStatus[] EditableStatuses =
        [ProjectStatus.Draft, ProjectStatus.ReadyForQuotation, ProjectStatus.AdditionalInfoRequested];

    public static bool IsEditable(Project p) => EditableStatuses.Contains(p.Status);

    /// <summary>Everything that must be filled in before the Sales Agent can submit for quotation.</summary>
    public static List<string> ValidateForQuotation(Project p)
    {
        var e = new List<string>();
        void Req(object? v, string label)
        {
            if (v is null || (v is string s && string.IsNullOrWhiteSpace(s))) e.Add(label);
        }

        Req(p.Name, "Project name");
        Req(p.Location, "Location");
        Req(p.Developer, "Developer / Investor");
        Req(p.ExpectedOrderDate, "Expected order date");
        Req(p.ExpectedInstallationDate, "Expected installation date");
        if (p.ExpectedOrderDate is { } o && p.ExpectedInstallationDate is { } i && i < o)
            e.Add("Expected installation date must be after the expected order date");
        if (p.TotalElevators < 1) e.Add("Total number of elevators");
        else if (p.Elevators.Count != p.TotalElevators)
            e.Add($"Elevator records: {p.Elevators.Count} of {p.TotalElevators} created");
        if (!p.Documents.Any(d => d.Category is DocumentCategory.Drawing or DocumentCategory.BOQ or DocumentCategory.Specification or DocumentCategory.TenderDocument))
            e.Add("At least one uploaded document (drawings, BOQ, specifications or tender documents)");

        foreach (var el in p.Elevators.OrderBy(x => x.Number))
        {
            var missing = MissingElevatorFields(el);
            if (missing.Count > 0) e.Add($"{el.Number}: {string.Join(", ", missing)}");
        }
        return e;
    }

    public static List<string> MissingElevatorFields(Elevator el)
    {
        var m = new List<string>();
        if (el.Type is null) m.Add("type");
        if (el.CapacityKg is not > 0) m.Add("capacity");
        if (el.Persons is not > 0) m.Add("persons");
        if (el.Speed is not > 0) m.Add("speed");
        if (el.Stops is not > 1) m.Add("floors / stops");
        if (el.TravelHeightMm is not > 0) m.Add("travel height");
        if (el.ShaftWidthMm is not > 0 || el.ShaftDepthMm is not > 0) m.Add("shaft width / depth");
        if (string.IsNullOrWhiteSpace(el.DoorOpening)) m.Add("door opening");
        if (el.PitDepthMm is not > 0) m.Add("pit depth");
        if (el.OverheadMm is not > 0) m.Add("overhead");
        if (el.Entrances is not > 0) m.Add("number of entrances");
        if (el.MachineRoom is null) m.Add("machine room / MRL");
        return m;
    }

    private async Task<Project> LoadForValidationAsync(AppDbContext db, int projectId)
    {
        var p = await db.Projects.Include(x => x.Customer).Include(x => x.SalesAgent).Include(x => x.Elevators).Include(x => x.Documents)
            .FirstOrDefaultAsync(x => x.Id == projectId) ?? throw new WorkflowException("Project not found.");
        return p;
    }

    /// <summary>Draft ⇄ Ready for Quotation, recomputed whenever registration data changes.</summary>
    private void RecomputeReadiness(AppDbContext db, Project p, AppUser actor)
    {
        if (p.Status is not (ProjectStatus.Draft or ProjectStatus.ReadyForQuotation)) return;
        var ready = ValidateForQuotation(p).Count == 0;
        SetStatus(db, p, ready ? ProjectStatus.ReadyForQuotation : ProjectStatus.Draft, actor,
            ready ? "All mandatory information completed" : "Mandatory information missing");
    }

    private async Task<string> NextProjectCodeAsync(AppDbContext db)
    {
        var year = Today.Year;
        var prefix = $"{settings.CountryCode}-{year}-";
        var codes = await db.Projects.Where(p => p.Code.StartsWith(prefix)).Select(p => p.Code).ToListAsync();
        var next = codes.Select(c => int.TryParse(c[prefix.Length..], out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
        return $"{prefix}{next:0000}";
    }

    public async Task<Project> CreateProjectAsync(int actorId, Project input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var customer = await db.Customers.FindAsync(input.CustomerId) ?? throw new WorkflowException("Select an existing customer first.");
        Require(!string.IsNullOrWhiteSpace(input.Name), "Project name is required.");

        var p = new Project
        {
            CustomerId = customer.Id,
            SalesAgentId = actor.HasRole(Role.SalesAgent) && !Access.Can(actor, Permission.ViewAllProjects) ? actor.Id : customer.ResponsibleAgentId,
            Code = await NextProjectCodeAsync(db),
            Status = ProjectStatus.Draft,
            ProductionLeadTimeDays = settings.ProductionLeadTimeDays,
            CreatedAt = Now,
            UpdatedAt = Now
        };
        CopyProject(input, p);
        db.Projects.Add(p);
        await db.SaveChangesAsync();

        Log(db, p, actor, "Project registered", $"{p.Code} for {customer.CompanyName}");
        await OpenTaskAsync(db, p, TaskType.CompleteProjectRegistration, Role.SalesAgent, null,
            "Complete project registration & submit for quotation",
            "Fill in the project, every elevator record and upload the documents, then click Submit for Quotation.");
        await db.SaveChangesAsync();
        return p;
    }

    public async Task UpdateProjectAsync(int actorId, Project input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var p = await LoadForValidationAsync(db, input.Id);
        RequireSalesOwner(p, actor);
        Require(IsEditable(p), "Project data is locked once it has been submitted for quotation. Technical changes go through deviations.");
        CopyProject(input, p);
        Log(db, p, actor, "Project details updated");
        RecomputeReadiness(db, p, actor);
        await db.SaveChangesAsync();
    }

    private static void CopyProject(Project from, Project to)
    {
        to.Name = from.Name.Trim();
        to.Location = from.Location.Trim();
        to.Developer = from.Developer.Trim();
        to.Architect = from.Architect;
        to.Phase = from.Phase;
        to.ExpectedOrderDate = from.ExpectedOrderDate;
        to.ExpectedInstallationDate = from.ExpectedInstallationDate;
        to.TotalElevators = from.TotalElevators;
        to.KnownCompetitors = from.KnownCompetitors;
        to.CustomerRequirements = from.CustomerRequirements;
    }

    public async Task<Elevator> SaveElevatorAsync(int actorId, int projectId, Elevator input)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var p = await LoadForValidationAsync(db, projectId);
        RequireSalesOwner(p, actor);
        Require(IsEditable(p), "Elevator data is locked once the project has been submitted for quotation.");

        Elevator el;
        if (input.Id == 0)
        {
            Require(p.Elevators.Count < Math.Max(p.TotalElevators, 1) || p.TotalElevators == 0,
                $"The project declares {p.TotalElevators} elevators. Increase the total first.");
            el = new Elevator { ProjectId = p.Id, Pricing = new PriceSheet { MarginPct = settings.DefaultMarginPct } };
            p.Elevators.Add(el);
        }
        else
        {
            el = p.Elevators.FirstOrDefault(e => e.Id == input.Id) ?? throw new WorkflowException("Elevator not found.");
        }

        var nextNo = p.Elevators.Where(e => e != el).Select(e => int.TryParse(e.Number.Replace("EL-", ""), out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
        var number = string.IsNullOrWhiteSpace(input.Number) ? $"EL-{nextNo:00}" : input.Number.Trim().ToUpperInvariant();
        Require(!p.Elevators.Any(e => e != el && e.Number == number), $"Elevator number {number} already exists in this project.");
        el.Number = number;
        el.Type = input.Type;
        el.CapacityKg = input.CapacityKg;
        el.Persons = input.Persons;
        el.Speed = input.Speed;
        el.Stops = input.Stops;
        el.TravelHeightMm = input.TravelHeightMm;
        el.ShaftWidthMm = input.ShaftWidthMm;
        el.ShaftDepthMm = input.ShaftDepthMm;
        el.CabinSize = input.CabinSize;
        el.DoorOpening = input.DoorOpening;
        el.PitDepthMm = input.PitDepthMm;
        el.OverheadMm = input.OverheadMm;
        el.EntranceType = input.EntranceType;
        el.Entrances = input.Entrances;
        el.MachineRoom = input.MachineRoom;
        el.PowerSupply = input.PowerSupply;
        el.En81Requirements = input.En81Requirements;
        el.Finishing = input.Finishing;
        el.SpecialOptions = input.SpecialOptions;
        el.TechnicalComments = input.TechnicalComments;

        Log(db, p, actor, input.Id == 0 ? "Elevator added" : "Elevator updated", el.Number);
        RecomputeReadiness(db, p, actor);
        await db.SaveChangesAsync();
        return el;
    }

    public async Task DeleteElevatorAsync(int actorId, int elevatorId)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var el = await db.Elevators.FindAsync(elevatorId) ?? throw new WorkflowException("Elevator not found.");
        var p = await LoadForValidationAsync(db, el.ProjectId);
        RequireSalesOwner(p, actor);
        Require(IsEditable(p), "Elevator data is locked once the project has been submitted for quotation.");
        p.Elevators.Remove(el);
        db.Elevators.Remove(el);
        Log(db, p, actor, "Elevator removed", el.Number);
        RecomputeReadiness(db, p, actor);
        await db.SaveChangesAsync();
    }

    public async Task<ProjectDocument> UploadDocumentAsync(int actorId, int projectId, DocumentCategory category, FileUpload file,
        string? description = null, int? elevatorId = null)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId);
        var p = await LoadForValidationAsync(db, projectId);
        var doc = await AddDocumentAsync(db, p, actor, category, file, description, elevatorId);
        p.Documents.Add(doc);
        RecomputeReadiness(db, p, actor);
        await db.SaveChangesAsync();
        return doc;
    }

    /// <summary>Draft → Ready for Quotation → "Submit for Quotation": 4 things happen automatically.</summary>
    public async Task SubmitForQuotationAsync(int actorId, int projectId, DateOnly requestedDeadline)
    {
        await using var db = await dbf.CreateDbContextAsync();
        var actor = await ActorAsync(db, actorId, SalesRoles);
        var p = await LoadForValidationAsync(db, projectId);
        RequireSalesOwner(p, actor);
        RequireStatus(p, ProjectStatus.Draft, ProjectStatus.ReadyForQuotation);
        ThrowIfAny(ValidateForQuotation(p), "The project cannot be submitted for quotation while critical information is missing.");
        Require(requestedDeadline >= Today, "The requested quotation deadline cannot be in the past.");

        p.RequestedQuotationDeadline = requestedDeadline;
        // 1. Project status
        SetStatus(db, p, ProjectStatus.QuotationRequested, actor, "Submit for Quotation");
        // 2. Sales Agent's task completed
        await CompleteTasksAsync(db, p, actor, "Submitted for quotation", null, TaskType.CompleteProjectRegistration);
        // 3 + 4. New task for the Quotation Specialist, with notification
        await OpenTaskAsync(db, p, TaskType.PrepareQuotation, Role.QuotationSpecialist, requestedDeadline,
            "Prepare Technical & Commercial Quotation",
            $"New Quotation Request — {p.Name}\nClient: {p.Customer!.CompanyName}\nSales Agent: {p.SalesAgent!.Name}\n" +
            $"No. of Elevators: {p.TotalElevators}\nRequested Deadline: {requestedDeadline:dd MMMM}\n" +
            "Project information and documents available in the system.");
        await db.SaveChangesAsync();
    }
}
