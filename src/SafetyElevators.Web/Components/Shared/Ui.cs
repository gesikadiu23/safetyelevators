using Microsoft.AspNetCore.Components;
using SafetyElevators.Core.Domain;
using SafetyElevators.Core.Services;
using SafetyElevators.Web.Infrastructure;

namespace SafetyElevators.Web.Components.Shared;

public static class Ui
{
    public static string Tone(ProjectStatus s) => s switch
    {
        ProjectStatus.Draft => "",
        ProjectStatus.ReadyForQuotation => "blue",
        ProjectStatus.AdditionalInfoRequested or ProjectStatus.TechnicalRevisionRequired or ProjectStatus.CommercialNegotiation
            or ProjectStatus.DecisionPostponed => "amber",
        ProjectStatus.ClosedLost => "red",
        ProjectStatus.CommercialWon => "green",
        _ => "violet"
    };

    public static string Tone(TechnicalStatus s) => s switch
    {
        TechnicalStatus.TechnicallyVerified => "green", TechnicalStatus.TechnicalDeviation or TechnicalStatus.SiteSurveyRequired => "amber", TechnicalStatus.NotStarted => "", _ => "blue"
    };

    public static string Tone(ContractStatus s) => s switch
    {
        ContractStatus.Signed => "green", ContractStatus.ClientComments => "amber", ContractStatus.NotStarted => "", _ => "blue"
    };

    public static string Tone(FinanceStatus s) => s switch
    {
        FinanceStatus.HyundaiFullyPaid => "green", FinanceStatus.NotStarted => "", FinanceStatus.AwaitingClientAdvance => "amber", _ => "blue"
    };

    public static string Tone(ProductionStatus s) => s switch
    {
        ProductionStatus.Installed => "green", ProductionStatus.NotStarted => "", ProductionStatus.BalancePaymentRequested => "amber", _ => "blue"
    };

    public static string Tone(CollectionStatus s) => s switch
    {
        CollectionStatus.Paid => "green", CollectionStatus.Overdue => "red", CollectionStatus.Due or CollectionStatus.PartiallyPaid => "amber",
        CollectionStatus.NotDue => "blue", _ => ""
    };

    public static string Tone(ApprovalStatus s) => s switch
    {
        ApprovalStatus.Approved or ApprovalStatus.Modified => "green", ApprovalStatus.Rejected => "red", ApprovalStatus.Pending => "amber", _ => ""
    };

    public static string Tone(QuotationStatus s) => s switch
    {
        QuotationStatus.Accepted or QuotationStatus.Approved => "green", QuotationStatus.Sent or QuotationStatus.Released => "blue",
        QuotationStatus.PendingApproval => "amber", QuotationStatus.ReturnedForCostRevision => "red", _ => ""
    };

    public static string Tone(DeviationStatus s) => s switch { DeviationStatus.Resolved => "green", DeviationStatus.SolutionProposed => "blue", _ => "amber" };

    public static string Tone(DrawingStatus s) => s switch
    {
        DrawingStatus.FinalApproved => "green", DrawingStatus.ReadyForCustomer => "blue", DrawingStatus.Superseded => "", _ => "amber"
    };

    /// <summary>Which project tab a task is worked on.</summary>
    public static string TabFor(TaskType t) => t switch
    {
        TaskType.CompleteProjectRegistration => "overview",
        TaskType.PrepareQuotation or TaskType.ProvideAdditionalInformation or TaskType.CustomerTechnicalApproval or TaskType.ReviseQuotation => "quotation",
        TaskType.SendQuotationToClient or TaskType.FollowUpClient or TaskType.RecontactClient => "client",
        TaskType.FinalTechnicalVerification or TaskType.SiteSurvey or TaskType.ResolveTechnicalDeviation => "technical",
        TaskType.PrepareContractDraft or TaskType.FollowUpContractReview or TaskType.ContinueContractNegotiation or TaskType.ObtainContractSignatures => "contract",
        TaskType.CollectClientPayment or TaskType.PayHyundaiAdvance or TaskType.PayHyundaiBalance => "finance",
        TaskType.MonitorProduction or TaskType.FactoryRelease => "production",
        _ => "overview"
    };

    public static string TaskLink(WorkTask t) =>
        t.Type == TaskType.ApprovalDecision ? "/approvals" : $"/projects/{t.ProjectId}?tab={TabFor(t.Type)}";

    public static string D(DateOnly? d) => d is { } x ? x.ToString("dd MMM yyyy") : "—";
    public static string D(DateTime? d) => d is { } x ? x.ToLocalTime().ToString("dd MMM yyyy") : "—";
    public static string DT(DateTime d) => d.ToLocalTime().ToString("dd MMM yyyy HH:mm");

    /// <summary>May see purchase prices, cost build-ups and margins (spec: Quotation Specialist and CEO by default).</summary>
    public static bool SeesCosts(AppUser u) => Access.Can(u, Permission.ViewPurchaseCosts);
}

/// <summary>Base for components that run workflow actions and show their result.</summary>
public abstract class ActionBase : ComponentBase
{
    [Inject] protected WorkflowService Wf { get; set; } = default!;
    [Inject] protected AppEvents Events { get; set; } = default!;
    [CascadingParameter] public AppUser Me { get; set; } = default!;

    protected string? Error;
    protected IReadOnlyList<string> Errors = [];
    protected string? Success;
    protected bool Busy;

    protected bool Can(Permission p) => Access.Can(Me, p);

    protected virtual Task AfterSuccessAsync() => Task.CompletedTask;

    protected async Task<bool> Run(Func<Task> action, string? success = null)
    {
        if (Busy) return false;
        Busy = true;
        Error = null;
        Errors = [];
        Success = null;
        try
        {
            await action();
            Success = success;
            Events.RaiseChanged();
            await AfterSuccessAsync();
            return true;
        }
        catch (WorkflowException ex)
        {
            Error = ex.Message;
            Errors = ex.Errors;
            return false;
        }
        finally
        {
            Busy = false;
        }
    }

    protected void ClearMessages()
    {
        Error = null;
        Errors = [];
        Success = null;
    }
}

/// <summary>Base for the project tabs.</summary>
public abstract class ProjectTabBase : ActionBase
{
    [Parameter] public Project P { get; set; } = default!;
    [Parameter] public EventCallback Changed { get; set; }

    protected override Task AfterSuccessAsync() => Changed.InvokeAsync();

    protected bool Is(params Role[] roles) => Me.HasAnyRole(roles);
    protected bool IsProjectSales => Me.HasAnyRole(Role.SalesManager, Role.Ceo) || (Me.HasRole(Role.SalesAgent) && P.SalesAgentId == Me.Id);
    protected WorkTask? OpenTask(TaskType t) => P.Tasks.FirstOrDefault(x => x.Type == t && x.IsOpen);
}

public static class PermissionInfo
{
    public static string Label(Permission p) => p switch
    {
        Permission.ViewAllProjects => "View all projects (not only assigned ones)",
        Permission.ManageCustomers => "Register customers and projects",
        Permission.ViewPurchaseCosts => "See purchase prices, costs and margins",
        Permission.EditPricing => "Edit the Price Builder",
        Permission.ApprovePrices => "Approve prices, margins and counteroffers",
        Permission.ApproveContractChanges => "Approve contract and commercial-terms changes",
        Permission.ViewFinancials => "See receivables, supplier payments and cash position",
        Permission.AssignTasks => "Assign unassigned tasks within own department",
        Permission.ViewReports => "Management reports",
        Permission.ManageUsers => "Administer users, roles and permissions (CEO only)",
        _ => p.ToString()
    };
}
