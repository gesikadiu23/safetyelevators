using SafetyElevators.Core.Data;
using SafetyElevators.Core.Domain;
using SafetyElevators.Core.Services;

namespace SafetyElevators.Tests;

public class RegistrationAndQuotationTests
{
    [Fact]
    public async Task Cannot_submit_for_quotation_while_critical_information_is_missing()
    {
        using var h = await new TestHost().WithUsersAsync();
        var c = await h.NewCustomerAsync();
        var p = await h.Seeder.Project(c, h.Sales, "Half done", "Tirana", 3, ProjectPhase.Design, uploadDocs: false, createElevators: 2);
        Assert.Equal(ProjectStatus.Draft, (await h.ReloadAsync(p.Id)).Status);

        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(5)));
        Assert.Contains(ex.Errors, e => e.Contains("2 of 3"));
        Assert.Contains(ex.Errors, e => e.Contains("uploaded document"));
    }

    [Fact]
    public async Task Project_becomes_ready_when_complete_and_submit_routes_to_quotation()
    {
        using var h = await new TestHost().WithUsersAsync();
        var p = await h.ReadyProjectAsync();
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.ReadyForQuotation, p.Status);

        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.SubmitForQuotationAsync(h.OtherSales, p.Id, h.Wf.Today.AddDays(5)));
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(5));

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.QuotationRequested, p.Status);
        Assert.Contains(p.Tasks, t => t.Type == TaskType.CompleteProjectRegistration && t.Status == WorkTaskStatus.Completed);
        var qsTask = h.OpenTask(p, TaskType.PrepareQuotation);
        Assert.Equal(Role.QuotationSpecialist, qsTask.AssignedRole);
        Assert.Contains("No. of Elevators: 2", qsTask.Description);

        // Data is locked once submitted.
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.SaveElevatorAsync(h.Sales, p.Id, p.Elevators[0]));
    }

    [Fact]
    public async Task Additional_information_request_goes_to_sales_and_back_with_history()
    {
        using var h = await new TestHost().WithUsersAsync();
        var p = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(5));
        await h.Wf.RequestAdditionalInfoAsync(h.U[Role.QuotationSpecialist], p.Id, "Pit depth for EL-02 and the BOQ");

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.AdditionalInfoRequested, p.Status);
        var salesTask = h.OpenTask(p, TaskType.ProvideAdditionalInformation);
        Assert.Contains("Pit depth", salesTask.Description);

        await h.Wf.ProvideAdditionalInfoAsync(h.Sales, p.InfoRequests.Single().Id, "Pit is 1400 mm; BOQ uploaded");
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.QuotationRequested, p.Status);
        Assert.Single(p.Tasks, t => t.Type == TaskType.PrepareQuotation && t.IsOpen);
        Assert.Equal("Pit is 1400 mm; BOQ uploaded", p.InfoRequests.Single().ResponseText);
    }

    [Fact]
    public async Task Deviation_keeps_the_original_requirement_and_needs_customer_decision_before_quoting()
    {
        using var h = await new TestHost().WithUsersAsync();
        var qs = h.U[Role.QuotationSpecialist];
        var p = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(5));
        await h.Wf.RegisterWithHyundaiAsync(qs, p.Id, new HyundaiRegistrationInput { Reference = "HD-1", SubmissionDate = h.Wf.Today, ExpectedResponseDate = h.Wf.Today.AddDays(5) });
        p = await h.ReloadAsync(p.Id);
        var dev = await h.Wf.AddDeviationAsync(qs, p.Id, new DeviationInput
        {
            ElevatorId = p.Elevators[0].Id, Subject = "Shaft", CustomerRequirement = "1800 × 1800", HyundaiProposedSolution = "min 1850 × 1900",
            Difference = "+50/+100 mm", RequiresCustomerApproval = true
        });
        await h.Seeder.Price(p.Id, 25);
        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput()));
        Assert.Contains(ex.Errors, e => e.Contains("Customer decision pending"));

        await h.Wf.RecordCustomerDecisionAsync(h.Sales, dev.Id, CustomerDecision.Approved, "OK by phone, confirmed by email");
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(1800, p.Elevators[0].ShaftWidthMm); // original data untouched
        Assert.Equal(DeviationStatus.Resolved, p.Deviations.Single().Status);
        var q = await h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput());
        Assert.Equal($"SE-{p.Code}-R00", q.Number);
        Assert.Equal(QuotationStatus.Approved, q.Status);
    }

    [Fact]
    public async Task Low_margin_quotation_waits_for_approval_and_cannot_be_released_before()
    {
        using var h = await new TestHost().WithUsersAsync();
        var qs = h.U[Role.QuotationSpecialist];
        var p = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(5));
        await h.Wf.RegisterWithHyundaiAsync(qs, p.Id, new HyundaiRegistrationInput { Reference = "HD-2", SubmissionDate = h.Wf.Today, ExpectedResponseDate = h.Wf.Today.AddDays(5) });
        await h.Seeder.Price(p.Id, 18);
        var q = await h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput());
        Assert.Equal(QuotationStatus.PendingApproval, q.Status);
        Assert.Equal(Role.Ceo, q.RequiredApprover);
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.ReleaseQuotationAsync(qs, q.Id));

        var approval = (await h.ReloadAsync(p.Id)).Approvals.Single();
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.DecideAsync(h.U[Role.CommercialManager], approval.Id, ApprovalDecision.Approve, null));
        await h.Wf.DecideAsync(h.U[Role.Ceo], approval.Id, ApprovalDecision.Modify, "Not below 20%", 20m);

        p = await h.ReloadAsync(p.Id);
        var approved = p.Quotations.Single();
        Assert.Equal(QuotationStatus.Approved, approved.Status);
        Assert.Equal(20m, approved.MarginPct);
        await h.Wf.ReleaseQuotationAsync(qs, q.Id);
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.QuotationReady, p.Status);
        Assert.Equal(TaskType.SendQuotationToClient, h.OpenTask(p, TaskType.SendQuotationToClient).Type);
    }
}

public class ClientDecisionTests
{
    private static async Task<(TestHost h, Project p, Quotation q)> SentAsync(decimal margin = 25)
    {
        var h = await new TestHost().WithUsersAsync();
        var p = await h.ReadyProjectAsync();
        var q = await h.Seeder.QuoteAndSend(p, margin);
        return (h, await h.ReloadAsync(p.Id), q);
    }

    [Fact]
    public async Task Sending_creates_follow_up_in_3_working_days_that_cannot_close_without_outcome()
    {
        var (h, p, _) = await SentAsync();
        using var _h = h;
        Assert.Equal(ProjectStatus.QuotationSent, p.Status);
        var fu = h.OpenTask(p, TaskType.FollowUpClient);
        Assert.Equal(new DateOnly(2026, 12, 7), fu.DueDate); // Wed + 3 working days = Mon
        Assert.Single(p.Messages);

        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RecordFollowUpAsync(h.Sales, fu.Id, new FollowUpInput()));
        await h.Wf.RecordFollowUpAsync(h.Sales, fu.Id, new FollowUpInput { Outcome = FollowUpOutcome.NoResponse });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.AwaitingClientFeedback, p.Status);
        Assert.Single(p.Tasks, t => t.Type == TaskType.FollowUpClient && t.IsOpen);
    }

    [Fact]
    public async Task Counteroffer_below_20_percent_goes_to_CEO_then_revision_R01_without_second_approval()
    {
        var (h, p, q) = await SentAsync();
        using var _h = h;
        var fu = h.OpenTask(p, TaskType.FollowUpClient);
        var target = Math.Round(q.TotalCost / 0.82m, 0); // ≈ 18% margin
        await h.Wf.RecordFollowUpAsync(h.Sales, fu.Id, new FollowUpInput { Outcome = FollowUpOutcome.Counteroffer, CounterofferPrice = target, Notes = "Client asks for a discount" });

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.CommercialNegotiation, p.Status);
        var approval = p.Approvals.Single(a => a.Type == ApprovalType.Counteroffer);
        Assert.Equal(Role.Ceo, approval.RequiredRole);

        await h.Wf.DecideAsync(h.U[Role.Ceo], approval.Id, ApprovalDecision.Approve, "Strategic client");
        p = await h.ReloadAsync(p.Id);
        h.OpenTask(p, TaskType.ReviseQuotation);

        // QS applies the target price uniformly and generates R01 — the CEO already approved this margin.
        var qs = h.U[Role.QuotationSpecialist];
        var margin = PriceCalculator.MarginForTarget(q.TotalCost, target);
        await h.Seeder.Price(p.Id, margin);
        var r1 = await h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput());
        Assert.Equal(1, r1.Revision);
        Assert.Equal(QuotationStatus.Approved, r1.Status);
        await h.Wf.ReleaseQuotationAsync(qs, r1.Id);
        await h.Wf.SendQuotationToClientAsync(h.Sales, r1.Id, "client@example.com", "Revised offer");

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.QuotationSent, p.Status);
        Assert.Equal(2, p.Quotations.Count); // R00 retained
        Assert.Equal(QuotationStatus.Superseded, p.Quotations.Single(x => x.Revision == 0).Status);
    }

    [Fact]
    public async Task Lost_requires_the_form_and_postponed_creates_a_recontact_task()
    {
        var (h, p, q) = await SentAsync();
        using var _h = h;
        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.MarkLostAsync(h.Sales, p.Id, new LostInput()));
        Assert.Contains(ex.Errors, e => e.Contains("Primary loss reason"));
        Assert.Contains(ex.Errors, e => e.Contains("Reason stated directly by client"));

        await h.Wf.MarkLostAsync(h.Sales, p.Id, new LostInput
        {
            PrimaryReason = LossReason.ProjectPostponed, WinningCompetitor = Competitor.Unknown, ReasonStatedByClient = true,
            InformationSource = InformationSource.Client, Comments = "Permit delayed", RecontactDate = new DateOnly(2027, 3, 15)
        });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.ClosedLost, p.Status);
        var recontact = h.OpenTask(p, TaskType.RecontactClient);
        Assert.Equal(new DateOnly(2027, 3, 15), recontact.DueDate);
        Assert.DoesNotContain(p.Tasks, t => t.IsOpen && t.Type != TaskType.RecontactClient);
    }

    [Fact]
    public async Task Loss_report_separates_confirmed_from_assumed_reasons()
    {
        var (h, p, _) = await SentAsync();
        using var _h = h;
        await h.Wf.MarkLostAsync(h.Sales, p.Id, new LostInput
        {
            PrimaryReason = LossReason.Price, WinningCompetitor = Competitor.KONE, WinningPrice = 50000, ReasonStatedByClient = false,
            InformationSource = InformationSource.MarketInformation, Comments = "Rumour"
        });
        var report = await h.Reports.LossesAsync();
        var price = report.ByReason.Single(r => r.Label == "Price");
        Assert.Equal(0, price.Confirmed);
        Assert.Equal(1, price.Assumed);
        Assert.NotNull(report.Rows.Single().DiffPct);
    }

    [Fact]
    public async Task Won_requires_mandatory_data_and_opens_legal_and_engineering()
    {
        var (h, p, q) = await SentAsync();
        using var _h = h;
        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput { WrittenConfirmationAttached = true }));
        Assert.Contains(ex.Errors, e => e.Contains("Attach the written confirmation"));

        await h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput
        {
            FinalAgreedValue = q.TotalSellingPrice, FinalQuotationId = q.Id, PaymentTerms = "30/40/20/10", ExpectedContractDate = h.Wf.Today.AddDays(5),
            ExpectedDelivery = h.Wf.Today.AddDays(100), WrittenConfirmationAttached = false
        });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.CommercialWon, p.Status);
        Assert.Equal(ContractStatus.Drafting, p.ContractStatus);
        Assert.Equal(TechnicalStatus.SiteVerification, p.TechnicalStatus);
        Assert.Equal(Role.Legal, h.OpenTask(p, TaskType.PrepareContractDraft).AssignedRole);
        Assert.Equal(Role.Engineer, h.OpenTask(p, TaskType.SiteMeasurementVerification).AssignedRole);
        Assert.Equal(q.TotalSellingPrice, p.Contract!.CurrentTerms!.ContractValue);
        Assert.Equal(q.Lines.Sum(l => l.Price.HyundaiPrice), p.HyundaiPoValue);
    }
}

public class ExecutionTests
{
    [Fact]
    public async Task Full_flow_from_registration_to_installation_respects_every_gate()
    {
        using var h = await new TestHost().WithUsersAsync();
        int Fin = h.U[Role.Finance], Prod = h.U[Role.Production], Legal = h.U[Role.Legal], Eng = h.U[Role.Engineer];
        var p = await h.ReadyProjectAsync(3);
        var q = await h.Seeder.QuoteAndSend(p, 26); // 26 % gives a value with cents, so instalment rounding is exercised
        await h.Seeder.RunToProduction(p, q);

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(TechnicalStatus.TechnicallyVerified, p.TechnicalStatus);
        Assert.Equal(ContractStatus.Signed, p.ContractStatus);
        Assert.Equal(FinanceStatus.HyundaiAdvancePaid, p.FinanceStatus);
        Assert.Equal(ProductionStatus.InProduction, p.ProductionStatus);
        Assert.Equal(p.ProductionStartDate!.Value.AddDays(60), p.ExpectedProductionCompletion);
        Assert.Equal(4, p.Instalments.Count);
        Assert.Equal(p.Contract!.FinalValue, p.Instalments.Sum(i => i.NetAmount));
        Assert.Equal(p.Contract.VatAmount, p.Instalments.Sum(i => i.VatAmount));
        Assert.Equal(WorkflowService.Ledger(p).ContractValueGross, p.Instalments.Sum(i => i.GrossAmount));

        // Factory release blocked before the balance (Gate #2).
        await h.Wf.AdvanceProductionAsync(Prod, p.Id, "near completion");
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProductionStatus.BalancePaymentRequested, p.ProductionStatus);
        var balanceTask = h.OpenTask(p, TaskType.PayHyundaiBalance);
        Assert.Contains("Balance:", balanceTask.Description);
        Assert.Single(p.Tasks, t => t.Type == TaskType.IssueClientInvoice && t.IsOpen); // 40% before shipment triggered
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.AdvanceProductionAsync(Prod, p.Id, null));

        var ledger = WorkflowService.Ledger(p);
        await h.Wf.RecordHyundaiPaymentAsync(Fin, p.Id, SupplierPaymentType.Balance, new PaymentInput
        {
            PaidOn = h.Wf.Today, Amount = ledger.HyundaiOutstanding, Reference = "SWIFT-2", Proof = DemoSeeder.Pdf("swift.pdf", "SWIFT")
        });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(FinanceStatus.HyundaiFullyPaid, p.FinanceStatus);
        Assert.Equal(0, WorkflowService.Ledger(p).HyundaiOutstanding);

        await h.Wf.AdvanceProductionAsync(Prod, p.Id, "released");
        await h.Wf.AdvanceProductionAsync(Prod, p.Id, "shipped");
        await h.Wf.AdvanceProductionAsync(Prod, p.Id, "delivered");
        await h.Wf.AdvanceProductionAsync(Prod, p.Id, "installed");
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProductionStatus.Installed, p.ProductionStatus);
        Assert.All(p.Instalments.Skip(1), i => Assert.Equal(InstalmentState.AwaitingInvoice, i.State));
        Assert.Equal(3, p.Tasks.Count(t => t.Type == TaskType.IssueClientInvoice && t.IsOpen));
    }

    [Fact]
    public async Task Hyundai_advance_waits_for_client_advance_and_technical_verification()
    {
        using var h = await new TestHost().WithUsersAsync();
        int Fin = h.U[Role.Finance], Legal = h.U[Role.Legal];
        var p = await h.ReadyProjectAsync(1);
        var q = await h.Seeder.QuoteAndSend(p, 25);
        await h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput
        {
            FinalAgreedValue = q.TotalSellingPrice, FinalQuotationId = q.Id, PaymentTerms = "30/70", ExpectedContractDate = h.Wf.Today,
            ExpectedDelivery = h.Wf.Today.AddDays(90), WrittenConfirmationAttached = false
        });
        // Legal runs ahead of the engineer.
        await h.Wf.UploadContractDraftAsync(Legal, p.Id, DemoSeeder.Pdf("d.pdf", "draft"), null);
        p = await h.ReloadAsync(p.Id);
        await h.Wf.SendContractVersionAsync(Legal, p.Contract!.Versions.Single().Id, "c@example.com", "draft");
        await h.Wf.MarkContractAgreedAsync(Legal, p.Id, DemoSeeder.Pdf("f.pdf", "final"), null);
        await h.Wf.MarkContractSignedAsync(Legal, p.Id, new SignContractInput
        {
            ContractNumber = "C-1", ContractDate = h.Wf.Today, EffectiveDate = h.Wf.Today, SignedContract = DemoSeeder.Pdf("s.pdf", "signed"),
            Schedule = [new() { Name = "Advance", Percent = 30, Trigger = InstalmentTrigger.ContractSigning }, new() { Name = "Balance", Percent = 70, Trigger = InstalmentTrigger.Delivery }]
        });

        p = await h.ReloadAsync(p.Id);
        var adv = p.Instalments.First();
        // No Hyundai payment possible before the client pays (Gate #1).
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RecordHyundaiPaymentAsync(Fin, p.Id, SupplierPaymentType.Advance,
            new PaymentInput { PaidOn = h.Wf.Today, Amount = 1, Reference = "x", Proof = DemoSeeder.Pdf("x.pdf", "x") }));

        await h.Wf.IssueInvoiceAsync(Fin, adv.Id, new InvoiceInput { InvoiceNo = "INV-1", InvoiceDate = h.Wf.Today });
        await h.Wf.RecordClientPaymentAsync(Fin, adv.Id, new PaymentInput { PaidOn = h.Wf.Today, Amount = 1000, Reference = "partial" });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(CollectionStatus.PartiallyPaid, WorkflowService.Collection(p.Instalments.First(), h.Wf.Today, 7));
        await h.Wf.RecordClientPaymentAsync(Fin, adv.Id, new PaymentInput { PaidOn = h.Wf.Today, Amount = p.Instalments.First().Outstanding, Reference = "rest" });

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(FinanceStatus.ClientAdvanceConfirmed, p.FinanceStatus);
        Assert.DoesNotContain(p.Tasks, t => t.Type == TaskType.PayHyundaiAdvance); // still waiting for the technical gate

        var eng = h.U[Role.Engineer];
        var el = p.Elevators.Single();
        await h.Wf.RecordSiteMeasurementAsync(eng, el.Id, new SiteMeasurementInput { ShaftWidthMm = 1800, ShaftDepthMm = 1800, PitDepthMm = 1400, OverheadMm = 3800, TravelHeightMm = 24500 });
        await h.Wf.ApproveFinalDrawingAsync(eng, p.Drawings.Single(d => d.ElevatorId == el.Id).Id);
        await h.Wf.UploadDocumentAsync(eng, p.Id, DocumentCategory.SiteMeasurementReport, DemoSeeder.Pdf("r.pdf", "report"));
        await h.Wf.MarkTechnicallyVerifiedAsync(eng, p.Id, true, null);

        p = await h.ReloadAsync(p.Id);
        var task = h.OpenTask(p, TaskType.PayHyundaiAdvance);
        Assert.Contains("Advance: 30%", task.Description);
    }

    [Fact]
    public async Task Technical_deviation_with_price_impact_blocks_verification_until_approved()
    {
        using var h = await new TestHost().WithUsersAsync();
        var eng = h.U[Role.Engineer];
        var p = await h.ReadyProjectAsync(1);
        var q = await h.Seeder.QuoteAndSend(p, 25);
        await h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput
        {
            FinalAgreedValue = q.TotalSellingPrice, FinalQuotationId = q.Id, PaymentTerms = "x", ExpectedContractDate = h.Wf.Today,
            ExpectedDelivery = h.Wf.Today.AddDays(90), WrittenConfirmationAttached = false
        });
        p = await h.ReloadAsync(p.Id);
        var el = p.Elevators.Single();
        var dev = await h.Wf.AddDeviationAsync(eng, p.Id, new DeviationInput
        {
            ElevatorId = el.Id, Subject = "Pit too shallow", CustomerRequirement = "Pit 1400", Difference = "Measured 1250 — needs reduced pit kit",
            ImpactsPrice = true, NeedsQuotationSpecialist = true
        });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(TechnicalStatus.TechnicalDeviation, p.TechnicalStatus);
        h.OpenTask(p, TaskType.ResolveTechnicalDeviation);

        await h.Wf.ProposeDeviationSolutionAsync(h.U[Role.QuotationSpecialist], dev.Id, "Hyundai reduced-pit kit, +€1,200");
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.ResolveDeviationAsync(eng, dev.Id, "kit ordered"));

        var approval = (await h.ReloadAsync(p.Id)).Approvals.Single(a => a.Type == ApprovalType.DeviationImpact);
        await h.Wf.DecideAsync(h.U[Role.Ceo], approval.Id, ApprovalDecision.Approve, "Absorb the cost");
        await h.Wf.ResolveDeviationAsync(eng, dev.Id, "Reduced-pit kit included");
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(TechnicalStatus.SiteVerification, p.TechnicalStatus);
    }

    [Fact]
    public async Task Legal_cannot_change_locked_terms_but_approved_change_creates_a_new_version()
    {
        using var h = await new TestHost().WithUsersAsync();
        int Legal = h.U[Role.Legal], Ceo = h.U[Role.Ceo];
        var p = await h.ReadyProjectAsync(1);
        var q = await h.Seeder.QuoteAndSend(p, 25);
        await h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput
        {
            FinalAgreedValue = 50000, FinalQuotationId = q.Id, PaymentTerms = "30/70", ExpectedContractDate = h.Wf.Today,
            ExpectedDelivery = h.Wf.Today.AddDays(90), WrittenConfirmationAttached = false
        });
        await h.Wf.UploadContractDraftAsync(Legal, p.Id, DemoSeeder.Pdf("d.pdf", "draft"), null);
        p = await h.ReloadAsync(p.Id);
        await h.Wf.SendContractVersionAsync(Legal, p.Contract!.Versions.Single().Id, "c@example.com", "draft");

        // C — material request goes to the CEO; contract cannot be agreed meanwhile.
        await h.Wf.RecordContractCommentAsync(Legal, p.Id, new ContractCommentInput
        {
            Category = ContractCommentCategory.Material, Clause = "Liquidated damages", ClientRequest = "0.5%/day, max 10%",
            StandardPosition = "0.1%/day, max 5%", LegalRecommendation = "Accept with modification", Risk = "High"
        });
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.MarkContractAgreedAsync(Legal, p.Id, DemoSeeder.Pdf("f.pdf", "f"), null));
        p = await h.ReloadAsync(p.Id);
        await h.Wf.DecideAsync(Ceo, p.Approvals.Single(a => a.Type == ApprovalType.ContractClause).Id, ApprovalDecision.Modify, "0.25%/day, max 7.5%");

        // Commercial terms change: Legal requests, CEO approves → version 2.
        await h.Wf.RequestCommercialTermsChangeAsync(Legal, p.Id, new TermsChangeInput { NewContractValue = 48000, Reason = "Client asks 4% discount for early signature" });
        p = await h.ReloadAsync(p.Id);
        await h.Wf.DecideAsync(Ceo, p.Approvals.Single(a => a.Type == ApprovalType.CommercialTermsChange).Id, ApprovalDecision.Approve, null);
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(2, p.Contract!.CurrentTerms!.Version);

        await h.Wf.MarkContractAgreedAsync(Legal, p.Id, DemoSeeder.Pdf("f.pdf", "final"), null);
        await h.Wf.MarkContractSignedAsync(Legal, p.Id, new SignContractInput
        {
            ContractNumber = "C-9", ContractDate = h.Wf.Today, EffectiveDate = h.Wf.Today, SignedContract = DemoSeeder.Pdf("s.pdf", "signed")
        });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(48000m, p.Contract!.FinalValue);
        Assert.Equal(9600m, p.Contract.VatAmount);
    }

    [Fact]
    public async Task Overdue_payment_alerts_finance_then_escalates_to_the_ceo()
    {
        using var h = await new TestHost().WithUsersAsync();
        await h.Seeder.SeedAsync();
        var hospital = (await h.Wf.ListProjectsAsync("Hospital")).Single();
        var p = await h.ReloadAsync(hospital.Id);
        var fin = h.U[Role.Finance];
        // Invoice the "before shipment" instalment by requesting the balance, then let it go overdue.
        await h.Wf.AdvanceProductionAsync(h.U[Role.Production], p.Id, null);
        p = await h.ReloadAsync(p.Id);
        var inst = p.Instalments.Single(i => i.State == InstalmentState.AwaitingInvoice);
        await h.Wf.IssueInvoiceAsync(fin, inst.Id, new InvoiceInput { InvoiceNo = "INV-T-2", InvoiceDate = h.Wf.Today, DueDate = h.Wf.Today.AddDays(5) });

        h.Clock.AdvanceDays(6);
        await h.Wf.RunAlertsAsync();
        var finUser = (await h.Wf.GetUserAsync(fin))!;
        Assert.Contains(await h.Wf.GetNotificationsAsync(finUser), n => n.N.Title == "Client payment OVERDUE");

        h.Clock.AdvanceDays(15);
        await h.Wf.RunAlertsAsync();
        var ceo = (await h.Wf.GetUserAsync(h.U[Role.Ceo]))!;
        Assert.Contains(await h.Wf.GetNotificationsAsync(ceo), n => n.N.Title.StartsWith("Escalation"));
    }
}
