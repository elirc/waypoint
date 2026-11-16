using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;

namespace Waypoint.Infrastructure.Seeding;

/// <summary>Schema setup and demo data. Invoked explicitly at startup (see Program.cs) — never implicitly by a request.</summary>
public sealed class DatabaseInitializer(
    AppDbContext db,
    ITenantContext tenant,
    IPasswordHasher hasher,
    IEnumerable<IDemoSeeder> seeders,
    ILogger<DatabaseInitializer> logger)
{
    public const string DemoOrganizationName = "Acme Robotics";
    public const string DemoPassword = "waypoint-demo-1";

    /// <summary>Applies migrations. Before the first migration exists (early development) it falls back to EnsureCreated.</summary>
    public async Task MigrateAsync(CancellationToken ct)
    {
        if (db.Database.GetMigrations().Any())
        {
            await db.Database.MigrateAsync(ct);
        }
        else
        {
            await db.Database.EnsureCreatedAsync(ct);
        }
    }

    /// <summary>Idempotent: does nothing if the demo organization already exists.</summary>
    public async Task SeedDemoAsync(CancellationToken ct)
    {
        if (await db.Set<Organization>().AnyAsync(o => o.Name == DemoOrganizationName, ct))
        {
            return;
        }

        var passwordHash = hasher.Hash(DemoPassword);
        var organization = Organization.Create(DemoOrganizationName, "US", "USD");
        organization.UpdateProfile(DemoOrganizationName, "Acme Robotics, Inc.", "US", "USD", "billing@acme.test", "US-88-1234567", "500 Howard Street, San Francisco, CA 94105");
        var owner = User.Create("owner@acme.test", "Olivia Bennett", passwordHash);
        db.Set<Organization>().Add(organization);
        db.Set<User>().Add(owner);
        db.Set<Membership>().Add(Membership.Create(owner.Id, organization.Id, OrgRole.Owner));
        if (!await db.Set<User>().AnyAsync(u => u.Email == "ops@waypoint.test", ct))
        {
            var ops = User.Create("ops@waypoint.test", "Waypoint Operations", passwordHash, isPlatformAdmin: true);
            db.Set<User>().Add(ops);
            db.Set<Membership>().Add(Membership.Create(ops.Id, organization.Id, OrgRole.Admin));
        }

        await db.SaveChangesAsync(ct);

        var context = new DemoSeedContext { OrganizationId = organization.Id, OwnerUserId = owner.Id };
        using var pin = tenant.Use(organization.Id);
        foreach (var seeder in seeders.OrderBy(s => s.Order).ThenBy(s => s.GetType().FullName, StringComparer.Ordinal))
        {
            logger.LogInformation("Seeding demo data: {Seeder}", seeder.GetType().Name);
            await seeder.SeedAsync(context, ct);
            await db.SaveChangesAsync(ct);
        }
    }
}

/// <summary>Staff logins and a small, varied workforce. Later seeders find workers through <c>context.Ids["worker:&lt;email&gt;"]</c>.</summary>
public sealed class FoundationDemoSeeder(IAppDb db, IPasswordHasher hasher) : IDemoSeeder
{
    public int Order => 0;

    public Task SeedAsync(DemoSeedContext context, CancellationToken ct)
    {
        var organizationId = context.OrganizationId;
        var passwordHash = hasher.Hash(DatabaseInitializer.DemoPassword);

        void Staff(string email, string name, OrgRole role)
        {
            var user = User.Create(email, name, passwordHash);
            db.Set<User>().Add(user);
            db.Set<Membership>().Add(Membership.Create(user.Id, organizationId, role));
            context.Ids[$"user:{email}"] = user.Id;
        }

        Staff("hr@acme.test", "Hannah Reyes", OrgRole.HrManager);
        Staff("finance@acme.test", "Farid Haddad", OrgRole.FinanceManager);

        Worker Add(WorkerType type, string first, string last, string country, string title, string department, decimal amount, string currency, PayBasis basis, WorkerStatus status, DateOnly start, Guid? managerId = null, OrgRole? loginRole = null)
        {
            var email = $"{first}.{last}@acme.test".ToLowerInvariant();
            var worker = Worker.Create(organizationId, type, first, last, email, country, title, new Money(amount, currency), basis, start, department, managerId);
            if (status != WorkerStatus.Draft)
            {
                worker.StartOnboarding();
            }

            if (status is WorkerStatus.Active)
            {
                worker.Activate(start);
            }

            db.Set<Worker>().Add(worker);
            context.Ids[$"worker:{email}"] = worker.Id;
            if (loginRole is { } role)
            {
                var user = User.Create(email, worker.FullName, passwordHash);
                db.Set<User>().Add(user);
                db.Set<Membership>().Add(Membership.Create(user.Id, organizationId, role, worker.Id));
                worker.LinkUser(user.Id);
                context.Ids[$"user:{email}"] = user.Id;
            }

            return worker;
        }

        var manager = Add(WorkerType.EorEmployee, "Emily", "Clarke", "GB", "Engineering Manager", "Engineering", 98_000m, "GBP", PayBasis.Annual, WorkerStatus.Active, new DateOnly(2024, 3, 4), loginRole: OrgRole.PeopleManager);
        Add(WorkerType.EorEmployee, "Lukas", "Weber", "DE", "Senior Backend Engineer", "Engineering", 86_000m, "EUR", PayBasis.Annual, WorkerStatus.Active, new DateOnly(2024, 6, 3), manager.Id, OrgRole.Worker);
        Add(WorkerType.EorEmployee, "Aiko", "Tanaka", "JP", "Product Designer", "Design", 9_200_000m, "JPY", PayBasis.Annual, WorkerStatus.Active, new DateOnly(2025, 1, 14), manager.Id, OrgRole.Worker);
        Add(WorkerType.EorEmployee, "Priya", "Nair", "IN", "QA Engineer", "Engineering", 2_400_000m, "INR", PayBasis.Annual, WorkerStatus.Active, new DateOnly(2025, 4, 1), manager.Id);
        Add(WorkerType.EorEmployee, "James", "Okoro", "NG", "Customer Success Lead", "Customer Success", 21_600_000m, "NGN", PayBasis.Annual, WorkerStatus.Active, new DateOnly(2025, 2, 10));
        Add(WorkerType.EorEmployee, "Camille", "Laurent", "FR", "Account Executive", "Sales", 72_000m, "EUR", PayBasis.Annual, WorkerStatus.Active, new DateOnly(2025, 9, 1));
        Add(WorkerType.Contractor, "Sofia", "Marin", "ES", "Brand Designer", "Design", 4_800m, "EUR", PayBasis.Monthly, WorkerStatus.Active, new DateOnly(2025, 5, 12), loginRole: OrgRole.Worker);
        Add(WorkerType.Contractor, "Mateo", "Silva", "BR", "Mobile Developer", "Engineering", 55m, "USD", PayBasis.Hourly, WorkerStatus.Active, new DateOnly(2025, 7, 7), manager.Id);
        Add(WorkerType.EorEmployee, "Grace", "Lim", "SG", "Data Analyst", "Data", 96_000m, "SGD", PayBasis.Annual, WorkerStatus.Onboarding, new DateOnly(2026, 12, 1));
        Add(WorkerType.EorEmployee, "Daniel", "Ortiz", "MX", "Support Specialist", "Customer Success", 480_000m, "MXN", PayBasis.Annual, WorkerStatus.Draft, new DateOnly(2027, 1, 11));
        return Task.CompletedTask;
    }
}
