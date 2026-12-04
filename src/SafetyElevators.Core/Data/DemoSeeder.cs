using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Domain;
using SafetyElevators.Core.Services;

namespace SafetyElevators.Core.Data;

/// <summary>
/// Demo users and projects. Projects are pushed through the real workflow engine, so the demo data is always
/// consistent with the rules (and doubles as an end-to-end smoke test).
/// </summary>
public class DemoSeeder(IDbContextFactory<AppDbContext> dbf, WorkflowService wf, CustomerService customers)
{
    public static readonly (string Name, Role Role)[] DemoUsers =
    [
        ("Arben Hoxha", Role.SalesAgent),
        ("Elira Shehu", Role.SalesAgent),
        ("Dritan Kola", Role.QuotationSpecialist),
        ("Mira Leka", Role.CommercialManager),
        ("Gentian Basha", Role.Ceo),
        ("Ana Dervishi", Role.Legal),
        ("Klevis Marku", Role.Engineer),
        ("Besa Gjoni", Role.Finance),
        ("Ilir Prifti", Role.Production),
    ];

    private Dictionary<string, int> _ids = [];
    private int Id(string name) => _ids[name];
    private int Sales1 => Id("Arben Hoxha");
    private int Sales2 => Id("Elira Shehu");
    private int Qs => Id("Dritan Kola");
    private int Cm => Id("Mira Leka");
    private int Ceo => Id("Gentian Basha");
    private int Legal => Id("Ana Dervishi");
    private int Eng => Id("Klevis Marku");
    private int Fin => Id("Besa Gjoni");
    private int Prod => Id("Ilir Prifti");
    private DateOnly Today => wf.Today;

    public async Task SeedUsersAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (!await db.Users.AnyAsync())
        {
            db.Users.AddRange(DemoUsers.Select(u => new AppUser
            {
                Name = u.Name, Role = u.Role, Email = $"{u.Name.ToLowerInvariant().Replace(' ', '.')}@safety-elevators.example"
            }));
            await db.SaveChangesAsync();
        }
        _ids = await db.Users.ToDictionaryAsync(u => u.Name, u => u.Id);
    }

    public async Task SeedAsync()
    {
        await using (var db = await dbf.CreateDbContextAsync())
            if (await db.Projects.AnyAsync()) return;
        await SeedUsersAsync();

        var abc = await Customer("ABC Development sh.p.k.", "L91234567A", "Rruga e Kavajës 120, Tirana", "abc-development.example", "Erion Dema", "Project Director", "+355 69 200 1001", Sales1, "Referral");
        var riviera = await Customer("Riviera Residences sh.p.k.", "L82345678B", "Lungomare, Vlorë", "riviera-residences.example", "Sara Kola", "Procurement Manager", "+355 69 200 1002", Sales2, "Trade fair");
        var port = await Customer("Port Holdings sh.a.", "K73456789C", "Lagjia 1, Durrës", "port-holdings.example", "Andi Meta", "Technical Director", "+355 69 200 1003", Sales1, "Existing customer");
        var medical = await Customer("Vlora Medical Group sh.p.k.", "M64567890D", "Rruga Sadik Zotaj, Vlorë", "vlora-medical.example", "Dr. Luan Hysa", "Chief Operating Officer", "+355 69 200 1004", Sales2, "Tender portal");
        var mall = await Customer("North Mall Investments sh.p.k.", "L55678901E", "Bulevardi Skënderbeu, Shkodër", "north-mall.example", "Klea Gjoka", "Investment Manager", "+355 69 200 1005", Sales1, "Website");

        // 1 — Draft: registration in progress (documents still missing).
        var p1 = await Project(abc, Sales1, "Blloku Business Tower", "Tirana, Blloku", 3, ProjectPhase.Design, uploadDocs: false, createElevators: 2);

        // 5 — Quotation sent, follow-up open.
        var p5 = await Project(mall, Sales1, "North Mall Shkodër", "Shkodër", 4, ProjectPhase.Tender);
        await QuoteAndSend(p5, 27m);

        // 2 — With Quotation: Hyundai registered, shaft deviation waiting for the customer, drawings requested.
        var p2 = await Project(riviera, Sales2, "Riviera Residence — Block A", "Vlorë, Lungomare", 2, ProjectPhase.Construction);
        await wf.SubmitForQuotationAsync(Sales2, p2.Id, WorkingDays.Add(Today, 7));
        await wf.RegisterWithHyundaiAsync(Qs, p2.Id, new HyundaiRegistrationInput { Reference = "HDEL-Q-26-11873", SubmissionDate = Today, ExpectedResponseDate = Today.AddDays(10) });
        var p2Full = (await wf.GetProjectAsync(p2.Id))!;
        await wf.AddDeviationAsync(Qs, p2.Id, new DeviationInput
        {
            ElevatorId = p2Full.Elevators[0].Id, Subject = "Shaft size", CustomerRequirement = "Shaft 1800 × 1800 mm",
            HyundaiProposedSolution = "Hyundai requires minimum 1850 × 1900 mm", Difference = "+50 mm width, +100 mm depth", RequiresCustomerApproval = true
        });
        foreach (var el in p2Full.Elevators) await wf.RequestDrawingAsync(Qs, p2.Id, el.Id, "Preliminary layout drawing");

        // 3 — Quotation at 22% margin waiting for the Commercial Manager.
        var p3 = await Project(port, Sales1, "Port View Hotel", "Durrës", 3, ProjectPhase.Tender);
        await wf.SubmitForQuotationAsync(Sales1, p3.Id, WorkingDays.Add(Today, 5));
        await wf.RegisterWithHyundaiAsync(Qs, p3.Id, new HyundaiRegistrationInput { Reference = "HDEL-Q-26-11902", SubmissionDate = Today, ExpectedResponseDate = Today.AddDays(7) });
        await Price(p3.Id, 22m);
        await wf.GenerateQuotationAsync(Qs, p3.Id, new QuotationTermsInput());

        // 4 — Won, contract signed, client advance collected, technically verified, Hyundai advance paid → production.
        var p4 = await Project(medical, Sales2, "Vlora Hospital Extension", "Vlorë", 6, ProjectPhase.Construction, hospital: true);
        var q4 = await QuoteAndSend(p4, 25m);
        await RunToProduction(p4, q4);

        // Lost projects feed the loss-analysis dashboard.
        var p6 = await Project(port, Sales1, "Durrës Marina Apartments", "Durrës", 2, ProjectPhase.Tender);
        await QuoteAndSend(p6, 26m);
        await wf.MarkLostAsync(Sales1, p6.Id, new LostInput
        {
            PrimaryReason = LossReason.Price, WinningCompetitor = Competitor.Schindler, WinningBrand = "Schindler 3000", WinningPrice = 82000m,
            ReasonStatedByClient = true, InformationSource = InformationSource.Client, Comments = "Client shared the competing offer; ~10% lower."
        });
        var p7 = await Project(abc, Sales1, "Kombinat Residence", "Tirana, Kombinat", 2, ProjectPhase.Concept);
        await QuoteAndSend(p7, 28m);
        await wf.MarkLostAsync(Sales1, p7.Id, new LostInput
        {
            PrimaryReason = LossReason.ProjectPostponed, WinningCompetitor = Competitor.Unknown, ReasonStatedByClient = true,
            InformationSource = InformationSource.Developer, Comments = "Developer is waiting for the building permit.", RecontactDate = Today.AddMonths(3)
        });
        var p8 = await Project(riviera, Sales2, "Riviera Residence — Block B", "Vlorë", 2, ProjectPhase.Design);
        await QuoteAndSend(p8, 25m);
        await wf.MarkLostAsync(Sales2, p8.Id, new LostInput
        {
            PrimaryReason = LossReason.Price, WinningCompetitor = Competitor.KONE, ReasonStatedByClient = false,
            InformationSource = InformationSource.MarketInformation, Comments = "Heard from the consultant that KONE was cheaper; not confirmed."
        });
    }

    // ------------------------------------------------------------ building blocks (public for tests)

    public async Task<Customer> Customer(string name, string nipt, string address, string website, string contact, string position, string phone, int agentId, string lead) =>
        await customers.CreateAsync(agentId, new Customer
        {
            CompanyName = name, RegistrationNo = nipt, Address = address, Website = website, ContactPerson = contact, ContactPosition = position,
            Phone = phone, Email = $"{contact.Split(' ')[^1].ToLowerInvariant()}@{website}", LeadSource = lead, ResponsibleAgentId = agentId
        });

    public async Task<Project> Project(Customer c, int agentId, string name, string location, int elevators, ProjectPhase phase,
        bool uploadDocs = true, int? createElevators = null, bool hospital = false)
    {
        var p = await wf.CreateProjectAsync(agentId, new Project
        {
            CustomerId = c.Id, Name = name, Location = location, Developer = c.CompanyName, Architect = "Studio Arkitekt", Phase = phase,
            ExpectedOrderDate = Today.AddDays(45), ExpectedInstallationDate = Today.AddDays(240), TotalElevators = elevators,
            KnownCompetitors = "Schindler, KONE", CustomerRequirements = "EN 81-20/50 compliant, stainless steel cabins"
        });
        for (var i = 1; i <= (createElevators ?? elevators); i++)
        {
            var bed = hospital && i <= 2;
            await wf.SaveElevatorAsync(agentId, p.Id, new Elevator
            {
                Type = bed ? ElevatorType.Hospital : i == elevators && elevators > 2 ? ElevatorType.Service : ElevatorType.Passenger,
                CapacityKg = bed ? 1600 : 1000, Persons = bed ? 21 : 13, Speed = bed ? 1.0m : 1.6m, Stops = 8, TravelHeightMm = 24500,
                ShaftWidthMm = bed ? 2400 : 1800, ShaftDepthMm = bed ? 3000 : 1800, CabinSize = bed ? "1400 × 2400" : "1100 × 1400",
                DoorOpening = bed ? "1300 × 2100 telescopic" : "900 × 2100 centre opening", PitDepthMm = 1400, OverheadMm = 3800,
                EntranceType = "Single", Entrances = 1, MachineRoom = MachineRoomType.MRL, PowerSupply = "400V / 50Hz",
                En81Requirements = "EN 81-20 / EN 81-50" + (bed ? ", EN 81-72 firefighter" : ""), Finishing = "Brushed stainless steel, granite floor"
            });
        }
        if (uploadDocs)
            await wf.UploadDocumentAsync(agentId, p.Id, DocumentCategory.Drawing, Pdf($"{name} - architectural drawings.pdf", "Architectural drawings", "Sections and floor plans"));
        return p;
    }

    public async Task Price(int projectId, decimal margin)
    {
        var p = (await wf.GetProjectAsync(projectId))!;
        var sheets = p.Elevators.ToDictionary(e => e.Id, e => new PriceSheet
        {
            HyundaiPrice = e.Type == ElevatorType.Hospital ? 36000m : 28000m, Freight = 1800m, Customs = 1200m, LocalTransport = 400m,
            Installation = 4000m, TestingCertification = 600m, OtherDirectCosts = 0m, AllocatedOperatingCost = 0m, Contingency = 0m, MarginPct = margin
        });
        await wf.SavePricingAsync(Qs, projectId, sheets);
    }

    public async Task<Quotation> QuoteAndSend(Project p, decimal margin)
    {
        await wf.SubmitForQuotationAsync(p.SalesAgentId, p.Id, WorkingDays.Add(Today, 5));
        await wf.RegisterWithHyundaiAsync(Qs, p.Id, new HyundaiRegistrationInput
        {
            Reference = $"HDEL-Q-26-{10000 + p.Id * 37}", SubmissionDate = Today, ExpectedResponseDate = Today.AddDays(7)
        });
        var full = (await wf.GetProjectAsync(p.Id))!;
        foreach (var el in full.Elevators)
        {
            await wf.RequestDrawingAsync(Qs, p.Id, el.Id, null);
            var d = (await wf.GetProjectAsync(p.Id))!.Drawings.Single(x => x.ElevatorId == el.Id && x.Status == DrawingStatus.Requested);
            await wf.AdvanceDrawingAsync(Qs, d.Id, Pdf($"{el.Number}_Rev00.pdf", $"{el.Number} layout drawing Rev.00", "Hyundai preliminary layout"));
            await wf.AdvanceDrawingAsync(Qs, d.Id);
            await wf.AdvanceDrawingAsync(Qs, d.Id);
        }
        await Price(p.Id, margin);
        var q = await wf.GenerateQuotationAsync(Qs, p.Id, new QuotationTermsInput());
        if (q.Status == QuotationStatus.PendingApproval)
        {
            var approval = (await wf.GetProjectAsync(p.Id))!.Approvals.Single(a => a.Status == ApprovalStatus.Pending);
            await wf.DecideAsync(approval.RequiredRole == Role.Ceo ? Ceo : Cm, approval.Id, ApprovalDecision.Approve, "OK");
        }
        await wf.ReleaseQuotationAsync(Qs, q.Id);
        await wf.SendQuotationToClientAsync(p.SalesAgentId, q.Id, "client@example.com", "Please find our quotation attached.");
        return q;
    }

    public async Task RunToProduction(Project p, Quotation q)
    {
        await wf.MarkWonAsync(p.SalesAgentId, p.Id, new WonInput
        {
            FinalAgreedValue = q.TotalSellingPrice, FinalQuotationId = q.Id, PaymentTerms = "30% advance, 40% before shipment, 20% delivery, 10% installation",
            ExpectedContractDate = Today.AddDays(7), ExpectedDelivery = Today.AddDays(120), WrittenConfirmationAttached = true,
            WrittenConfirmation = Pdf("Client confirmation.pdf", "Written confirmation", $"We confirm quotation {q.Number}")
        });

        // Phase 4
        var full = (await wf.GetProjectAsync(p.Id))!;
        foreach (var el in full.Elevators)
        {
            await wf.RecordSiteMeasurementAsync(Eng, el.Id, new SiteMeasurementInput
            {
                ShaftWidthMm = el.ShaftWidthMm, ShaftDepthMm = el.ShaftDepthMm, PitDepthMm = el.PitDepthMm, OverheadMm = el.OverheadMm, TravelHeightMm = el.TravelHeightMm
            });
            var drawing = full.Drawings.Single(d => d.ElevatorId == el.Id && d.Status == DrawingStatus.ReadyForCustomer);
            await wf.ApproveFinalDrawingAsync(Eng, drawing.Id);
        }
        await wf.UploadDocumentAsync(Eng, p.Id, DocumentCategory.SiteMeasurementReport, Pdf("Site measurement report.pdf", "Site Measurement Report", "All shafts within tolerance"));
        await wf.MarkTechnicallyVerifiedAsync(Eng, p.Id, true, "All shafts within tolerance.");

        // Phase 5
        await wf.UploadContractDraftAsync(Legal, p.Id, Pdf("Contract draft V01.pdf", "Contract Draft V01"), null);
        full = (await wf.GetProjectAsync(p.Id))!;
        await wf.SendContractVersionAsync(Legal, full.Contract!.Versions.Single().Id, "legal@example.com", "Draft contract for your review.");
        await wf.RecordContractCommentAsync(Legal, p.Id, new ContractCommentInput
        {
            Category = ContractCommentCategory.Acceptable, Clause = "Clause 2 — Notices", ClientRequest = "Change contact person to the COO"
        });
        await wf.MarkContractAgreedAsync(Legal, p.Id, Pdf("Final contract V02.pdf", "Final Contract V02"), null);
        await wf.MarkContractSignedAsync(Legal, p.Id, new SignContractInput
        {
            ContractNumber = $"SE-CTR-{Today.Year}-{p.Id:000}", ContractDate = Today, EffectiveDate = Today,
            SignedContract = Pdf("Signed contract.pdf", "Signed contract")
        });

        // Phase 6 — invoice and collect the advance (Gate #1), then pay the Hyundai advance (starts Phase 7).
        full = (await wf.GetProjectAsync(p.Id))!;
        var advance = full.Instalments.First(i => i.IsAdvance);
        await wf.IssueInvoiceAsync(Fin, advance.Id, new InvoiceInput { InvoiceNo = $"INV-{Today.Year}-{p.Id:0000}-1", InvoiceDate = Today });
        await wf.RecordClientPaymentAsync(Fin, advance.Id, new PaymentInput { PaidOn = Today, Amount = advance.GrossAmount, Reference = "BKT-TRX-558201" });
        full = (await wf.GetProjectAsync(p.Id))!;
        await wf.RecordHyundaiPaymentAsync(Fin, p.Id, SupplierPaymentType.Advance, new PaymentInput
        {
            PaidOn = Today, Amount = wf.HyundaiAdvanceAmount(full), Reference = "SWIFT-HD-77120", Proof = Pdf("SWIFT advance.pdf", "SWIFT confirmation")
        });
        await wf.AdvanceProductionAsync(Prod, p.Id, "Hyundai confirmed production slot");
    }

    public static FileUpload Pdf(string fileName, string title, params string[] lines)
    {
        var bytes = PdfStub.Create(title, lines);
        return new FileUpload(fileName, "application/pdf", bytes.Length, () => new MemoryStream(bytes));
    }
}
