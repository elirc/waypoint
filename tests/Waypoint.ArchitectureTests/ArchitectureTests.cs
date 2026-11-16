using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using NetArchTest.Rules;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Common;
using Waypoint.Infrastructure.Persistence;
using Waypoint.Web.Api;

namespace Waypoint.ArchitectureTests;

/// <summary>
/// Fitness functions: the rules of the codebase, executable. When an agent (or a person) breaks a rule,
/// the build says so — nobody has to remember it in review.
/// </summary>
public sealed class ArchitectureTests
{
    private static readonly Assembly Domain = typeof(Entity).Assembly;
    private static readonly Assembly Application = typeof(IUseCase).Assembly;
    private static readonly Assembly Infrastructure = typeof(AppDbContext).Assembly;
    private static readonly Assembly Web = typeof(IEndpointModule).Assembly;

    [Fact]
    public void Domain_depends_on_nothing_but_the_base_class_library()
    {
        var result = Types.InAssembly(Domain).ShouldNot()
            .HaveDependencyOnAny("Waypoint.Application", "Waypoint.Infrastructure", "Waypoint.Web", "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore")
            .GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void Application_does_not_know_about_infrastructure_or_the_web()
    {
        var result = Types.InAssembly(Application).ShouldNot()
            .HaveDependencyOnAny("Waypoint.Infrastructure", "Waypoint.Web", "Microsoft.AspNetCore", "Npgsql")
            .GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void Infrastructure_does_not_depend_on_the_web_project()
    {
        var result = Types.InAssembly(Infrastructure).ShouldNot().HaveDependencyOn("Waypoint.Web").GetResult();

        Assert.True(result.IsSuccessful, Describe(result));
    }

    [Fact]
    public void Use_cases_are_sealed_and_live_in_the_application_layer()
    {
        var useCases = AllTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IUseCase).IsAssignableFrom(t)).ToList();

        Assert.NotEmpty(useCases);
        Assert.All(useCases, t => Assert.True(t.IsSealed && t.Assembly == Application, $"{t.FullName} must be a sealed class in Waypoint.Application."));
    }

    [Fact]
    public void Every_routable_page_declares_who_may_see_it()
    {
        var pages = Web.GetTypes().Where(t => t.GetCustomAttributes<RouteAttribute>().Any()).ToList();

        Assert.NotEmpty(pages);
        var undeclared = pages.Where(t => !t.GetCustomAttributes<AuthorizeAttribute>(true).Any() && !t.GetCustomAttributes<AllowAnonymousAttribute>(true).Any())
            .Select(t => t.FullName).ToList();
        Assert.True(undeclared.Count == 0, "Pages without [Authorize] or [AllowAnonymous]: " + string.Join(", ", undeclared));
    }

    [Fact]
    public void Every_entity_is_mapped_and_every_tenant_entity_is_filtered()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=unused;Database=unused") // the model is built without connecting
            .UseSnakeCaseNamingConvention()
            .Options;
        using var db = new AppDbContext(options, new NoTenant(), TimeProvider.System);
        var mapped = db.Model.GetEntityTypes().ToDictionary(e => e.ClrType);

        var entities = Domain.GetTypes().Where(t => t is { IsClass: true, IsAbstract: false } && typeof(Entity).IsAssignableFrom(t)).ToList();
        var unmapped = entities.Where(t => !mapped.ContainsKey(t)).Select(t => t.Name).ToList();
        Assert.True(unmapped.Count == 0, "Entities without an IEntityTypeConfiguration: " + string.Join(", ", unmapped));

        var unfiltered = mapped.Values
            .Where(e => typeof(ITenantScoped).IsAssignableFrom(e.ClrType) && e.GetRootType().GetDeclaredQueryFilters().Count == 0)
            .Select(e => e.ClrType.Name).ToList();
        Assert.True(unfiltered.Count == 0, "Tenant-scoped entities without a query filter: " + string.Join(", ", unfiltered));

        var badTables = mapped.Values.Where(e => !e.IsOwned() && e.GetTableName() is { } name && name != name.ToLowerInvariant()).Select(e => e.GetTableName()).ToList();
        Assert.True(badTables.Count == 0, "Tables must be snake_case: " + string.Join(", ", badTables));
    }

    [Fact]
    public void Domain_code_never_reads_the_ambient_clock()
    {
        // Time is an input: domain methods take 'now'/'today' as parameters so behaviour is testable and timezone-proof.
        var offenders = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "src", "Waypoint.Domain"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Where(f => System.Text.RegularExpressions.Regex.IsMatch(File.ReadAllText(f), @"Date(Time|TimeOffset|Only)\.(Now|UtcNow|Today)\b|TimeProvider\.System"))
            .Select(Path.GetFileName).ToList();

        Assert.True(offenders.Count == 0, "Ambient clock used in: " + string.Join(", ", offenders));
    }

    private static IEnumerable<Type> AllTypes() => new[] { Domain, Application, Infrastructure, Web }.SelectMany(a => a.GetTypes());

    private static string Describe(TestResult result) =>
        "Offending types: " + string.Join(", ", result.FailingTypeNames ?? []);

    private static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Waypoint.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Could not locate the repository root.");
    }

    private sealed class NoTenant : ITenantContext
    {
        public Guid? OrganizationId => null;

        public IDisposable Use(Guid organizationId) => throw new NotSupportedException();
    }
}
