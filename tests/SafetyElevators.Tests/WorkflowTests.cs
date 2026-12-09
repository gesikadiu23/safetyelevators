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
        await h.Seeder.Price(p.Id);
        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput()));
        Assert.Contains(ex.Errors, e => e.Contains("Customer decision pending"));

        await h.Wf.RecordCustomerDecisionAsync(h.Sales, dev.Id, CustomerDecision.Approved, "OK by phone, confirmed by email");
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(1800, p.Elevators[0].ShaftWidthMm); // original data untouched
        Assert.Equal(DeviationStatus.Resolved, p.Deviations.Single().Status);
        var q = await h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput());
        Assert.Equal($"SE-{p.Code}-R00", q.Number);
        Assert.Equal(QuotationStatus.PendingApproval, q.Status);   // the CEO approves every price
    }

    [Fact]
    public async Task Every_quotation_waits_for_ceo_price_approval_and_the_qs_cannot_set_the_margin()
    {
        using var h = await new TestHost().WithUsersAsync();
        var qs = h.U[Role.QuotationSpecialist];
        var p = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(5));
        await h.Wf.RegisterWithHyundaiAsync(qs, p.Id, new HyundaiRegistrationInput { Reference = "HD-2", SubmissionDate = h.Wf.Today, ExpectedResponseDate = h.Wf.Today.AddDays(5) });
        await h.Seeder.Price(p.Id);
        // The Quotation Specialist records costs; a margin they type is ignored.
        var sheets = (await h.ReloadAsync(p.Id)).Elevators.ToDictionary(e => e.Id, e => { var s = e.Pricing.Clone(); s.MarginPct = 40; return s; });
        await h.Wf.SavePricingAsync(qs, p.Id, sheets);
        Assert.All((await h.ReloadAsync(p.Id)).Elevators, e => Assert.Equal(h.Wf.Settings.DefaultMarginPct, e.Pricing.MarginPct));

        var q = await h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput());
        Assert.Equal(QuotationStatus.PendingApproval, q.Status);
        Assert.Equal(Role.Ceo, q.RequiredApprover);
        Assert.Equal(25m, q.MarginPct);
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.ReleaseQuotationAsync(qs, q.Id));

        var approval = (await h.ReloadAsync(p.Id)).Approvals.Single();
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.DecideAsync(h.U[Role.SalesManager], approval.Id, ApprovalDecision.Approve, null));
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

    [Fact]
    public async Task Ceo_can_return_a_price_for_cost_revision_and_the_next_submission_needs_a_new_approval()
    {
        using var h = await new TestHost().WithUsersAsync();
        var qs = h.U[Role.QuotationSpecialist];
        var p = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(5));
        await h.Wf.RegisterWithHyundaiAsync(qs, p.Id, new HyundaiRegistrationInput { Reference = "HD-3", SubmissionDate = h.Wf.Today, ExpectedResponseDate = h.Wf.Today.AddDays(5) });
        await h.Seeder.Price(p.Id);
        var q = await h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput());
        var approval = (await h.ReloadAsync(p.Id)).Approvals.Single();
        Assert.Equal(ApprovalType.QuotationPrice, approval.Type);

        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.DecideAsync(h.U[Role.Ceo], approval.Id, ApprovalDecision.Reject, null));
        await h.Wf.DecideAsync(h.U[Role.Ceo], approval.Id, ApprovalDecision.Reject, "Freight quote is outdated");
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(QuotationStatus.ReturnedForCostRevision, p.Quotations.Single().Status);
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.ReleaseQuotationAsync(qs, q.Id));
        Assert.Contains(await h.Wf.GetNotificationsAsync(await h.UserAsync(qs)), n => n.N.Title.StartsWith("Returned for cost revision"));

        var sheets = p.Elevators.ToDictionary(e => e.Id, e => { var s = e.Pricing.Clone(); s.Freight += 300; return s; });
        await h.Wf.SavePricingAsync(qs, p.Id, sheets);
        var r1 = await h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput());
        Assert.Equal(QuotationStatus.PendingApproval, r1.Status);
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(QuotationStatus.Superseded, p.Quotations.Single(x => x.Revision == 0).Status);
        Assert.Single(p.Approvals, a => a.Status == ApprovalStatus.Pending && a.RelatedId == r1.Id);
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
    public async Task Mark_as_sent_records_recipient_date_and_method_and_follow_up_runs_from_the_date_sent()
    {
        using var h = await new TestHost().WithUsersAsync();
        var p = await h.ReadyProjectAsync(1);
        var q = await h.Seeder.QuoteAndRelease(p, 25);
        var released = h.Wf.Today;

        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.MarkQuotationSentAsync(h.Sales, q.Id, new QuotationSentInput()));
        Assert.Contains(ex.Errors, e => e.Contains("Recipient"));
        Assert.Contains(ex.Errors, e => e.Contains("Date sent"));
        Assert.Contains(ex.Errors, e => e.Contains("How it was sent"));
        ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.MarkQuotationSentAsync(h.Sales, q.Id,
            new QuotationSentInput { Recipient = "Erion Dema", SentOn = released.AddDays(1), Method = SendMethod.Courier }));
        Assert.Contains(ex.Errors, e => e.Contains("future"));

        // Recorded six days late: the follow-up deadline (date sent + 3 WD) has passed, so it is due today.
        h.Clock.AdvanceDays(6);
        await h.Wf.MarkQuotationSentAsync(h.Sales, q.Id, new QuotationSentInput { Recipient = "Erion Dema", SentOn = released, Method = SendMethod.Courier });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.QuotationSent, p.Status);
        Assert.Equal(released, DateOnly.FromDateTime(p.Quotations.Single().SentAt!.Value));
        Assert.Equal(SendMethod.Courier, p.Messages.Single().Method);
        Assert.Equal(h.Wf.Today, h.OpenTask(p, TaskType.FollowUpClient).DueDate);
    }

    [Fact]
    public async Task Every_counteroffer_goes_to_the_CEO_then_R01_is_generated_at_that_price_without_second_approval()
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

        // The system applies the approved price to R01 — the CEO already approved it on these costs.
        var qs = h.U[Role.QuotationSpecialist];
        var r1 = await h.Wf.GenerateQuotationAsync(qs, p.Id, new QuotationTermsInput());
        Assert.Equal(1, r1.Revision);
        Assert.Equal(QuotationStatus.Approved, r1.Status);
        Assert.InRange(r1.TotalSellingPrice, target - 2, target + 2);
        await h.Wf.ReleaseQuotationAsync(qs, r1.Id);
        await h.Wf.MarkQuotationSentAsync(h.Sales, r1.Id, new QuotationSentInput { Recipient = "client@example.com", SentOn = h.Wf.Today, Method = SendMethod.Email });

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
    public async Task Decision_postponed_keeps_the_project_active_and_resumes_follow_up()
    {
        var (h, p, q) = await SentAsync();
        using var _h = h;
        var fu = h.OpenTask(p, TaskType.FollowUpClient);
        await Assert.ThrowsAsync<WorkflowException>(() =>
            h.Wf.RecordFollowUpAsync(h.Sales, fu.Id, new FollowUpInput { Outcome = FollowUpOutcome.DecisionPostponed }));
        await h.Wf.RecordFollowUpAsync(h.Sales, fu.Id, new FollowUpInput
        {
            Outcome = FollowUpOutcome.DecisionPostponed, RecontactDate = h.Wf.Today.AddDays(10), Notes = "Board meeting next week"
        });

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.DecisionPostponed, p.Status);
        Assert.Null(p.LostRecord);
        Assert.Empty((await h.Reports.LossesAsync()).Rows);
        var recontact = h.OpenTask(p, TaskType.RecontactClient);
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RecordRecontactAsync(h.Sales, recontact.Id, false, null, "No news"));

        await h.Wf.RecordRecontactAsync(h.Sales, recontact.Id, true, null, "Client ready to decide");
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.AwaitingClientFeedback, p.Status);
        h.OpenTask(p, TaskType.FollowUpClient);
    }

    [Fact]
    public async Task Reopening_a_lost_project_keeps_the_lost_record_out_of_the_reports()
    {
        var (h, p, _) = await SentAsync();
        using var _h = h;
        await h.Wf.MarkLostAsync(h.Sales, p.Id, new LostInput
        {
            PrimaryReason = LossReason.ProjectPostponed, WinningCompetitor = Competitor.Unknown, ReasonStatedByClient = true,
            InformationSource = InformationSource.Client, Comments = "Investor withdrew", RecontactDate = h.Wf.Today.AddDays(30)
        });
        Assert.Single((await h.Reports.LossesAsync()).Rows);
        var recontact = h.OpenTask(await h.ReloadAsync(p.Id), TaskType.RecontactClient);
        await h.Wf.RecordRecontactAsync(h.Sales, recontact.Id, true, null, "New investor found");

        p = await h.ReloadAsync(p.Id);
        Assert.Null(p.LostRecord);
        Assert.NotNull(Assert.Single(p.LostRecords).ReopenedAt);       // kept, not deleted
        Assert.Empty((await h.Reports.LossesAsync()).Rows);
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
    public async Task Won_requires_proof_and_the_approved_price_and_opens_legal_and_technical_verification()
    {
        var (h, p, q) = await SentAsync();
        using var _h = h;
        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput()));
        Assert.Contains(ex.Errors, e => e.Contains("Documentary proof"));
        // The accepted price must be the CEO-approved price; anything else is a counteroffer.
        var wrongPrice = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput
        {
            FinalAgreedValue = q.TotalSellingPrice - 1000, FinalQuotationId = q.Id, PaymentTerms = "30/70", ExpectedContractDate = h.Wf.Today,
            ExpectedDelivery = h.Wf.Today.AddDays(90), WrittenConfirmation = DemoSeeder.Pdf("ok.pdf", "Client confirmation")
        }));
        Assert.Contains("counteroffer", wrongPrice.Message);

        await h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput
        {
            FinalAgreedValue = q.TotalSellingPrice, FinalQuotationId = q.Id, PaymentTerms = "30/40/20/10", ExpectedContractDate = h.Wf.Today.AddDays(5),
            ExpectedDelivery = h.Wf.Today.AddDays(100), WrittenConfirmation = DemoSeeder.Pdf("ok.pdf", "Client confirmation")
        });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProjectStatus.CommercialWon, p.Status);
        Assert.Equal(ContractStatus.Drafting, p.ContractStatus);
        Assert.Equal(TechnicalStatus.VerificationPending, p.TechnicalStatus);
        Assert.Equal(Role.LegalSpecialist, h.OpenTask(p, TaskType.PrepareContractDraft).AssignedRole);
        Assert.Equal(Role.TechnicalManager, h.OpenTask(p, TaskType.FinalTechnicalVerification).AssignedRole);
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
        int Fin = h.U[Role.FinanceSpecialist], Prod = h.U[Role.SupplyChainSpecialist], Legal = h.U[Role.LegalSpecialist], Eng = h.U[Role.TechnicalManager];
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
        Assert.Equal(InstalmentState.Due, p.Instalments.Single(i => i.Trigger == InstalmentTrigger.BeforeShipment).State); // 40% before shipment
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.AdvanceProductionAsync(Prod, p.Id, null));

        // Every supplier payment needs the CEO's approval; the SWIFT confirmation file is optional.
        var ledger = WorkflowService.Ledger(p);
        var balance = new PaymentInput { PaidOn = h.Wf.Today, Amount = ledger.HyundaiOutstanding, Reference = "SWIFT-2" };
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RecordHyundaiPaymentAsync(Fin, p.Id, SupplierPaymentType.Balance, balance));
        await h.Wf.RequestSupplierPaymentApprovalAsync(Fin, p.Id, SupplierPaymentType.Balance, null);
        p = await h.ReloadAsync(p.Id);
        await h.Wf.DecideAsync(h.U[Role.Ceo], p.Approvals.Single(a => a.Type == ApprovalType.SupplierPayment && a.Status == ApprovalStatus.Pending).Id,
            ApprovalDecision.Approve, null);
        await h.Wf.RecordHyundaiPaymentAsync(Fin, p.Id, SupplierPaymentType.Balance, balance);
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(FinanceStatus.HyundaiFullyPaid, p.FinanceStatus);
        Assert.Equal(0, WorkflowService.Ledger(p).HyundaiOutstanding);

        await h.Wf.AdvanceProductionAsync(Prod, p.Id, "released");
        await h.Wf.AdvanceProductionAsync(Prod, p.Id, "shipped");
        await h.Wf.AdvanceProductionAsync(Prod, p.Id, "delivered");
        await h.Wf.AdvanceProductionAsync(Prod, p.Id, "installed");
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ProductionStatus.Installed, p.ProductionStatus);
        Assert.All(p.Instalments.Skip(1), i => Assert.Equal(InstalmentState.Due, i.State));
        Assert.Equal(3, p.Tasks.Count(t => t.Type == TaskType.CollectClientPayment && t.IsOpen));
    }

    [Fact]
    public async Task Hyundai_advance_needs_ceo_approval_but_not_the_client_advance()
    {
        using var h = await new TestHost().WithUsersAsync();
        int Fin = h.U[Role.FinanceSpecialist], Legal = h.U[Role.LegalSpecialist], Ceo = h.U[Role.Ceo];
        var p = await h.WonProjectAsync(1);
        await h.Wf.UploadContractDraftAsync(Legal, p.Id, DemoSeeder.Pdf("d.pdf", "draft"), null);
        p = await h.ReloadAsync(p.Id);
        await h.Wf.SendContractVersionAsync(Legal, p.Contract!.Versions.Single().Id, "c@example.com", "draft");
        await h.ConfirmTechnicallyAsync(p.Id);
        await h.Wf.MarkContractAgreedAsync(Legal, p.Id, DemoSeeder.Pdf("f.pdf", "final"), null);
        await h.Wf.MarkContractSignedAsync(Legal, p.Id, new SignContractInput
        {
            ContractNumber = "C-1", ContractDate = h.Wf.Today, EffectiveDate = h.Wf.Today, SignedContract = DemoSeeder.Pdf("s.pdf", "signed"),
            Schedule = [new() { Name = "Advance", Percent = 30, Trigger = InstalmentTrigger.ContractSigning }, new() { Name = "Balance", Percent = 70, Trigger = InstalmentTrigger.Delivery }]
        });

        // Signed + technically verified → production activation opens at once (D2: no client-advance gate).
        p = await h.ReloadAsync(p.Id);
        Assert.Contains("Advance: 30%", h.OpenTask(p, TaskType.PayHyundaiAdvance).Description);
        // D10: the client's advance is due from the trigger + payment term, without an invoice.
        var adv = p.Instalments.First();
        Assert.Equal(InstalmentState.Due, adv.State);
        Assert.Null(adv.Invoice);
        Assert.Equal(h.Wf.Today.AddDays(adv.PaymentTermDays), adv.DueDate);

        // D3: the CEO approves every supplier payment, seeing that the client's advance is not in yet.
        var amount = h.Wf.HyundaiAdvanceAmount(p);
        var pay = new PaymentInput { PaidOn = h.Wf.Today, Amount = amount, Reference = "SWIFT-1" };
        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RecordHyundaiPaymentAsync(Fin, p.Id, SupplierPaymentType.Advance, pay));
        Assert.Contains("CEO must approve", ex.Message);
        await h.Wf.RequestSupplierPaymentApprovalAsync(Fin, p.Id, SupplierPaymentType.Advance, "Production slot confirmed");
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RequestSupplierPaymentApprovalAsync(Fin, p.Id, SupplierPaymentType.Advance, null));
        p = await h.ReloadAsync(p.Id);
        var approval = p.Approvals.Single(a => a.Type == ApprovalType.SupplierPayment);
        Assert.Equal(Role.Ceo, approval.RequiredRole);
        Assert.Equal(amount, approval.RequestedValue);
        Assert.Contains("NOT fully received", approval.Summary);
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.DecideAsync(Fin, approval.Id, ApprovalDecision.Approve, null));
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.DecideAsync(Ceo, approval.Id, ApprovalDecision.Modify, "more", amount + 1));
        await h.Wf.DecideAsync(Ceo, approval.Id, ApprovalDecision.Approve, "Approved");

        await h.Wf.RecordHyundaiPaymentAsync(Fin, p.Id, SupplierPaymentType.Advance, pay); // SWIFT file optional
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(FinanceStatus.HyundaiAdvancePaid, p.FinanceStatus);
        Assert.Equal(ProductionStatus.ProductionStarted, p.ProductionStatus);

        // The client pays later, in two parts, with no invoice recorded.
        await h.Wf.RecordClientPaymentAsync(Fin, adv.Id, new PaymentInput { PaidOn = h.Wf.Today, Amount = 1000, Reference = "partial" });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(CollectionStatus.PartiallyPaid, WorkflowService.Collection(p.Instalments.First(), h.Wf.Today, 7));
        await h.Wf.RecordClientPaymentAsync(Fin, adv.Id, new PaymentInput { PaidOn = h.Wf.Today, Amount = p.Instalments.First().Outstanding, Reference = "rest" });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(InstalmentState.Paid, p.Instalments.First().State);
        Assert.Equal(FinanceStatus.HyundaiAdvancePaid, p.FinanceStatus); // not set back
    }

    [Fact]
    public async Task Technical_deviation_with_price_impact_blocks_verification_until_approved()
    {
        using var h = await new TestHost().WithUsersAsync();
        var eng = h.U[Role.TechnicalManager];
        var p = await h.ReadyProjectAsync(1);
        var q = await h.Seeder.QuoteAndSend(p, 25);
        await h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput
        {
            FinalAgreedValue = q.TotalSellingPrice, FinalQuotationId = q.Id, PaymentTerms = "x", ExpectedContractDate = h.Wf.Today,
            ExpectedDelivery = h.Wf.Today.AddDays(90), WrittenConfirmation = DemoSeeder.Pdf("ok.pdf", "Client confirmation")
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
        Assert.Equal(TechnicalStatus.VerificationPending, p.TechnicalStatus);
    }

    [Fact]
    public async Task Technical_manager_can_require_a_site_survey_which_returns_the_task_before_confirmation()
    {
        using var h = await new TestHost().WithUsersAsync();
        int tm = h.U[Role.TechnicalManager], site = h.U[Role.SiteEngineer];
        var p = await h.WonProjectAsync(2);
        var input = new TechnicalVerificationInput { Decision = TechnicalDecision.SiteSurveyRequired };
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.DecideTechnicalVerificationAsync(site, p.Id, input)); // only the Technical Manager decides
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.DecideTechnicalVerificationAsync(tm, p.Id, input));   // must say what to check
        input.Comments = "Pit depth of the hospital block has changed";
        await h.Wf.DecideTechnicalVerificationAsync(tm, p.Id, input);

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(TechnicalStatus.SiteSurveyRequired, p.TechnicalStatus);
        Assert.Equal(Role.SiteEngineer, h.OpenTask(p, TaskType.SiteSurvey).AssignedRole);
        Assert.DoesNotContain(p.Tasks, t => t.IsOpen && t.Type == TaskType.FinalTechnicalVerification);
        await Assert.ThrowsAsync<WorkflowException>(() => h.ConfirmTechnicallyAsync(p.Id));

        var survey = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.CompleteSiteSurveyAsync(site, p.Id, null, null));
        Assert.Contains(survey.Errors, e => e.Contains("site measurements"));
        Assert.Contains(survey.Errors, e => e.Contains("Site survey report"));
        foreach (var el in p.Elevators)
            await h.Wf.RecordSiteMeasurementAsync(site, el.Id, new SiteMeasurementInput
                { ShaftWidthMm = 1800, ShaftDepthMm = 1800, PitDepthMm = 1350, OverheadMm = 3800, TravelHeightMm = 24500 });
        await h.Wf.CompleteSiteSurveyAsync(site, p.Id, DemoSeeder.Pdf("survey.pdf", "Site survey"), "Pit 1350 — within Hyundai tolerance");

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(TechnicalStatus.VerificationPending, p.TechnicalStatus);
        Assert.Equal(Role.TechnicalManager, h.OpenTask(p, TaskType.FinalTechnicalVerification).AssignedRole);
        await h.ConfirmTechnicallyAsync(p.Id);

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(TechnicalStatus.TechnicallyVerified, p.TechnicalStatus);
        Assert.Contains(p.WonRecord!.FinalQuotation!.Number, p.VerificationSnapshot);
        Assert.All(p.Elevators, el => Assert.Contains(p.Drawings, d => d.ElevatorId == el.Id && d.Status == DrawingStatus.FinalApproved));
        Assert.Contains(await h.Wf.GetNotificationsAsync(await h.UserAsync(h.U[Role.LegalSpecialist])), n => n.N.Title == "Technical configuration verified");
    }

    [Fact]
    public async Task Contract_cannot_be_finalized_before_the_technical_manager_confirms()
    {
        using var h = await new TestHost().WithUsersAsync();
        int legal = h.U[Role.LegalSpecialist];
        var p = await h.WonProjectAsync(1);
        await h.Wf.UploadContractDraftAsync(legal, p.Id, DemoSeeder.Pdf("d.pdf", "draft"), null);
        p = await h.ReloadAsync(p.Id);
        await h.Wf.SendContractVersionAsync(legal, p.Contract!.Versions.Single().Id, "c@example.com", "draft");

        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.MarkContractAgreedAsync(legal, p.Id, DemoSeeder.Pdf("f.pdf", "final"), null));
        Assert.Contains("verified technical configuration", ex.Message);
        await h.ConfirmTechnicallyAsync(p.Id);
        await h.Wf.MarkContractAgreedAsync(legal, p.Id, DemoSeeder.Pdf("f.pdf", "final"), null);
        Assert.Equal(ContractStatus.AwaitingSignature, (await h.ReloadAsync(p.Id)).ContractStatus);
    }

    [Fact]
    public async Task Contract_changes_are_standard_for_legal_or_material_for_the_ceo()
    {
        using var h = await new TestHost().WithUsersAsync();
        int legal = h.U[Role.LegalSpecialist];
        var p = await h.WonProjectAsync(1);
        await h.Wf.UploadContractDraftAsync(legal, p.Id, DemoSeeder.Pdf("d.pdf", "draft"), null);
        p = await h.ReloadAsync(p.Id);
        await h.Wf.SendContractVersionAsync(legal, p.Contract!.Versions.Single().Id, "c@example.com", "draft");

        // A — standard: Legal decides, but a rejection needs the reason for the client.
        var standard = new ContractCommentInput { Category = ContractCommentCategory.Standard, Accept = false, Clause = "Notices", ClientRequest = "Notices by WhatsApp" };
        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RecordContractCommentAsync(legal, p.Id, standard));
        Assert.Contains(ex.Errors, e => e.Contains("Reason for rejecting"));
        standard.LegalResponse = "Notices must be in writing";
        await h.Wf.RecordContractCommentAsync(legal, p.Id, standard);

        // B — material: the value is a locked commercial term and goes through the commercial terms change instead.
        var material = new ContractCommentInput
        {
            Category = ContractCommentCategory.Material, Area = ContractChangeArea.ContractValue, Clause = "Price", ClientRequest = "5% discount",
            StandardPosition = "Approved price", LegalRecommendation = "Reject", Risk = "Margin"
        };
        ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RecordContractCommentAsync(legal, p.Id, material));
        Assert.Contains(ex.Errors, e => e.Contains("commercial terms change"));
        material.Area = ContractChangeArea.WarrantyObligations;
        material.Clause = "Warranty";
        material.ClientRequest = "36 months instead of 24";
        await h.Wf.RecordContractCommentAsync(legal, p.Id, material);

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(ContractCommentStatus.Rejected, p.Contract!.Comments.Single(c => c.Category == ContractCommentCategory.Standard).Status);
        Assert.Equal(ContractCommentStatus.PendingCeo, p.Contract.Comments.Single(c => c.Category == ContractCommentCategory.Material).Status);
        Assert.Equal(Role.Ceo, p.Approvals.Single(a => a.Type == ApprovalType.ContractClause).RequiredRole);
    }

    [Fact]
    public async Task Legal_cannot_change_locked_terms_but_approved_change_creates_a_new_version()
    {
        using var h = await new TestHost().WithUsersAsync();
        int Legal = h.U[Role.LegalSpecialist], Ceo = h.U[Role.Ceo];
        var p = await h.ReadyProjectAsync(1);
        var q = await h.Seeder.QuoteAndSend(p, 25);
        await h.Wf.MarkWonAsync(h.Sales, p.Id, new WonInput
        {
            FinalAgreedValue = q.TotalSellingPrice, FinalQuotationId = q.Id, PaymentTerms = "30/70", ExpectedContractDate = h.Wf.Today,
            ExpectedDelivery = h.Wf.Today.AddDays(90), WrittenConfirmation = DemoSeeder.Pdf("ok.pdf", "Client confirmation")
        });
        await h.Wf.UploadContractDraftAsync(Legal, p.Id, DemoSeeder.Pdf("d.pdf", "draft"), null);
        p = await h.ReloadAsync(p.Id);
        await h.Wf.SendContractVersionAsync(Legal, p.Contract!.Versions.Single().Id, "c@example.com", "draft");

        // C — material request goes to the CEO; contract cannot be agreed meanwhile.
        await h.Wf.RecordContractCommentAsync(Legal, p.Id, new ContractCommentInput
        {
            Category = ContractCommentCategory.Material, Area = ContractChangeArea.Penalties, Clause = "Liquidated damages", ClientRequest = "0.5%/day, max 10%",
            StandardPosition = "0.1%/day, max 5%", LegalRecommendation = "Accept with modification", Risk = "High"
        });
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.MarkContractAgreedAsync(Legal, p.Id, DemoSeeder.Pdf("f.pdf", "f"), null));
        p = await h.ReloadAsync(p.Id);
        await h.Wf.DecideAsync(Ceo, p.Approvals.Single(a => a.Type == ApprovalType.ContractClause).Id, ApprovalDecision.Modify, "0.25%/day, max 7.5%");

        // Commercial terms change: Legal requests, CEO approves → version 2.
        await h.Wf.RequestCommercialTermsChangeAsync(Legal, p.Id, new TermsChangeInput { NewContractValue = 46080, Reason = "Client asks 4% discount for early signature" });
        p = await h.ReloadAsync(p.Id);
        await h.Wf.DecideAsync(Ceo, p.Approvals.Single(a => a.Type == ApprovalType.CommercialTermsChange).Id, ApprovalDecision.Approve, null);
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(2, p.Contract!.CurrentTerms!.Version);

        await h.ConfirmTechnicallyAsync(p.Id);
        await h.Wf.MarkContractAgreedAsync(Legal, p.Id, DemoSeeder.Pdf("f.pdf", "final"), null);
        await h.Wf.MarkContractSignedAsync(Legal, p.Id, new SignContractInput
        {
            ContractNumber = "C-9", ContractDate = h.Wf.Today, EffectiveDate = h.Wf.Today, SignedContract = DemoSeeder.Pdf("s.pdf", "signed")
        });
        p = await h.ReloadAsync(p.Id);
        Assert.Equal(46080m, p.Contract!.FinalValue);
        Assert.Equal(9216m, p.Contract.VatAmount);   // 20 % VAT
    }

    [Fact]
    public async Task All_reports_run_on_the_demo_data()
    {
        using var h = await new TestHost().WithUsersAsync();
        await h.Seeder.SeedAsync();
        Assert.NotEmpty(await h.Reports.PipelineAsync());
        Assert.NotEmpty((await h.Reports.LossesAsync()).Rows);
        var agents = await h.Reports.AgentsAsync();
        Assert.Contains(agents, a => a.Lost > 0);
        var exposure = Assert.Single(await h.Reports.CashExposureAsync());
        Assert.Equal(exposure.Ledger.Collected - exposure.Ledger.HyundaiPaid, exposure.Ledger.NetCashPosition);
    }

    [Fact]
    public async Task Overdue_payment_alerts_finance_then_escalates_to_the_ceo()
    {
        using var h = await new TestHost().WithUsersAsync();
        await h.Seeder.SeedAsync();
        var hospital = (await h.Wf.ListProjectsAsync(await h.UserAsync(h.U[Role.Ceo]), "Hospital")).Single();
        var p = await h.ReloadAsync(hospital.Id);
        var fin = h.U[Role.FinanceSpecialist];
        // Trigger the "before shipment" instalment by requesting the balance; an (optional) invoice sets an earlier due date; let it go overdue.
        await h.Wf.AdvanceProductionAsync(h.U[Role.SupplyChainSpecialist], p.Id, null);
        p = await h.ReloadAsync(p.Id);
        var inst = p.Instalments.Single(i => i.State == InstalmentState.Due);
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
