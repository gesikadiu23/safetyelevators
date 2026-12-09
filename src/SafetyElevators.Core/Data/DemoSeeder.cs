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
    /// <summary>Demo staff. Several people hold more than one role (spec 0.2.2); roles nobody holds stay visible as gaps in the
    /// CEO panel. One registration is left waiting for CEO approval.</summary>
    public static readonly (string Name, string Phone, Role[] Roles)[] DemoUsers =
    [
        ("Gentian Basha", "+355 69 400 0001", [Role.Ceo]),
        ("Mira Leka", "+355 69 400 0002", [Role.SalesManager]),
        ("Arben Hoxha", "+355 69 400 0003", [Role.SalesAgent]),
        ("Elira Shehu", "+355 69 400 0004", [Role.SalesAgent]),
        ("Dritan Kola", "+355 69 400 0005", [Role.QuotationSpecialist]),
        ("Klevis Marku", "+355 69 400 0006", [Role.TechnicalManager, Role.SiteEngineer]),
        ("Ana Dervishi", "+355 69 400 0007", [Role.LegalSpecialist]),
        ("Besa Gjoni", "+355 69 400 0008", [Role.FinanceSpecialist]),
        ("Ilir Prifti", "+355 69 400 0009", [Role.SupplyChainSpecialist, Role.SparePartsManager]),
    ];

    public const string PendingDemoUser = "Erjon Malaj";

    public static string DemoEmail(string name) => $"{name.ToLowerInvariant().Replace(' ', '.')}@safety-elevators.example";

    private Dictionary<string, int> _ids = [];
    private int Id(string name) => _ids[name];
    private int Sales1 => Id("Arben Hoxha");
    private int Sales2 => Id("Elira Shehu");
    private int Qs => Id("Dritan Kola");
    private int Ceo => Id("Gentian Basha");
    private int Legal => Id("Ana Dervishi");
    private int Eng => Id("Klevis Marku");
    private int Fin => Id("Besa Gjoni");
    private int Prod => Id("Ilir Prifti");
    private DateOnly Today => wf.Today;

    /// <summary>Creates the demo staff (active, roles assigned, no password — they sign in through the demo buttons).</summary>
    public async Task SeedUsersAsync()
    {
        await using var db = await dbf.CreateDbContextAsync();
        if (!await db.Users.AnyAsync())
        {
            var now = DateTime.UtcNow;
            db.Users.AddRange(DemoUsers.Select(u => new AppUser
            {
                Name = u.Name, Email = DemoEmail(u.Name), NormalizedEmail = AccountService.NormalizeEmail(DemoEmail(u.Name)), Phone = u.Phone,
                Status = UserStatus.Active, RegisteredAt = now, ApprovedAt = now,
                Roles = u.Roles.Select(r => new UserRole { Role = r, AssignedAt = now, IsDefaultAssignee = r == Role.Ceo }).ToList()
            }));
            db.Users.Add(new AppUser
            {
                Name = PendingDemoUser, Email = DemoEmail(PendingDemoUser), NormalizedEmail = AccountService.NormalizeEmail(DemoEmail(PendingDemoUser)),
                Phone = "+355 69 400 0010", Status = UserStatus.PendingApproval, RegisteredAt = now
            });
            await db.SaveChangesAsync();
            db.Notifications.Add(new Notification
            {
                Role = Role.Ceo, CreatedAt = now, IsAlert = true, Link = "/admin",
                Title = "NEW USER REGISTRATION — APPROVAL REQUIRED",
                Body = $"{PendingDemoUser} <{DemoEmail(PendingDemoUser)}> registered and is waiting for approval, roles and access."
            });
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
        var p2Full = (await wf.LoadProjectAsync(p2.Id))!;
        await wf.AddDeviationAsync(Qs, p2.Id, new DeviationInput
        {
            ElevatorId = p2Full.Elevators[0].Id, Subject = "Shaft size", CustomerRequirement = "Shaft 1800 × 1800 mm",
            HyundaiProposedSolution = "Hyundai requires minimum 1850 × 1900 mm", Difference = "+50 mm width, +100 mm depth", RequiresCustomerApproval = true
        });
        foreach (var el in p2Full.Elevators) await wf.RequestDrawingAsync(Qs, p2.Id, el.Id, "Preliminary layout drawing");

        // 3 — Quotation waiting for the CEO's price approval.
        var p3 = await Project(port, Sales1, "Port View Hotel", "Durrës", 3, ProjectPhase.Tender);
        await wf.SubmitForQuotationAsync(Sales1, p3.Id, WorkingDays.Add(Today, 5));
        await wf.RegisterWithHyundaiAsync(Qs, p3.Id, new HyundaiRegistrationInput { Reference = "HDEL-Q-26-11902", SubmissionDate = Today, ExpectedResponseDate = Today.AddDays(7) });
        await Price(p3.Id);
        await wf.GenerateQuotationAsync(Qs, p3.Id, new QuotationTermsInput());

        // 4 — Won, technically verified, contract signed, client advance collected, Hyundai advance approved by the CEO and paid → production.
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

    /// <summary>Records Hyundai and landed costs as the Quotation Specialist (the margin is the CEO's decision).</summary>
    public async Task Price(int projectId)
    {
        var p = (await wf.LoadProjectAsync(projectId))!;
        var sheets = p.Elevators.ToDictionary(e => e.Id, e => new PriceSheet
        {
            HyundaiPrice = e.Type == ElevatorType.Hospital ? 36000m : 28000m, Freight = 1800m, Customs = 1200m, LocalTransport = 400m,
            Installation = 4000m, TestingCertification = 600m, OtherDirectCosts = 0m, AllocatedOperatingCost = 0m, Contingency = 0m
        });
        await wf.SavePricingAsync(Qs, projectId, sheets);
    }

    public async Task<Quotation> QuoteAndRelease(Project p, decimal margin)
    {
        await wf.SubmitForQuotationAsync(p.SalesAgentId, p.Id, WorkingDays.Add(Today, 5));
        await wf.RegisterWithHyundaiAsync(Qs, p.Id, new HyundaiRegistrationInput
        {
            Reference = $"HDEL-Q-26-{10000 + p.Id * 37}", SubmissionDate = Today, ExpectedResponseDate = Today.AddDays(7)
        });
        var full = (await wf.LoadProjectAsync(p.Id))!;
        foreach (var el in full.Elevators)
        {
            await wf.RequestDrawingAsync(Qs, p.Id, el.Id, null);
            var d = (await wf.LoadProjectAsync(p.Id))!.Drawings.Single(x => x.ElevatorId == el.Id && x.Status == DrawingStatus.Requested);
            await wf.AdvanceDrawingAsync(Qs, d.Id, Pdf($"{el.Number}_Rev00.pdf", $"{el.Number} layout drawing Rev.00", "Hyundai preliminary layout"));
            await wf.AdvanceDrawingAsync(Qs, d.Id);
            await wf.AdvanceDrawingAsync(Qs, d.Id);
        }
        await Price(p.Id);
        var q = await wf.GenerateQuotationAsync(Qs, p.Id, new QuotationTermsInput());
        if (q.Status == QuotationStatus.PendingApproval)
        {
            // The CEO approves every price; a margin other than the default is a MODIFY decision.
            var approval = (await wf.LoadProjectAsync(p.Id))!.Approvals.Single(a => a.Status == ApprovalStatus.Pending);
            if (margin == wf.Settings.DefaultMarginPct) await wf.DecideAsync(Ceo, approval.Id, ApprovalDecision.Approve, "OK");
            else await wf.DecideAsync(Ceo, approval.Id, ApprovalDecision.Modify, $"Margin {margin:0.##}%", margin);
            q = (await wf.LoadProjectAsync(p.Id))!.Quotations.Single(x => x.Id == q.Id);
        }
        await wf.ReleaseQuotationAsync(Qs, q.Id);
        return q;
    }

    public async Task<Quotation> QuoteAndSend(Project p, decimal margin)
    {
        var q = await QuoteAndRelease(p, margin);
        await wf.MarkQuotationSentAsync(p.SalesAgentId, q.Id, new QuotationSentInput { Recipient = "client@example.com", SentOn = Today, Method = SendMethod.Email });
        return q;
    }

    public async Task RunToProduction(Project p, Quotation q)
    {
        await wf.MarkWonAsync(p.SalesAgentId, p.Id, new WonInput
        {
            FinalAgreedValue = q.TotalSellingPrice, FinalQuotationId = q.Id, PaymentTerms = "30% advance, 40% before shipment, 20% delivery, 10% installation",
            ExpectedContractDate = Today.AddDays(7), ExpectedDelivery = Today.AddDays(120),
            WrittenConfirmation = Pdf("Client confirmation.pdf", "Written confirmation", $"We confirm quotation {q.Number}")
        });

        // Phase 4 — the Technical Manager confirms from the existing documentation (no site visit needed).
        await wf.DecideTechnicalVerificationAsync(Eng, p.Id, new TechnicalVerificationInput
        {
            Decision = TechnicalDecision.TechnicallyConfirmed, SpecificationsConfirmed = true, Comments = "Configuration matches the accepted quotation."
        });
        var full = (await wf.LoadProjectAsync(p.Id))!;

        // Phase 5
        await wf.UploadContractDraftAsync(Legal, p.Id, Pdf("Contract draft V01.pdf", "Contract Draft V01"), null);
        full = (await wf.LoadProjectAsync(p.Id))!;
        await wf.SendContractVersionAsync(Legal, full.Contract!.Versions.Single().Id, "legal@example.com", "Draft contract for your review.");
        await wf.RecordContractCommentAsync(Legal, p.Id, new ContractCommentInput
        {
            Category = ContractCommentCategory.Standard, Accept = true, Clause = "Clause 2 — Notices", ClientRequest = "Change contact person to the COO"
        });
        await wf.MarkContractAgreedAsync(Legal, p.Id, Pdf("Final contract V02.pdf", "Final Contract V02"), null);
        await wf.MarkContractSignedAsync(Legal, p.Id, new SignContractInput
        {
            ContractNumber = $"SE-CTR-{Today.Year}-{p.Id:000}", ContractDate = Today, EffectiveDate = Today,
            SignedContract = Pdf("Signed contract.pdf", "Signed contract")
        });

        // Phase 6 — the client's advance falls due at signing (the invoice is optional); the Hyundai advance is reviewed by Finance,
        // approved by the CEO and paid, which activates production (Phase 7).
        full = (await wf.LoadProjectAsync(p.Id))!;
        var advance = full.Instalments.First(i => i.IsAdvance);
        await wf.IssueInvoiceAsync(Fin, advance.Id, new InvoiceInput { InvoiceNo = $"INV-{Today.Year}-{p.Id:0000}-1", InvoiceDate = Today });
        await wf.RecordClientPaymentAsync(Fin, advance.Id, new PaymentInput { PaidOn = Today, Amount = advance.GrossAmount, Reference = "BKT-TRX-558201" });
        await wf.RequestSupplierPaymentApprovalAsync(Fin, p.Id, SupplierPaymentType.Advance, "Hyundai confirmed the production slot.");
        full = (await wf.LoadProjectAsync(p.Id))!;
        var approval = full.Approvals.Single(a => a.Type == ApprovalType.SupplierPayment && a.Status == ApprovalStatus.Pending);
        await wf.DecideAsync(Ceo, approval.Id, ApprovalDecision.Approve, "Client advance received — approved.");
        await wf.RecordHyundaiPaymentAsync(Fin, p.Id, SupplierPaymentType.Advance, new PaymentInput
        {
            PaidOn = Today, Amount = approval.RequestedValue, Reference = "SWIFT-HD-77120", Proof = Pdf("SWIFT advance.pdf", "SWIFT confirmation")
        });
        await wf.AdvanceProductionAsync(Prod, p.Id, "Hyundai confirmed production slot");
    }

    public static FileUpload Pdf(string fileName, string title, params string[] lines)
    {
        var bytes = PdfStub.Create(title, lines);
        return new FileUpload(fileName, "application/pdf", bytes.Length, () => new MemoryStream(bytes));
    }
}
