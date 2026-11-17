using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Pay;
using Waypoint.Domain.Common;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Outbox;
using Waypoint.Infrastructure.Pay;
using Waypoint.Infrastructure.Persistence;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.Pay;

/// <summary>
/// The Pay tests' view of the application: the shared <see cref="WaypointFactory"/> (same database, same pipeline)
/// plus three test doubles the foundation factory does not have:
/// - a frozen, movable clock (payroll is all about dates; tests must not depend on the day they run);
/// - two fake <see cref="IPayrollInputProvider"/>s standing in for the time-off / expenses / benefits modules;
/// - access to the simulated payment provider's ledger to script declines and timeouts.
/// One instance per test run (tests in the "app" collection run one at a time, so the shared doubles are safe).
/// </summary>
public sealed class PayHost
{
    /// <summary>Monday 16 November 2026, 10:00 UTC. October 2026 is the "previous month" most tests run payroll for.</summary>
    public static readonly DateTimeOffset DefaultNow = new(2026, 11, 16, 10, 0, 0, TimeSpan.Zero);

    private static readonly ConditionalWeakTable<WaypointFactory, PayHost> Hosts = new();

    private readonly WaypointFactory _factory;
    private readonly WebApplicationFactory<Program> _app;

    private PayHost(WaypointFactory factory)
    {
        _factory = factory;
        _app = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(Clock);
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton(Inputs);
            services.AddSingleton(OtherInputs);
            services.AddScoped<IPayrollInputProvider>(sp => sp.GetRequiredService<FakeTimeOffInputs>());
            services.AddScoped<IPayrollInputProvider>(sp => sp.GetRequiredService<FakeExpenseInputs>());
            // The API allows 300 requests a minute per credential, and cookie clients are partitioned by IP — every
            // test client is "the same IP". Together the Pay tests make more API calls than that, so a full run
            // tripped the limit (429) while each class on its own passed. Rate limiting is not under test here.
            services.PostConfigure<RateLimiterOptions>(options =>
                options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetNoLimiter("pay-tests")));
        }));
    }

    public TestClock Clock { get; } = new();

    /// <summary>Stands in for the time-off module (unpaid leave) and anything else a test wants to feed payroll.</summary>
    public FakeTimeOffInputs Inputs { get; } = new();

    /// <summary>A second provider, to prove each provider is only told about its own inputs.</summary>
    public FakeExpenseInputs OtherInputs { get; } = new();

    public SimulatedPaymentLedger Ledger => _app.Services.GetRequiredService<SimulatedPaymentLedger>();

    public IServiceProvider Services => _app.Services;

    public static PayHost For(WaypointFactory factory)
    {
        var host = Hosts.GetValue(factory, f => new PayHost(f));
        host.Clock.Now = DefaultNow; // every test starts from the same moment
        return host;
    }

    public Task<TestOrg> CreateOrgAsync(string billingCurrency = "USD") => _factory.CreateOrgAsync(billingCurrency);

    public Task<TestWorker> AddWorkerAsync(TestOrg org, WorkerType type = WorkerType.EorEmployee, string country = "DE", decimal amount = 60_000m, string? currency = null,
        PayBasis? basis = null, WorkerStatus status = WorkerStatus.Active, DateOnly? startDate = null, bool withLogin = true, Guid? managerWorkerId = null) =>
        _factory.AddWorkerAsync(org, type, country, amount, currency, basis, status, startDate, withLogin, managerWorkerId);

    public Task<TestUser> LinkStaffToWorkerAsync(TestOrg org, TestUser staff, Guid workerId) => _factory.LinkStaffToWorkerAsync(org, staff, workerId);

    public HttpClient NewClient() => _app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = true,
    });

    public async Task<HttpClient> ClientForAsync(TestUser user)
    {
        var client = NewClient();
        var response = await client.PostFormAsync("/login", "login", new() { ["Input.Email"] = user.Email, ["Input.Password"] = WaypointFactory.Password });
        Assert.True(response.StatusCode == System.Net.HttpStatusCode.Found, $"Login failed for {user.Email}: {(int)response.StatusCode}");
        return client;
    }

    public async Task<T> InOrgAsync<T>(Guid organizationId, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        using var pin = scope.ServiceProvider.GetRequiredService<ITenantContext>().Use(organizationId);
        return await work(scope.ServiceProvider);
    }

    public Task InOrgAsync(Guid organizationId, Func<IServiceProvider, Task> work) =>
        InOrgAsync(organizationId, async sp =>
        {
            await work(sp);
            return true;
        });

    /// <summary>Runs a query against the organization's data and returns the result.</summary>
    public Task<T> QueryAsync<T>(TestOrg org, Func<AppDbContext, Task<T>> query) =>
        InOrgAsync(org.OrganizationId, sp => query(sp.GetRequiredService<AppDbContext>()));

    /// <summary>Delivers pending outbox messages (payment processing, final-pay handling). Returns how many succeeded.</summary>
    public Task<int> DispatchOutboxAsync() => _app.Services.GetRequiredService<OutboxDispatcher>().DispatchPendingAsync(500);

    /// <summary>Changes a worker through the domain model (what the People module would do) and saves, raising its events.</summary>
    public Task ChangeWorkerAsync(TestOrg org, Guid workerId, Action<Worker> change) =>
        InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var worker = await db.Set<Worker>().SingleAsync(w => w.Id == workerId);
            change(worker);
            await db.SaveChangesAsync();
        });
}

public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = PayHost.DefaultNow;

    public override DateTimeOffset GetUtcNow() => Now;

    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>
/// A scriptable payroll-input provider. Inputs are dated; a provider offers the ones inside the requested period
/// that have not been marked as included — the contract every real provider has to honour.
/// </summary>
public abstract class FakeInputProvider : IPayrollInputProvider
{
    private readonly ConcurrentDictionary<Guid, (PayrollInput Input, DateOnly Date)> _inputs = new();

    /// <summary>Source id → the run that included it.</summary>
    public ConcurrentDictionary<Guid, Guid> Included { get; } = new();

    /// <summary>Every source id this provider was ever asked to mark (including ones it does not own).</summary>
    public ConcurrentBag<Guid> MarkCalls { get; } = [];

    protected abstract string SourceType { get; }

    public Guid Add(Guid workerId, PayrollInputKind kind, string description, DateOnly date, decimal amount = 0m, string currency = "EUR", decimal quantity = 0m)
    {
        var id = Guid.NewGuid();
        _inputs[id] = (new PayrollInput(workerId, kind, kind.ToString().ToUpperInvariant(), description, new Money(amount, currency), quantity, SourceType, id), date);
        return id;
    }

    /// <summary>Simulates the source record being cancelled or un-approved after payroll was calculated.</summary>
    public void Withdraw(Guid sourceId) => _inputs.TryRemove(sourceId, out _);

    public Task<IReadOnlyList<PayrollInput>> GetInputsAsync(IReadOnlyCollection<Guid> workerIds, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PayrollInput>>(_inputs.Values
            .Where(x => workerIds.Contains(x.Input.WorkerId) && x.Date >= periodStart && x.Date <= periodEnd && !Included.ContainsKey(x.Input.SourceId))
            .OrderBy(x => x.Input.SourceId)
            .Select(x => x.Input)
            .ToList());

    public Task MarkIncludedAsync(IReadOnlyCollection<PayrollInput> inputs, Guid payrollRunId, CancellationToken ct)
    {
        foreach (var input in inputs)
        {
            MarkCalls.Add(input.SourceId);
            if (input.SourceType == SourceType)
            {
                Included[input.SourceId] = payrollRunId;
            }
        }

        return Task.CompletedTask;
    }
}

public sealed class FakeTimeOffInputs : FakeInputProvider
{
    protected override string SourceType => "fake_time_off";
}

public sealed class FakeExpenseInputs : FakeInputProvider
{
    protected override string SourceType => "fake_expense";
}

/// <summary>Drives the Pay API the way an integration would, with assertions on the status code built in.</summary>
public static class PayApi
{
    public static async Task<Guid> CreateRunAsync(this HttpClient client, string country, int year, int month)
    {
        var response = await client.PostJsonAsync("/api/v1/payroll-runs", new CreatePayrollRunCommand(country, year, month));
        return (await response.ReadJsonAsync<IdResponse>()).Id;
    }

    public static async Task<PayrollRunDetailDto> GetRunAsync(this HttpClient client, Guid runId) =>
        await (await client.GetAsync($"/api/v1/payroll-runs/{runId}?pageSize=100")).ReadJsonAsync<PayrollRunDetailDto>();

    public static Task<HttpResponseMessage> PostAsync(this HttpClient client, string url) => client.PostAsync(url, null);

    /// <summary>Create → calculate. Returns the run id.</summary>
    public static async Task<Guid> CalculatedRunAsync(this HttpClient preparer, string country = "DE", int year = 2026, int month = 10)
    {
        var runId = await preparer.CreateRunAsync(country, year, month);
        await Ok(preparer.PostAsync($"/api/v1/payroll-runs/{runId}/calculate"));
        return runId;
    }

    /// <summary>Create → calculate → submit. Returns the run id.</summary>
    public static async Task<Guid> PendingRunAsync(this HttpClient preparer, string country = "DE", int year = 2026, int month = 10)
    {
        var runId = await preparer.CalculatedRunAsync(country, year, month);
        await Ok(preparer.PostAsync($"/api/v1/payroll-runs/{runId}/submit"));
        return runId;
    }

    /// <summary>Create → calculate → submit as <paramref name="preparer"/>, approve as <paramref name="approver"/>.</summary>
    public static async Task<ApprovedPayrollRun> ApprovedRunAsync(HttpClient preparer, HttpClient approver, string country = "DE", int year = 2026, int month = 10)
    {
        var runId = await preparer.PendingRunAsync(country, year, month);
        return await (await Ok(approver.PostAsync($"/api/v1/payroll-runs/{runId}/approve"))).ReadJsonAsync<ApprovedPayrollRun>();
    }

    public static async Task<ClientInvoiceDetailDto> GetInvoiceAsync(this HttpClient client, Guid invoiceId) =>
        await (await client.GetAsync($"/api/v1/invoices/{invoiceId}")).ReadJsonAsync<ClientInvoiceDetailDto>();

    /// <summary>Records the client's payment of everything outstanding, so the run it funds can be paid out.</summary>
    public static async Task FundAsync(this HttpClient finance, Guid invoiceId, string reference = "WIRE-1")
    {
        var invoice = await finance.GetInvoiceAsync(invoiceId);
        await Ok(finance.PostJsonAsync($"/api/v1/invoices/{invoiceId}/payments", new { amount = invoice.Outstanding.Amount, receivedOn = "2026-11-16", reference }));
    }

    public static async Task<Guid> SubmitContractorInvoiceAsync(this HttpClient contractor, string number, decimal quantity = 10m, decimal unitPrice = 100m, string start = "2026-10-01", string end = "2026-10-31")
    {
        var response = await contractor.PostJsonAsync("/api/v1/contractor-invoices", new
        {
            invoiceNumber = number,
            periodStart = start,
            periodEnd = end,
            lines = new[] { new { description = "Work delivered", quantity, unitPrice } },
        });
        return (await response.ReadJsonAsync<IdResponse>()).Id;
    }

    public static async Task<ContractorInvoiceDetailDto> GetContractorInvoiceAsync(this HttpClient client, Guid invoiceId) =>
        await (await client.GetAsync($"/api/v1/contractor-invoices/{invoiceId}")).ReadJsonAsync<ContractorInvoiceDetailDto>();

    public static async Task<HttpResponseMessage> Ok(Task<HttpResponseMessage> pending)
    {
        var response = await pending;
        if (!response.IsSuccessStatusCode)
        {
            Assert.Fail($"{response.RequestMessage?.Method} {response.RequestMessage?.RequestUri?.PathAndQuery} returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }

        return response;
    }

    /// <summary>The machine-readable <c>code</c> of a problem+json response.</summary>
    public static async Task<string> ProblemCodeAsync(this HttpResponseMessage response)
    {
        using var document = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("code").GetString() ?? "";
    }

    public sealed record IdResponse(Guid Id);
}
