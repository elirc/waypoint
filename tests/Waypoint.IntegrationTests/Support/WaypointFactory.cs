using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Outbox;
using Waypoint.Infrastructure.Persistence;

namespace Waypoint.IntegrationTests.Support;

/// <summary>
/// Boots the real application against a throwaway PostgreSQL database (created per test run, dropped afterwards).
/// Tests never share data: each test creates its own organization, and tenant isolation does the rest —
/// so there is no truncation between tests and no ordering dependency.
/// Needs a local PostgreSQL; override the server with WAYPOINT_TEST_PG (an Npgsql connection string without Database).
/// </summary>
public sealed class WaypointFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string Password = "correct-horse-battery-1";

    private static readonly string PgServer =
        Environment.GetEnvironmentVariable("WAYPOINT_TEST_PG") ?? "Host=localhost;Port=5446;Username=postgres;Password=postgres";

    private readonly string _database = $"waypoint_test_{Guid.NewGuid():N}";
    private readonly string _storage = Path.Combine(Path.GetTempPath(), $"waypoint-test-files-{Guid.NewGuid():N}");
    private string? _passwordHash;

    /// <summary>Every outbox envelope delivered during this run (see <see cref="DispatchOutboxAsync"/>).</summary>
    public ConcurrentQueue<OutboxEnvelope> DeliveredEvents { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = $"{PgServer};Database={_database};Include Error Detail=true",
            ["Database:MigrateOnStartup"] = "false",
            ["Outbox:Enabled"] = "false", // tests drive the dispatcher by hand: deterministic, no sleeps
            ["People:Jobs:Enabled"] = "false", // likewise the People jobs: tests call RunPeopleJobs with the date they want
            ["RateLimits:AuthPerMinute"] = "1000000",
            ["Storage:RootPath"] = _storage,
        }));
        builder.ConfigureServices(services => services.AddScoped<IOutboxSubscriber>(_ => new RecordingSubscriber(DeliveredEvents)));
    }

    public async Task InitializeAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        // Apply the real migrations (not EnsureCreated), so every test run also proves the migrations build the schema.
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await using (var scope = Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureDeletedAsync();
        }

        if (Directory.Exists(_storage))
        {
            Directory.Delete(_storage, recursive: true);
        }

        await base.DisposeAsync();
    }

    /// <summary>An unauthenticated browser-like client: keeps cookies, does not follow redirects (so tests can assert them).</summary>
    public HttpClient NewClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = true,
    });

    /// <summary>A client signed in as <paramref name="user"/> through the real login form.</summary>
    public async Task<HttpClient> ClientForAsync(TestUser user)
    {
        var client = NewClient();
        var response = await client.PostFormAsync("/login", "login", new() { ["Input.Email"] = user.Email, ["Input.Password"] = Password });
        Assert.True(response.StatusCode == System.Net.HttpStatusCode.Found, $"Login failed for {user.Email}: {(int)response.StatusCode}");
        return client;
    }

    /// <summary>Runs code inside a DI scope with the tenant pinned — for arranging data through the domain model and asserting on rows.</summary>
    public async Task<T> InOrgAsync<T>(Guid organizationId, Func<IServiceProvider, Task<T>> work)
    {
        await using var scope = Services.CreateAsyncScope();
        using var pin = scope.ServiceProvider.GetRequiredService<ITenantContext>().Use(organizationId);
        return await work(scope.ServiceProvider);
    }

    public Task InOrgAsync(Guid organizationId, Func<IServiceProvider, Task> work) =>
        InOrgAsync(organizationId, async sp =>
        {
            await work(sp);
            return true;
        });

    /// <summary>Delivers all pending outbox messages now. Returns how many were processed.</summary>
    public Task<int> DispatchOutboxAsync() => Services.GetRequiredService<OutboxDispatcher>().DispatchPendingAsync(500);

    /// <summary>A fresh organization with one login per staff role. Emails are unique per call.</summary>
    public async Task<TestOrg> CreateOrgAsync(string billingCurrency = "USD")
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        _passwordHash ??= scope.ServiceProvider.GetRequiredService<IPasswordHasher>().Hash(Password);
        var tag = Guid.NewGuid().ToString("N")[..10];
        var organization = Organization.Create($"Test Org {tag}", "US", billingCurrency);
        db.Set<Organization>().Add(organization);

        TestUser Add(OrgRole role, bool platformAdmin = false)
        {
            var prefix = platformAdmin ? "operator" : role.ToString();
            var user = User.Create($"{prefix}-{tag}@example.test".ToLowerInvariant(), $"{prefix} {tag}", _passwordHash, platformAdmin);
            db.Set<User>().Add(user);
            db.Set<Membership>().Add(Membership.Create(user.Id, organization.Id, role));
            return new TestUser(user.Id, user.Email, role, null);
        }

        var org = new TestOrg(organization.Id, organization.Name, Add(OrgRole.Owner), Add(OrgRole.Admin), Add(OrgRole.HrManager), Add(OrgRole.FinanceManager), Add(OrgRole.PeopleManager), Add(OrgRole.Admin, platformAdmin: true));
        await db.SaveChangesAsync();
        return org;
    }

    /// <summary>Adds a worker straight through the domain model. Defaults: an ACTIVE German EOR employee on EUR 60,000 with a portal login.</summary>
    public async Task<TestWorker> AddWorkerAsync(
        TestOrg org,
        WorkerType type = WorkerType.EorEmployee,
        string country = "DE",
        decimal amount = 60_000m,
        string? currency = null,
        PayBasis? basis = null,
        WorkerStatus status = WorkerStatus.Active,
        DateOnly? startDate = null,
        bool withLogin = true,
        Guid? managerWorkerId = null)
    {
        return await InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var tag = Guid.NewGuid().ToString("N")[..10];
            var payCurrency = currency ?? (type == WorkerType.EorEmployee ? Domain.Countries.CountryCatalog.Get(country).Currency : "USD");
            var payBasis = basis ?? (type == WorkerType.EorEmployee ? PayBasis.Annual : PayBasis.Monthly);
            var start = startDate ?? new DateOnly(2025, 1, 6);
            var worker = Worker.Create(org.OrganizationId, type, "Test", $"Worker{tag}", $"worker-{tag}@example.test", country, "Engineer", new Money(amount, payCurrency), payBasis, start, "Engineering", managerWorkerId);
            if (status != WorkerStatus.Draft)
            {
                worker.StartOnboarding();
            }

            if (status is WorkerStatus.Active or WorkerStatus.Offboarding or WorkerStatus.Ended)
            {
                worker.Activate(start);
            }

            db.Set<Worker>().Add(worker);
            TestUser? login = null;
            if (withLogin)
            {
                var user = User.Create(worker.Email, worker.FullName, _passwordHash!);
                db.Set<User>().Add(user);
                db.Set<Membership>().Add(Membership.Create(user.Id, org.OrganizationId, OrgRole.Worker, worker.Id));
                worker.LinkUser(user.Id);
                login = new TestUser(user.Id, user.Email, OrgRole.Worker, worker.Id);
            }

            await db.SaveChangesAsync();
            return new TestWorker(worker.Id, worker.Email, worker.FullName, login);
        });
    }

    /// <summary>Links an existing staff login (e.g. the people manager) to a worker record so they can also use self-service.</summary>
    public async Task<TestUser> LinkStaffToWorkerAsync(TestOrg org, TestUser staff, Guid workerId)
    {
        await InOrgAsync(org.OrganizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var membership = db.Set<Membership>().Single(m => m.UserId == staff.UserId && m.OrganizationId == org.OrganizationId);
            membership.LinkWorker(workerId);
            db.Set<Worker>().Single(w => w.Id == workerId).LinkUser(staff.UserId);
            await db.SaveChangesAsync();
        });
        return staff with { WorkerId = workerId };
    }

    private sealed class RecordingSubscriber(ConcurrentQueue<OutboxEnvelope> sink) : IOutboxSubscriber
    {
        public bool Handles(string eventType) => true;

        public Task HandleAsync(OutboxEnvelope envelope, CancellationToken ct)
        {
            sink.Enqueue(envelope);
            return Task.CompletedTask;
        }
    }
}

public sealed record TestUser(Guid UserId, string Email, OrgRole Role, Guid? WorkerId);

public sealed record TestWorker(Guid WorkerId, string Email, string FullName, TestUser? Login);

/// <param name="Operator">A Waypoint operations user (platform admin) with a seat in this organization: the only kind of
/// user who may record client payments, issue credit notes or set billing FX rates (see Permissions.PlatformOperated).</param>
public sealed record TestOrg(Guid OrganizationId, string Name, TestUser Owner, TestUser Admin, TestUser Hr, TestUser Finance, TestUser Manager, TestUser Operator);

/// <summary>All integration tests share one application + database. Put <c>[Collection("app")]</c> on every test class.</summary>
[CollectionDefinition("app")]
public sealed class AppCollection : ICollectionFixture<WaypointFactory>;
