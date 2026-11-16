using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Waypoint.Application.Abstractions;
using Waypoint.Application.People;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;

namespace Waypoint.Infrastructure.People;

/// <summary>
/// Renders agreements from plain-text templates. The output is deliberately plain text with a tiny convention
/// ("# " starts a heading, a blank line ends a paragraph): nothing in it is ever interpreted as HTML, so worker
/// names and job titles cannot inject markup, and the text that is hashed is exactly the text that is shown.
/// ILLUSTRATIVE WORDING — not legal advice. A real EOR maintains reviewed templates per country and language.
/// </summary>
public sealed class TemplateContractRenderer : IContractRenderer, IScoped
{
    /// <summary>Bump the suffix whenever the wording changes; existing versions keep the key they were rendered with.</summary>
    public const string EmploymentTemplate = "employment-v1";
    public const string ContractorTemplate = "contractor-v1";

    public RenderedContract Render(ContractDocumentData data) => data.Kind == ContractKind.Employment
        ? new RenderedContract(EmploymentTemplate, Employment(data))
        : new RenderedContract(ContractorTemplate, Contractor(data));

    private static string Employment(ContractDocumentData d)
    {
        var country = CountryCatalog.Find(d.CountryCode);
        var countryName = country?.Name ?? d.CountryCode;
        var text = new StringBuilder();
        text.AppendLine("# Employment agreement");
        text.AppendLine();
        text.AppendLine($"Version {d.VersionNumber}. This agreement is between Waypoint Employment ({countryName}), the local employing entity of Waypoint (the \"Employer\"), and {d.WorkerFullName} ({d.WorkerEmail}) (the \"Employee\").");
        text.AppendLine();
        text.AppendLine($"The Employee is engaged by the Employer and assigned to work for {d.ClientLegalName}{Address(d)} (the \"Client\"), which directs the Employee's day-to-day work.");
        text.AppendLine();
        text.AppendLine("# 1. Role and start date");
        text.AppendLine();
        text.AppendLine($"The Employee is employed as {d.JobTitle}, working from {countryName}. Employment begins on {Date(d.StartDate)}.");
        text.AppendLine();
        text.AppendLine("# 2. Compensation");
        text.AppendLine();
        text.AppendLine($"The gross annual salary is {d.Compensation}{Effective(d)}, paid {Frequency(country)} in arrears, less the taxes and social contributions the Employer must withhold by law.");
        if (country is { SalaryMonthsPerYear: > 12 })
        {
            text.AppendLine($"As is customary in {countryName}, the annual salary is paid in {country.SalaryMonthsPerYear} instalments.");
        }

        text.AppendLine();
        text.AppendLine("# 3. Working time and leave");
        text.AppendLine();
        text.AppendLine($"Standard working time is {Number(country?.StandardWeeklyHours ?? 40m)} hours a week. The Employee is entitled to {d.Terms.PaidLeaveDays} days of paid annual leave in each year, in addition to public holidays observed in {countryName}.");
        text.AppendLine();
        text.AppendLine("# 4. Probation");
        text.AppendLine();
        text.AppendLine(d.Terms.ProbationDays > 0
            ? $"The first {d.Terms.ProbationDays} days of employment are a probation period."
            : "There is no probation period.");
        text.AppendLine();
        text.AppendLine("# 5. Notice");
        text.AppendLine();
        text.AppendLine($"After probation, either party may end this agreement by giving {d.Terms.NoticePeriodDays} days of written notice, subject to the mandatory law of {countryName}.");
        text.AppendLine();
        text.AppendLine("# 6. Confidentiality and intellectual property");
        text.AppendLine();
        text.AppendLine("The Employee keeps the Client's and the Employer's confidential information secret during and after employment. Work created in the course of employment belongs to the Client to the fullest extent the law allows.");
        text.AppendLine();
        text.AppendLine("# 7. Governing law");
        text.AppendLine();
        text.AppendLine($"This agreement is governed by the law of {countryName}. Where a mandatory statutory right is more favourable to the Employee than a term above, the statutory right applies.");
        return text.ToString().ReplaceLineEndings("\n").TrimEnd();
    }

    private static string Contractor(ContractDocumentData d)
    {
        var countryName = CountryCatalog.Find(d.CountryCode)?.Name ?? d.CountryCode;
        var per = d.PayBasis == PayBasis.Hourly ? "per hour worked" : "per month";
        var text = new StringBuilder();
        text.AppendLine("# Independent contractor agreement");
        text.AppendLine();
        text.AppendLine($"Version {d.VersionNumber}. This agreement is between {d.ClientLegalName}{Address(d)} (the \"Client\") and {d.WorkerFullName} ({d.WorkerEmail}), an independent contractor based in {countryName} (the \"Contractor\").");
        text.AppendLine();
        text.AppendLine("# 1. Services");
        text.AppendLine();
        text.AppendLine($"The Contractor provides the following services as {d.JobTitle}, starting on {Date(d.StartDate)}:");
        text.AppendLine();
        text.AppendLine(string.IsNullOrWhiteSpace(d.Terms.ScopeOfWork) ? "Services as agreed in writing between the parties." : d.Terms.ScopeOfWork.Trim());
        text.AppendLine();
        text.AppendLine("# 2. Fees and invoicing");
        text.AppendLine();
        text.AppendLine($"The Client pays {d.Compensation} {per}{Effective(d)}. The Contractor submits invoices through Waypoint and is responsible for their own taxes and social contributions.");
        text.AppendLine();
        text.AppendLine("# 3. Independence");
        text.AppendLine();
        text.AppendLine("The Contractor decides how, when and where the services are performed, may work for other clients, and is not an employee of the Client or of Waypoint. No paid leave or other employment benefits arise under this agreement.");
        text.AppendLine();
        text.AppendLine("# 4. Term and termination");
        text.AppendLine();
        text.AppendLine(d.Terms.NoticePeriodDays > 0
            ? $"Either party may end this agreement by giving {d.Terms.NoticePeriodDays} days of written notice."
            : "Either party may end this agreement at any time by written notice.");
        text.AppendLine();
        text.AppendLine("# 5. Confidentiality and intellectual property");
        text.AppendLine();
        text.AppendLine("The Contractor keeps the Client's confidential information secret. On payment, the deliverables created under this agreement belong to the Client.");
        return text.ToString().ReplaceLineEndings("\n").TrimEnd();
    }

    private static string Address(ContractDocumentData d) => string.IsNullOrWhiteSpace(d.ClientAddress) ? "" : $", {d.ClientAddress}";

    private static string Effective(ContractDocumentData d) => d.CompensationEffectiveFrom is { } from ? $" with effect from {Date(from)}" : "";

    private static string Date(DateOnly? date) => date is { } value ? value.ToString("d MMMM yyyy", CultureInfo.InvariantCulture) : "a date to be agreed in writing";

    private static string Number(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Frequency(CountryProfile? country) => country?.PayFrequency switch
    {
        PayFrequency.SemiMonthly => "twice a month",
        PayFrequency.BiWeekly => "every two weeks",
        _ => "monthly",
    };
}

/// <summary>
/// Encrypts bank identifiers with ASP.NET Core Data Protection (authenticated encryption, automatic key rotation).
/// The purpose string isolates these payloads: a cookie or antiforgery token can never be decrypted as a bank account.
/// PRODUCTION NOTE: the key ring must be persisted somewhere shared and backed up (database, blob store + KMS);
/// lose the keys and every stored account number is unreadable — which is why <see cref="Unprotect"/> returns null instead of throwing.
/// </summary>
public sealed class DataProtectionSensitiveDataProtector(IDataProtectionProvider provider) : ISensitiveDataProtector, IScoped
{
    private readonly IDataProtector _protector = provider.CreateProtector("Waypoint.People.BankDetails.v1");

    public string Protect(string plaintext) => _protector.Protect(plaintext);

    public string? Unprotect(string ciphertext)
    {
        try
        {
            return _protector.Unprotect(ciphertext);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

public sealed class PeopleJobOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>How often the daily work is attempted. It is idempotent, so "often" only costs a few cheap queries.</summary>
    public int IntervalMinutes { get; set; } = 30;
}

public sealed class PeopleInstaller : IModuleInstaller
{
    public void Install(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDataProtection();
        services.AddHostedService<PeopleJobsWorker>();
    }
}

/// <summary>
/// Runs <see cref="RunPeopleJobs"/> for every organization, on a timer. One scope (so one DbContext and one
/// transaction) per organization: a failure in one tenant's data is logged and does not stop the others.
/// Disabled in the "Testing" environment — tests call the use case directly with the date they want.
/// </summary>
public sealed class PeopleJobsWorker(IServiceScopeFactory scopeFactory, IConfiguration configuration, IHostEnvironment environment, TimeProvider clock, ILogger<PeopleJobsWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Read here, not in the installer: hosts may add configuration sources after services are registered.
        var options = configuration.GetSection("People:Jobs").Get<PeopleJobOptions>() ?? new PeopleJobOptions();
        if (!options.Enabled || environment.IsEnvironment("Testing"))
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1, options.IntervalMinutes)), clock);
        try
        {
            // Let startup (migrations, demo seeding) finish before the first pass.
            await Task.Delay(TimeSpan.FromSeconds(20), clock, stoppingToken);
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        List<Guid> organizationIds;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            organizationIds = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<Organization>().OrderBy(o => o.Id).Select(o => o.Id).ToListAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "People jobs could not list organizations");
            return;
        }

        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        foreach (var organizationId in organizationIds)
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                using var pin = scope.ServiceProvider.GetRequiredService<ITenantContext>().Use(organizationId);
                var result = await scope.ServiceProvider.GetRequiredService<RunPeopleJobs>().Handle(today, ct);
                if (result != new PeopleJobsResult(0, 0, 0, 0))
                {
                    logger.LogInformation("People jobs for {OrganizationId}: {Result}", organizationId, result);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "People jobs failed for organization {OrganizationId}", organizationId);
            }
        }
    }
}
