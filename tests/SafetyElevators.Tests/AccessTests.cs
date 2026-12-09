using Microsoft.EntityFrameworkCore;
using SafetyElevators.Core.Domain;
using SafetyElevators.Core.Services;

namespace SafetyElevators.Tests;

/// <summary>Stage 1 of spec v2: personal accounts, CEO approval, 17 roles, default-deny access, task assignment.</summary>
public class AccountTests
{
    private static RegistrationInput Reg(string name, string email = "") =>
        new(name, email.Length > 0 ? email : $"{name.ToLowerInvariant().Replace(' ', '.')}@example.com", "+355 69 111 2222", "Elevator-2026!");

    [Fact]
    public async Task Registration_waits_for_ceo_approval_and_roles_before_any_access()
    {
        using var h = await new TestHost().WithUsersAsync();
        var u = await h.Accounts.RegisterAsync(Reg("New Engineer"));

        Assert.Equal(UserStatus.PendingApproval, u.Status);
        Assert.Equal(SignInStatus.PendingApproval, (await h.Accounts.SignInAsync(u.Email, "Elevator-2026!")).Status);
        Assert.Empty(Access.PermissionsOf((await h.UserAsync(u.Id))));
        var ceo = await h.UserAsync(h.U[Role.Ceo]);
        Assert.Contains(await h.Wf.GetNotificationsAsync(ceo), n => n.N.Title == "NEW USER REGISTRATION — APPROVAL REQUIRED");

        // Only the CEO approves, and access is activated only together with roles.
        await Assert.ThrowsAsync<WorkflowException>(() => h.Accounts.ApproveAsync(h.U[Role.SalesManager], u.Id, new([new(Role.SiteEngineer)])));
        await Assert.ThrowsAsync<WorkflowException>(() => h.Accounts.ApproveAsync(h.U[Role.Ceo], u.Id, new([])));
        await h.Accounts.ApproveAsync(h.U[Role.Ceo], u.Id, new([new(Role.SiteEngineer), new(Role.InstallationEngineer)]));

        var signIn = await h.Accounts.SignInAsync(u.Email.ToUpperInvariant(), "Elevator-2026!");
        Assert.Equal(SignInStatus.Success, signIn.Status);
        Assert.True(signIn.User!.HasRole(Role.SiteEngineer) && signIn.User.HasRole(Role.InstallationEngineer));
        Assert.Contains(await h.Accounts.AuditAsync(), a => a.Action == "Registration approved" && a.SubjectUserId == u.Id);
    }

    [Fact]
    public async Task Registration_rejects_duplicates_and_weak_passwords_and_wrong_passwords_lock_the_account()
    {
        using var h = await new TestHost().WithUsersAsync();
        await h.Accounts.RegisterAsync(Reg("Ana Test", "ana@example.com"));
        await Assert.ThrowsAsync<WorkflowException>(() => h.Accounts.RegisterAsync(Reg("Ana Again", "ANA@example.com")));
        var weak = await Assert.ThrowsAsync<WorkflowException>(() => h.Accounts.RegisterAsync(Reg("Weak") with { Password = "short" }));
        Assert.NotEmpty(weak.Errors);

        for (var i = 0; i < AccountService.MaxFailedSignIns - 1; i++)
            Assert.Equal(SignInStatus.InvalidCredentials, (await h.Accounts.SignInAsync("ana@example.com", "wrong")).Status);
        Assert.Equal(SignInStatus.LockedOut, (await h.Accounts.SignInAsync("ana@example.com", "wrong")).Status);
        // Even the right password is refused while locked.
        Assert.Equal(SignInStatus.LockedOut, (await h.Accounts.SignInAsync("ana@example.com", "Elevator-2026!")).Status);
        h.Clock.Now = h.Clock.Now.Add(AccountService.LockoutDuration).AddMinutes(1);
        Assert.Equal(SignInStatus.PendingApproval, (await h.Accounts.SignInAsync("ana@example.com", "Elevator-2026!")).Status);
    }

    [Fact]
    public async Task Only_the_ceo_manages_access_and_the_company_keeps_one_ceo()
    {
        using var h = await new TestHost().WithUsersAsync();
        var qs = h.U[Role.QuotationSpecialist];
        await Assert.ThrowsAsync<WorkflowException>(() => h.Accounts.UpdateAccessAsync(qs, qs, new([new(Role.Ceo)])));
        await Assert.ThrowsAsync<WorkflowException>(() => h.Accounts.UpdateAccessAsync(h.U[Role.Ceo], h.U[Role.Ceo], new([new(Role.SalesAgent)])));
        await Assert.ThrowsAsync<WorkflowException>(() => h.Accounts.DeactivateAsync(h.U[Role.Ceo], h.U[Role.Ceo], null));

        // A CEO grant cannot hand out user administration.
        await h.Accounts.UpdateAccessAsync(h.U[Role.Ceo], qs,
            new([new(Role.QuotationSpecialist)], [new UserPermission { Permission = Permission.ManageUsers, IsGranted = true }]));
        Assert.False(Access.Can(await h.UserAsync(qs), Permission.ManageUsers));
    }
}

public class ProjectAccessTests
{
    [Fact]
    public async Task Sales_agents_see_and_change_only_their_own_projects_and_customers()
    {
        using var h = await new TestHost().WithUsersAsync();
        var mine = await h.ReadyProjectAsync();
        var other = await h.UserAsync(h.OtherSales);

        Assert.Null(await h.Wf.GetProjectAsync(mine.Id, other));
        Assert.DoesNotContain(await h.Wf.ListProjectsAsync(other), p => p.Id == mine.Id);
        Assert.Contains(await h.Wf.ListProjectsAsync(await h.UserAsync(h.U[Role.SalesManager])), p => p.Id == mine.Id);
        Assert.Empty(await h.Customers.SearchAsync(other, null));
        Assert.Null(await h.Customers.GetAsync(mine.CustomerId, other));

        var ex = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.SubmitForQuotationAsync(h.OtherSales, mine.Id, h.Wf.Today.AddDays(7)));
        Assert.Contains("Sales Agent", ex.Message);
        var customer = (await h.Customers.GetAsync(mine.CustomerId, await h.UserAsync(h.Sales)))!;
        customer.Notes = "changed";
        await Assert.ThrowsAsync<WorkflowException>(() => h.Customers.UpdateAsync(h.OtherSales, customer));
    }

    [Fact]
    public async Task Same_role_does_not_mean_same_projects_unassigned_tasks_go_to_the_ceo()
    {
        using var h = await new TestHost().WithUsersAsync();
        var ceo = h.U[Role.Ceo];
        var p1 = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p1.Id, h.Wf.Today.AddDays(7));   // goes to the only Quotation Specialist

        // A second Quotation Specialist joins: no access to the first project.
        var u = await h.Accounts.RegisterAsync(new("Second Quoter", "second.quoter@example.com", "+355 69 000 0000", "Elevator-2026!"));
        await h.Accounts.ApproveAsync(ceo, u.Id, new([new(Role.QuotationSpecialist)]));
        var second = await h.UserAsync(u.Id);
        Assert.Null(await h.Wf.GetProjectAsync(p1.Id, second));
        var deny = await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RequestAdditionalInfoAsync(u.Id, p1.Id, "Pit depth"));
        Assert.Contains("not assigned", deny.Message);

        // Two holders and no default: the next quotation request is UNASSIGNED and the CEO is alerted.
        var p2 = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p2.Id, h.Wf.Today.AddDays(7));
        var task = h.OpenTask(await h.ReloadAsync(p2.Id), TaskType.PrepareQuotation);
        Assert.Null(task.AssignedUserId);
        Assert.Contains(await h.Wf.GetUnassignedTasksAsync(), t => t.Id == task.Id);
        Assert.Contains(await h.Wf.GetNotificationsAsync(await h.UserAsync(ceo)), n => n.N.Title.StartsWith("UNASSIGNED TASK"));

        // Only the CEO assigns it; the assignee then has access to that project (and still not to the first one).
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.TransferTaskAsync(h.U[Role.QuotationSpecialist], task.Id, u.Id, null));
        await h.Wf.TransferTaskAsync(ceo, task.Id, u.Id, "Workload");
        Assert.NotNull(await h.Wf.GetProjectAsync(p2.Id, second));
        await h.Wf.RequestAdditionalInfoAsync(u.Id, p2.Id, "Pit depth for EL-02");
        Assert.Contains((await h.ReloadAsync(p2.Id)).Events, e => e.Action == "Task transferred");
    }

    [Fact]
    public async Task Managers_assign_unassigned_tasks_only_inside_their_department()
    {
        using var h = await new TestHost().WithUsersAsync();
        var ceo = h.U[Role.Ceo];
        var u = await h.Accounts.RegisterAsync(new("Second Quoter", "second.quoter@example.com", "+355 69 000 0000", "Elevator-2026!"));
        await h.Accounts.ApproveAsync(ceo, u.Id, new([new(Role.QuotationSpecialist)]));
        var p = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(7));
        var task = h.OpenTask(await h.ReloadAsync(p.Id), TaskType.PrepareQuotation);
        Assert.Null(task.AssignedUserId);

        // The Technical Manager and the Sales Manager may assign tasks, but not the commercial department's.
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.TransferTaskAsync(h.U[Role.TechnicalManager], task.Id, u.Id, null));
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.TransferTaskAsync(h.U[Role.SalesManager], task.Id, u.Id, null));

        // The CEO lets the senior Quotation Specialist assign tasks in the team; a task with an owner still needs the CEO.
        var qs = h.U[Role.QuotationSpecialist];
        await h.Accounts.UpdateAccessAsync(ceo, qs,
            new([new(Role.QuotationSpecialist)], [new UserPermission { Permission = Permission.AssignTasks, IsGranted = true }]));
        await h.Wf.TransferTaskAsync(qs, task.Id, u.Id, null);
        Assert.Equal(u.Id, h.OpenTask(await h.ReloadAsync(p.Id), TaskType.PrepareQuotation).AssignedUserId);
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.TransferTaskAsync(qs, task.Id, qs, null));
    }

    [Fact]
    public async Task The_ceo_designated_default_receives_new_tasks_of_the_role()
    {
        using var h = await new TestHost().WithUsersAsync();
        var u = await h.Accounts.RegisterAsync(new("Second Quoter", "second.quoter@example.com", "+355 69 000 0000", "Elevator-2026!"));
        await h.Accounts.ApproveAsync(h.U[Role.Ceo], u.Id, new([new(Role.QuotationSpecialist, IsDefaultAssignee: true)]));

        var p = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(7));
        Assert.Equal(u.Id, h.OpenTask(await h.ReloadAsync(p.Id), TaskType.PrepareQuotation).AssignedUserId);
    }

    [Fact]
    public async Task Deactivation_cuts_access_keeps_history_and_moves_open_tasks()
    {
        using var h = await new TestHost().WithUsersAsync();
        var ceo = h.U[Role.Ceo];
        var qs = h.U[Role.QuotationSpecialist];
        var before = (await h.UserAsync(qs)).SecurityStamp;
        var p = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(7));

        await h.Accounts.DeactivateAsync(ceo, qs, "Left the company");

        var user = await h.UserAsync(qs);
        Assert.Equal(UserStatus.Deactivated, user.Status);
        Assert.False(await h.Accounts.IsSessionValidAsync(qs, before));
        Assert.Empty(Access.PermissionsOf(user));
        await Assert.ThrowsAsync<WorkflowException>(() => h.Wf.RequestAdditionalInfoAsync(qs, p.Id, "x"));

        p = await h.ReloadAsync(p.Id);
        var task = h.OpenTask(p, TaskType.PrepareQuotation);
        Assert.Null(task.AssignedUserId);                                       // nobody else holds the role → UNASSIGNED
        Assert.Contains(p.Events, e => e.Action == "Task reassigned");
        Assert.Contains(p.Events, e => e.ActorId == h.Sales);                    // history is kept
        Assert.Contains(await h.Accounts.AuditAsync(), a => a.Action == "User deactivated" && a.SubjectUserId == qs);

        // When the CEO gives the role to someone, the task can be assigned and the process continues.
        await h.Accounts.UpdateAccessAsync(ceo, h.U[Role.SupplyChainSpecialist],
            new([new(Role.SupplyChainSpecialist), new(Role.SparePartsManager), new(Role.QuotationSpecialist)]));
        await h.Wf.TransferTaskAsync(ceo, task.Id, h.U[Role.SupplyChainSpecialist], null);
        await h.Wf.RequestAdditionalInfoAsync(h.U[Role.SupplyChainSpecialist], p.Id, "Pit depth");
    }

    [Fact]
    public async Task Removing_a_role_hands_its_open_tasks_to_the_next_responsible()
    {
        using var h = await new TestHost().WithUsersAsync();
        var ceo = h.U[Role.Ceo];
        var u = await h.Accounts.RegisterAsync(new("Backup Quoter", "backup@example.com", "+355 69 000 0001", "Elevator-2026!"));
        await h.Accounts.ApproveAsync(ceo, u.Id, new([new(Role.QuotationSpecialist)]));
        var p = await h.ReadyProjectAsync();
        await h.Wf.SubmitForQuotationAsync(h.Sales, p.Id, h.Wf.Today.AddDays(7));
        var task = h.OpenTask(await h.ReloadAsync(p.Id), TaskType.PrepareQuotation);
        await h.Wf.TransferTaskAsync(ceo, task.Id, h.U[Role.QuotationSpecialist], null);

        await h.Accounts.UpdateAccessAsync(ceo, h.U[Role.QuotationSpecialist], new([new(Role.SupplyChainSpecialist)]));

        Assert.Equal(u.Id, h.OpenTask(await h.ReloadAsync(p.Id), TaskType.PrepareQuotation).AssignedUserId);
        Assert.Null(await h.Wf.GetProjectAsync(p.Id, await h.UserAsync(h.U[Role.QuotationSpecialist])));   // no longer responsible → no access
    }

    [Fact]
    public async Task Ceo_transfers_a_project_to_another_sales_agent()
    {
        using var h = await new TestHost().WithUsersAsync();
        var p = await h.ReadyProjectAsync();
        await h.Wf.SetProjectResponsibleAsync(h.U[Role.Ceo], p.Id, Role.SalesAgent, h.OtherSales, "Region change");

        p = await h.ReloadAsync(p.Id);
        Assert.Equal(h.OtherSales, p.SalesAgentId);
        Assert.All(p.Tasks.Where(t => t.IsOpen && t.AssignedRole == Role.SalesAgent), t => Assert.Equal(h.OtherSales, t.AssignedUserId));
        Assert.NotNull(await h.Wf.GetProjectAsync(p.Id, await h.UserAsync(h.OtherSales)));
        Assert.Null(await h.Wf.GetProjectAsync(p.Id, await h.UserAsync(h.Sales)));
        await Assert.ThrowsAsync<WorkflowException>(() =>
            h.Wf.SetProjectResponsibleAsync(h.U[Role.SalesManager], p.Id, Role.SalesAgent, h.Sales, null));
    }
}

public class ConfidentialityTests
{
    [Fact]
    public async Task Costs_margins_and_supplier_payments_are_removed_for_users_without_the_permission()
    {
        using var h = await new TestHost().WithUsersAsync();
        await h.Seeder.SeedAsync();
        var ceo = await h.UserAsync(h.U[Role.Ceo]);
        var hospital = (await h.Wf.ListProjectsAsync(ceo, "Hospital")).Single();
        var agent = await h.UserAsync(hospital.SalesAgentId);

        var full = (await h.Wf.GetProjectAsync(hospital.Id, ceo))!;
        Assert.True(full.Elevators.Sum(e => e.Pricing.HyundaiPrice) > 0);
        Assert.True(full.Quotations.First().TotalCost > 0);
        Assert.NotNull(full.HyundaiPoValue);
        Assert.Contains(full.Events, e => e.Confidential);

        var sales = (await h.Wf.GetProjectAsync(hospital.Id, agent))!;
        Assert.All(sales.Elevators, e => Assert.Equal(0m, e.Pricing.HyundaiPrice));
        Assert.All(sales.Quotations, q => { Assert.Equal(0m, q.TotalCost); Assert.Equal(0m, q.MarginPct); });
        Assert.True(sales.Quotations.First().TotalSellingPrice > 0);              // the selling price stays visible
        Assert.Null(sales.HyundaiPoValue);
        Assert.Empty(sales.SupplierPayments);
        Assert.DoesNotContain(sales.Events, e => e.Confidential);
        Assert.DoesNotContain(sales.Tasks, t => (t.Outcome ?? "").Contains("margin", StringComparison.OrdinalIgnoreCase));

        // Finance sees supplier payments but not cost build-ups; a CEO revocation removes a role default.
        var fin = (await h.Wf.GetProjectAsync(hospital.Id, await h.UserAsync(h.U[Role.FinanceSpecialist])))!;
        Assert.NotEmpty(fin.SupplierPayments);
        Assert.All(fin.Elevators, e => Assert.Equal(0m, e.Pricing.HyundaiPrice));
        await h.Accounts.UpdateAccessAsync(ceo.Id, h.U[Role.FinanceSpecialist],
            new([new(Role.FinanceSpecialist)], [new UserPermission { Permission = Permission.ViewFinancials, IsGranted = false }]));
        Assert.Empty((await h.Wf.GetProjectAsync(hospital.Id, await h.UserAsync(h.U[Role.FinanceSpecialist])))!.SupplierPayments);
    }

    [Fact]
    public async Task Role_broadcast_notifications_reach_only_people_on_the_project()
    {
        using var h = await new TestHost().WithUsersAsync();
        await h.Seeder.SeedAsync();
        var u = await h.Accounts.RegisterAsync(new("New Finance", "new.finance@example.com", "+355 69 000 0002", "Elevator-2026!"));
        await h.Accounts.ApproveAsync(h.U[Role.Ceo], u.Id, new([new(Role.FinanceSpecialist)]));

        // Same scenario as the overdue-payment test: an instalment goes overdue → "Client payment OVERDUE" to the Finance role.
        var ceo = await h.UserAsync(h.U[Role.Ceo]);
        var hospital = (await h.Wf.ListProjectsAsync(ceo, "Hospital")).Single();
        await h.Wf.AdvanceProductionAsync(h.U[Role.SupplyChainSpecialist], hospital.Id, null);
        var inst = (await h.ReloadAsync(hospital.Id)).Instalments.Single(i => i.State == InstalmentState.Due);
        h.Clock.AdvanceDays(inst.PaymentTermDays + 1); // no invoice needed: due = trigger + payment term
        await h.Wf.RunAlertsAsync();

        var broadcasts = await h.Wf.GetNotificationsAsync(await h.UserAsync(h.U[Role.FinanceSpecialist]), 200);
        Assert.Contains(broadcasts, n => n.N.Title == "Client payment OVERDUE");                // the responsible Finance Specialist
        Assert.DoesNotContain(await h.Wf.GetNotificationsAsync(await h.UserAsync(u.Id), 200), n => n.N.ProjectId is not null);
    }

    [Fact]
    public async Task Inactive_or_unassigned_users_cannot_open_documents()
    {
        using var h = await new TestHost().WithUsersAsync();
        var p = await h.ReadyProjectAsync();
        var doc = (await h.ReloadAsync(p.Id)).Documents.First();
        Assert.NotNull(await h.Wf.OpenDocumentAsync(doc.Id, await h.UserAsync(h.Sales)));
        Assert.Null(await h.Wf.OpenDocumentAsync(doc.Id, await h.UserAsync(h.OtherSales)));
        Assert.Null(await h.Wf.OpenDocumentAsync(doc.Id, await h.UserAsync(h.U[Role.LegalSpecialist])));
    }
}
