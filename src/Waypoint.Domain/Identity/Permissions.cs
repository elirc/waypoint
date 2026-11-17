namespace Waypoint.Domain.Identity;

public enum OrgRole
{
    /// <summary>Created the organization. Everything an Admin can do, and cannot be removed or demoted by others.</summary>
    Owner,
    Admin,
    /// <summary>Hiring, onboarding, contracts, time off, compliance.</summary>
    HrManager,
    /// <summary>Payroll, contractor payments, billing, expenses.</summary>
    FinanceManager,
    /// <summary>A people manager: sees and approves for their direct reports.</summary>
    PeopleManager,
    /// <summary>An employee or contractor using the self-service portal.</summary>
    Worker,
}

/// <summary>
/// Every permission the platform checks. Use cases call <c>ICurrentUser.Require(Permissions.X)</c>;
/// pages use <c>[Authorize(Policy = Permissions.Policy + Permissions.X)]</c>.
/// Self-service actions ("my payslips", "request time off") need no permission — they need a linked worker.
/// </summary>
public static class Permissions
{
    /// <summary>Prefix for authorization policy names, e.g. <c>perm:workers.manage</c>.</summary>
    public const string Policy = "perm:";

    public const string OrgManage = "org.manage";
    public const string TeamManage = "team.manage";
    public const string IntegrationsManage = "integrations.manage";
    public const string AuditRead = "audit.read";
    public const string ReportsRead = "reports.read";

    public const string WorkersRead = "workers.read";
    public const string WorkersManage = "workers.manage";
    public const string ContractsManage = "contracts.manage";
    public const string ComplianceManage = "compliance.manage";

    public const string PayrollRead = "payroll.read";
    public const string PayrollManage = "payroll.manage";
    public const string PayrollApprove = "payroll.approve";
    public const string ContractorInvoicesRead = "contractor_invoices.read";
    public const string ContractorInvoicesApprove = "contractor_invoices.approve";
    public const string ContractorInvoicesPay = "contractor_invoices.pay";
    public const string BillingRead = "billing.read";
    public const string BillingManage = "billing.manage";

    public const string TimeOffApprove = "timeoff.approve";
    public const string TimeOffManage = "timeoff.manage";
    public const string ExpensesApprove = "expenses.approve";
    public const string BenefitsManage = "benefits.manage";

    public static readonly IReadOnlyList<string> All =
    [
        OrgManage, TeamManage, IntegrationsManage, AuditRead, ReportsRead,
        WorkersRead, WorkersManage, ContractsManage, ComplianceManage,
        PayrollRead, PayrollManage, PayrollApprove,
        ContractorInvoicesRead, ContractorInvoicesApprove, ContractorInvoicesPay,
        BillingRead, BillingManage,
        TimeOffApprove, TimeOffManage, ExpensesApprove, BenefitsManage,
    ];

    /// <summary>
    /// Permissions held by NO organization role — not even a client's Owner — only by Waypoint's own operators
    /// (users with the platform-admin flag). Recording that a client paid, issuing credit notes, issuing or deleting
    /// Waypoint's invoices and setting the FX rates a client is billed at are the provider's actions. When the
    /// client's finance team held them, a client could mark its own payroll as funded and release net pay with no
    /// money received (review finding F2, journal chapter 91).
    /// </summary>
    public static readonly IReadOnlySet<string> PlatformOperated = new HashSet<string>(StringComparer.Ordinal) { BillingManage };

    private static readonly IReadOnlySet<string> Everything = All.Where(p => !PlatformOperated.Contains(p)).ToHashSet(StringComparer.Ordinal);

    private static readonly Dictionary<OrgRole, IReadOnlySet<string>> ByRole = new()
    {
        [OrgRole.Owner] = Everything,
        [OrgRole.Admin] = Everything,
        [OrgRole.HrManager] = Set(
            WorkersRead, WorkersManage, ContractsManage, ComplianceManage,
            TimeOffApprove, TimeOffManage, BenefitsManage, ExpensesApprove, ReportsRead, PayrollRead),
        // Finance prepares AND approves payroll here; the four-eyes rule (preparer != approver) is enforced in the Pay module.
        [OrgRole.FinanceManager] = Set(
            WorkersRead, PayrollRead, PayrollManage, PayrollApprove,
            ContractorInvoicesRead, ContractorInvoicesApprove, ContractorInvoicesPay,
            BillingRead, ExpensesApprove, ReportsRead),
        // A people manager's read/approve rights are further narrowed to direct reports inside the use cases.
        [OrgRole.PeopleManager] = Set(WorkersRead, TimeOffApprove, ExpensesApprove, ContractorInvoicesRead, ContractorInvoicesApprove),
        [OrgRole.Worker] = Set(),
    };

    public static IReadOnlySet<string> For(OrgRole role) => ByRole[role];

    public static bool Has(OrgRole role, string permission) => ByRole[role].Contains(permission);

    private static IReadOnlySet<string> Set(params string[] permissions) => permissions.ToHashSet(StringComparer.Ordinal);
}
