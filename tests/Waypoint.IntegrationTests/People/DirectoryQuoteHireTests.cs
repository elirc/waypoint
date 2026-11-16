using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Common;
using Waypoint.Application.People;
using Waypoint.Domain.People;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.People;

[Collection("app")]
public sealed class DirectoryTests(WaypointFactory factory)
{
    [Fact]
    public async Task Directory_lists_searches_and_filters_workers()
    {
        var org = await factory.CreateOrgAsync();
        var german = await factory.AddWorkerAsync(org, country: "DE", withLogin: false);
        var japanese = await factory.AddWorkerAsync(org, country: "JP", amount: 9_000_000m, withLogin: false);
        var contractor = await factory.AddWorkerAsync(org, WorkerType.Contractor, country: "ES", status: WorkerStatus.Draft, withLogin: false);
        var hr = await factory.ClientForAsync(org.Hr);

        var all = (await hr.GetPageAsync("/people")).Text();
        Assert.Contains(german.FullName, all);
        Assert.Contains(japanese.FullName, all);
        Assert.Contains(contractor.FullName, all);

        var byCountry = (await hr.GetPageAsync("/people?country=JP")).Text();
        Assert.Contains(japanese.FullName, byCountry);
        Assert.DoesNotContain(german.FullName, byCountry);

        var byTypeAndStatus = (await hr.GetPageAsync("/people?type=Contractor&status=Draft")).Text();
        Assert.Contains(contractor.FullName, byTypeAndStatus);
        Assert.DoesNotContain(german.FullName, byTypeAndStatus);

        var bySearch = (await hr.GetPageAsync($"/people?search={german.FullName.Split(' ')[1].ToUpperInvariant()}")).Text(); // case-insensitive
        Assert.Contains(german.Email, bySearch);
        Assert.DoesNotContain(japanese.Email, bySearch);

        // A wildcard typed by a user is a literal character, and junk filters are ignored rather than crashing.
        Assert.Contains("No one matches", (await hr.GetPageAsync("/people?search=%25")).Text());
        Assert.Contains(german.FullName, (await hr.GetPageAsync("/people?status=NotAStatus&page=1")).Text());
    }

    [Fact]
    public async Task Api_list_is_paged_and_stably_ordered()
    {
        var org = await factory.CreateOrgAsync();
        for (var i = 0; i < 5; i++)
        {
            await factory.AddWorkerAsync(org, withLogin: false);
        }

        var hr = await factory.ClientForAsync(org.Hr);
        var first = await (await hr.GetAsync("/api/v1/workers?pageSize=2&page=1")).ReadJsonAsync<PagedResult<WorkerListItemDto>>();
        var second = await (await hr.GetAsync("/api/v1/workers?pageSize=2&page=2")).ReadJsonAsync<PagedResult<WorkerListItemDto>>();
        var huge = await (await hr.GetAsync("/api/v1/workers?pageSize=100000")).ReadJsonAsync<PagedResult<WorkerListItemDto>>();

        Assert.Equal(5, first.TotalCount);
        Assert.Equal(2, first.Items.Count);
        Assert.Empty(first.Items.Select(w => w.Id).Intersect(second.Items.Select(w => w.Id)));
        Assert.Equal(PageRequest.MaxPageSize, huge.PageSize); // nobody can ask for "everything"
    }

    [Fact]
    public async Task People_manager_sees_only_direct_reports_everywhere()
    {
        var org = await factory.CreateOrgAsync();
        var managerWorker = await factory.AddWorkerAsync(org, withLogin: false);
        var managerLogin = await factory.LinkStaffToWorkerAsync(org, org.Manager, managerWorker.WorkerId);
        var report = await factory.AddWorkerAsync(org, managerWorkerId: managerWorker.WorkerId, withLogin: false);
        var stranger = await factory.AddWorkerAsync(org, withLogin: false);
        var manager = await factory.ClientForAsync(managerLogin);

        var list = await (await manager.GetAsync("/api/v1/workers")).ReadJsonAsync<PagedResult<WorkerListItemDto>>();
        Assert.Equal([report.WorkerId], list.Items.Select(w => w.Id));

        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync($"/api/v1/workers/{report.WorkerId}")).StatusCode);
        // Not "forbidden": a manager must not even learn that the other worker exists.
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync($"/api/v1/workers/{stranger.WorkerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync($"/people/{stranger.WorkerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync($"/api/v1/workers/{stranger.WorkerId}/compensation")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync($"/api/v1/workers/{stranger.WorkerId}/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync($"/api/v1/workers/{stranger.WorkerId}/timeline")).StatusCode);

        var page = (await manager.GetPageAsync("/people")).Text();
        Assert.Contains(report.FullName, page);
        Assert.DoesNotContain(stranger.FullName, page);

        // Managers read; they do not see personal data and cannot change anything.
        var profile = await manager.GetJsonAsync($"/api/v1/workers/{report.WorkerId}");
        Assert.Equal(JsonValueKind.Null, profile.GetProperty("personalDetails").ValueKind);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PutJsonAsync($"/api/v1/workers/{report.WorkerId}", new { firstName = "X", lastName = "Y", email = "x@example.test", jobTitle = "Z" })).StatusCode);
    }

    [Fact]
    public async Task A_people_manager_without_a_worker_record_sees_nobody()
    {
        var org = await factory.CreateOrgAsync();
        await factory.AddWorkerAsync(org, withLogin: false);
        var manager = await factory.ClientForAsync(org.Manager);

        var list = await (await manager.GetAsync("/api/v1/workers")).ReadJsonAsync<PagedResult<WorkerListItemDto>>();

        Assert.Empty(list.Items);
        Assert.Contains("No direct reports yet", (await manager.GetPageAsync("/people")).Text());
    }

    [Fact]
    public async Task Another_organizations_worker_is_a_404_on_every_route()
    {
        var mine = await factory.CreateOrgAsync();
        var theirs = await factory.CreateOrgAsync();
        var foreign = await factory.AddWorkerAsync(theirs, withLogin: false);
        var hr = await factory.ClientForAsync(mine.Hr);

        Assert.Equal(HttpStatusCode.NotFound, (await hr.GetAsync($"/api/v1/workers/{foreign.WorkerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await hr.GetAsync($"/people/{foreign.WorkerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await hr.GetAsync($"/people/{foreign.WorkerId}/edit")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await hr.PostAsync($"/api/v1/workers/{foreign.WorkerId}/onboarding", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await hr.PostAsync($"/api/v1/workers/{foreign.WorkerId}/activate", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await hr.PostJsonAsync($"/api/v1/workers/{foreign.WorkerId}/compensation", new { amount = 1, effectiveFrom = PeopleSupport.Today.Iso(), reason = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await hr.DeleteAsync($"/api/v1/workers/{foreign.WorkerId}/offboarding")).StatusCode);
        Assert.DoesNotContain(foreign.FullName, (await hr.GetPageAsync("/people")).Text());
    }

    [Fact]
    public async Task Workers_cannot_use_the_staff_api_or_pages()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org);
        var client = await factory.ClientForAsync(worker.Login!);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/workers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/workers/{worker.WorkerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/contracts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/quotes")).StatusCode);
        foreach (var url in new[] { "/people", $"/people/{worker.WorkerId}", "/hire", "/onboarding", "/contracts", "/compliance", "/tools/cost-calculator" })
        {
            Assert.StartsWith("/forbidden", (await client.GetAsync(url)).RedirectPath());
        }
    }

    [Fact]
    public async Task Editing_a_worker_saves_audits_and_validates()
    {
        var org = await factory.CreateOrgAsync();
        var boss = await factory.AddWorkerAsync(org, withLogin: false);
        var worker = await factory.AddWorkerAsync(org, withLogin: false);
        var other = await factory.AddWorkerAsync(org, withLogin: false);
        var hr = await factory.ClientForAsync(org.Hr);

        var location = await hr.PostFormExpectingRedirectAsync($"/people/{worker.WorkerId}/edit", "edit-worker", new()
        {
            ["Input.FirstName"] = "Renamed", ["Input.LastName"] = "Person", ["Input.Email"] = worker.Email, ["Input.JobTitle"] = "Staff Engineer", ["Input.Department"] = "Platform", ["Input.ManagerWorkerId"] = boss.WorkerId.ToString(),
        });

        Assert.Equal($"/people/{worker.WorkerId}", location);
        var saved = await factory.WorkerAsync(org, worker.WorkerId);
        Assert.Equal(("Renamed Person", "Staff Engineer", "Platform", boss.WorkerId), (saved.FullName, saved.JobTitle, saved.Department, saved.ManagerWorkerId!.Value));
        Assert.Contains("Updated Renamed Person", (await hr.GetPageAsync($"/people/{worker.WorkerId}?tab=timeline")).Text());

        var duplicate = await hr.PostFormAsync($"/people/{worker.WorkerId}/edit", "edit-worker", new()
        {
            ["Input.FirstName"] = "", ["Input.LastName"] = "Person", ["Input.Email"] = other.Email, ["Input.JobTitle"] = "Staff Engineer",
        });
        var errors = await duplicate.ErrorsAsync();
        Assert.Contains(errors, e => e.Contains("First name is required"));
        Assert.Contains(errors, e => e.Contains("already uses this email"));

        // boss → worker would close the loop worker → boss → worker.
        var loop = await hr.PutJsonAsync($"/api/v1/workers/{boss.WorkerId}", new { firstName = "Test", lastName = "Boss", email = boss.Email, jobTitle = "Lead", managerWorkerId = worker.WorkerId });
        Assert.Equal(["managerWorkerId"], await loop.ProblemFieldsAsync());
    }

    [Fact]
    public async Task Finance_can_read_workers_but_not_change_them()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, withLogin: false);
        var finance = await factory.ClientForAsync(org.Finance);

        Assert.Equal(HttpStatusCode.OK, (await finance.GetAsync($"/people/{worker.WorkerId}")).StatusCode);
        Assert.StartsWith("/forbidden", (await finance.GetAsync($"/people/{worker.WorkerId}/edit")).RedirectPath());
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostJsonAsync("/api/v1/workers", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostAsync($"/api/v1/workers/{worker.WorkerId}/onboarding", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/compensation", new { amount = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await finance.PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/offboarding", new { })).StatusCode);
    }

    [Fact]
    public async Task Country_guides_render_for_staff_and_the_api_serves_the_catalogue()
    {
        var org = await factory.CreateOrgAsync();
        var manager = await factory.ClientForAsync(org.Manager);

        Assert.Contains("Japan", (await manager.GetPageAsync("/countries")).Text());
        var guide = (await manager.GetPageAsync("/countries/jp")).Text();
        Assert.Contains("Hiring in Japan", guide);
        Assert.Contains("Employees' pension", guide);
        Assert.Contains("Work authorization", guide);
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync("/countries/ZZ")).StatusCode);

        var list = await manager.GetJsonAsync("/api/v1/countries");
        Assert.Equal(15, list.GetArrayLength());
        var germany = await manager.GetJsonAsync("/api/v1/countries/DE");
        Assert.Equal("EUR", germany.GetProperty("summary").GetProperty("currency").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await manager.GetAsync("/api/v1/countries/ZZ")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await factory.NewClient().GetAsync("/api/v1/countries")).StatusCode);
    }

    [Fact]
    public async Task Dashboards_show_people_numbers_to_staff_and_tasks_to_workers()
    {
        var org = await factory.CreateOrgAsync();
        await factory.AddWorkerAsync(org, withLogin: false);
        var hr = await factory.ClientForAsync(org.Hr);
        var (_, worker) = await factory.HireAndInviteAsync(hr);

        var staff = (await hr.GetPageAsync("/dashboard")).Text();
        Assert.Contains("Active workers 1", staff);
        Assert.Contains("Onboarding 1", staff);

        var portal = (await worker.GetPageAsync("/me")).Text();
        Assert.Contains("Complete personal details", portal);
        Assert.Contains("Add bank details", portal);
        Assert.Contains("Sign the agreement", portal);
        Assert.Contains("Upload documents", portal);
    }
}

[Collection("app")]
public sealed class QuoteTests(WaypointFactory factory)
{
    [Fact]
    public async Task Calculation_uses_the_organizations_billing_currency_and_states_the_rate()
    {
        var org = await factory.CreateOrgAsync(billingCurrency: "GBP");
        var finance = await factory.ClientForAsync(org.Finance);

        var quote = await (await finance.PostJsonAsync("/api/v1/quotes/calculate", new { countryCode = "DE", annualGross = 60000 })).ReadJsonAsync<JsonElement>();
        var estimate = quote.GetProperty("estimate");

        Assert.Equal("GBP", estimate.GetProperty("billingCurrency").GetString());
        Assert.Equal(13_290m, estimate.GetProperty("annualContributions").GetProperty("amount").GetDecimal());
        Assert.Equal(73_290m, estimate.GetProperty("annualEmploymentCost").GetProperty("amount").GetDecimal());
        Assert.Equal("GBP", estimate.GetProperty("totalMonthlyBilling").GetProperty("currency").GetString());
        Assert.False(quote.GetProperty("fxIsCustom").GetBoolean());
        Assert.InRange(estimate.GetProperty("fxRate").GetDecimal(), 0.80m, 0.90m); // EUR→GBP reference rate

        var page = (await finance.GetPageAsync("/tools/cost-calculator?country=DE&salary=60,000")).Text();
        Assert.Contains("73,290.00 EUR", page);
        Assert.Contains("Exchange rate: 1 EUR =", page);
        Assert.Contains("indicative rate as of", page);
        Assert.DoesNotContain("Save this quote", page); // finance may calculate, not save
    }

    [Fact]
    public async Task Invalid_calculations_report_each_field()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);

        var response = await hr.PostJsonAsync("/api/v1/quotes/calculate", new { countryCode = "ZZ", annualGross = -1, billingCurrency = "XXX", customFxRate = 0 });

        Assert.Equal(["annualGross", "billingCurrency", "countryCode", "customFxRate"], await response.ProblemFieldsAsync());
        Assert.Contains("Please fix the highlighted fields", (await hr.GetPageAsync("/tools/cost-calculator?country=DE&salary=abc")).Text());
    }

    [Fact]
    public async Task A_quote_is_saved_from_the_page_and_keeps_a_small_fx_rate_exactly()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);

        var location = await hr.PostFormExpectingRedirectAsync("/tools/cost-calculator?country=NG&salary=21600000", "save-quote", new() { ["Save.Label"] = "Customer success lead, Lagos" });

        Assert.StartsWith("/tools/cost-calculator?quote=", location);
        var page = (await hr.GetPageAsync(location)).Text();
        Assert.Contains("Saved quote — Customer success lead, Lagos", page);
        Assert.Contains("1 NGN = 0.00065 USD", page); // decimal(19,4) would have stored 0.0007

        var list = await (await hr.GetAsync("/api/v1/quotes")).ReadJsonAsync<PagedResult<QuoteDto>>();
        var saved = Assert.Single(list.Items);
        Assert.Equal(0.00065m, saved.FxRate);
        Assert.Equal(4, saved.Lines.Count);
        Assert.Equal(saved.AnnualEmploymentCost.Amount - saved.AnnualGross.Amount, saved.Lines.Sum(l => l.Amount));
    }

    [Fact]
    public async Task A_custom_rate_is_recorded_as_custom()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);

        var saved = await (await hr.PostJsonAsync("/api/v1/quotes", new { label = "Designer, Tokyo", countryCode = "JP", annualGross = 9_200_000, customFxRate = 0.007 })).ReadJsonAsync<QuoteDto>();

        Assert.True(saved.FxIsCustom);
        Assert.Equal(0.007m, saved.FxRate);
        Assert.Equal(decimal.Truncate(saved.AnnualEmploymentCost.Amount), saved.AnnualEmploymentCost.Amount); // whole yen
        Assert.Equal(Math.Round(10_512_180m * 0.007m, 2) + 7_188m, saved.TotalAnnualBilling.Amount);
    }

    [Fact]
    public async Task Saving_needs_workers_manage_and_quotes_are_tenant_scoped()
    {
        var org = await factory.CreateOrgAsync();
        var other = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var manager = await factory.ClientForAsync(org.Manager);
        var otherHr = await factory.ClientForAsync(other.Hr);
        var saved = await (await hr.PostJsonAsync("/api/v1/quotes", new { label = "Engineer, Berlin", countryCode = "DE", annualGross = 78000 })).ReadJsonAsync<QuoteDto>();

        Assert.Equal(HttpStatusCode.OK, (await manager.PostJsonAsync("/api/v1/quotes/calculate", new { countryCode = "DE", annualGross = 78000 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostJsonAsync("/api/v1/quotes", new { label = "x", countryCode = "DE", annualGross = 78000 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync("/api/v1/quotes")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherHr.GetAsync($"/api/v1/quotes/{saved.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherHr.GetAsync($"/tools/cost-calculator?quote={saved.Id}")).StatusCode);
        Assert.Empty((await (await otherHr.GetAsync("/api/v1/quotes")).ReadJsonAsync<PagedResult<QuoteDto>>()).Items);
    }

    [Fact]
    public async Task A_quote_becomes_a_hire_and_is_marked_converted()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var quote = await (await hr.PostJsonAsync("/api/v1/quotes", new { label = "Engineer, Berlin", countryCode = "DE", annualGross = 78000 })).ReadJsonAsync<QuoteDto>();

        var wizard = await hr.PostFormExpectingRedirectAsync("/tools/cost-calculator", $"hire-row-{quote.Id}", []);

        // Country and salary came from the quote, so the wizard opens on the person step.
        var step2 = await hr.GetPageAsync(wizard);
        Assert.NotNull(step2.QuerySelector("input[name='Person.FirstName']"));
        var email = $"quoted-{Guid.NewGuid():N}@example.test";
        await hr.PostFormExpectingRedirectAsync(wizard, "person", new() { ["Person.FirstName"] = "Quinn", ["Person.LastName"] = "Quoted", ["Person.Email"] = email, ["Person.JobTitle"] = "Engineer" });
        Assert.Equal("78000", (await hr.GetPageAsync(wizard + "?step=3")).QuerySelector("input[name='Comp.Amount']")!.GetAttribute("value"));
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=3", "compensation", new() { ["Comp.Amount"] = "78000", ["Comp.StartDate"] = PeopleSupport.Today.AddDays(21).Iso() });
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=4", "terms", new() { ["Terms.ProbationDays"] = "90", ["Terms.NoticePeriodDays"] = "30", ["Terms.PaidLeaveDays"] = "25" });
        var profile = await hr.PostFormExpectingRedirectAsync(wizard + "?step=5", "complete", []);

        var after = await (await hr.GetAsync($"/api/v1/quotes/{quote.Id}")).ReadJsonAsync<QuoteDto>();
        Assert.Equal(QuoteStatus.Converted, after.Status);
        Assert.Equal($"/people/{after.ConvertedWorkerId}", profile);

        // A converted quote is history: it cannot be archived away.
        Assert.Null((await hr.GetPageAsync("/tools/cost-calculator")).QuerySelector($"input[name='_handler'][value='archive-{quote.Id}']"));
    }
}

[Collection("app")]
public sealed class HireTests(WaypointFactory factory)
{
    [Fact]
    public async Task The_guided_flow_saves_each_step_resumes_and_creates_worker_contract_and_history()
    {
        var org = await factory.CreateOrgAsync();
        var manager = await factory.AddWorkerAsync(org, withLogin: false);
        var hr = await factory.ClientForAsync(org.Hr);
        var email = $"aiko-{Guid.NewGuid():N}@example.test";
        var start = PeopleSupport.Today.AddDays(28);

        var wizard = (await hr.PostFormAsync("/hire", "start-hire", [])).RedirectPath();
        Assert.Equal(wizard + "?step=2", await hr.PostFormExpectingRedirectAsync(wizard, "basics", new() { ["Basics.Type"] = "EorEmployee", ["Basics.CountryCode"] = "JP" }));
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=2", "person", new()
        {
            ["Person.FirstName"] = "Aiko", ["Person.LastName"] = "Tanaka", ["Person.Email"] = email, ["Person.JobTitle"] = "Product Designer", ["Person.Department"] = "Design", ["Person.ManagerWorkerId"] = manager.WorkerId.ToString(),
        });

        // Leave and come back: the draft is listed, and opening it lands on the furthest step reached.
        Assert.Contains("Aiko Tanaka", (await hr.GetPageAsync("/hire")).Text());
        Assert.NotNull((await hr.GetPageAsync(wizard)).QuerySelector("input[name='Comp.Amount']"));
        // A later step cannot be opened by editing the URL.
        Assert.Null((await hr.GetPageAsync(wizard + "?step=5")).QuerySelector("input[name='_handler'][value='complete']"));

        await hr.PostFormExpectingRedirectAsync(wizard + "?step=3", "compensation", new() { ["Comp.Amount"] = "9,200,000", ["Comp.StartDate"] = start.Iso() });
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=4", "terms", new() { ["Terms.ProbationDays"] = "90", ["Terms.NoticePeriodDays"] = "30", ["Terms.PaidLeaveDays"] = "12" });
        var review = (await hr.GetPageAsync(wizard + "?step=5")).Text();
        Assert.Contains("9,200,000 JPY per year", review);
        Assert.Contains("Estimated cost", review);
        var profile = await hr.PostFormExpectingRedirectAsync(wizard + "?step=5", "complete", []);

        var workerId = Guid.Parse(profile["/people/".Length..]);
        var worker = await factory.WorkerAsync(org, workerId);
        Assert.Equal((WorkerStatus.Draft, "JP", "JPY", 9_200_000m, start, manager.WorkerId), (worker.Status, worker.CountryCode, worker.Compensation.Currency, worker.Compensation.Amount, worker.StartDate!.Value, worker.ManagerWorkerId!.Value));
        var contract = await factory.ContractAsync(org, workerId);
        Assert.Equal((ContractStatus.Draft, ContractKind.Employment, 1, 90, 30, 12), (contract.Status, contract.Kind, contract.CurrentVersion, contract.ProbationDays, contract.NoticePeriodDays, contract.PaidLeaveDays));
        var history = await hr.GetJsonAsync($"/api/v1/workers/{workerId}/compensation");
        Assert.True(history[0].GetProperty("isInitial").GetBoolean());
        var body = (await hr.GetPageAsync($"/contracts/{contract.Id}")).Text();
        Assert.Contains("9,200,000 JPY", body);
        Assert.Contains("12 days of paid annual leave", body);
        Assert.DoesNotContain("Aiko Tanaka", (await hr.GetPageAsync("/hire")).Text()); // no longer "in progress"
        var events = await factory.EventsAsync(org);
        Assert.Equal(2, events.Count(e => e == "worker.created")); // the manager added in Arrange, and the hire
        Assert.DoesNotContain(events, e => e.StartsWith("contract.", StringComparison.Ordinal)); // a draft agreement announces nothing
    }

    [Fact]
    public async Task Terms_are_checked_against_the_countrys_statutory_limits()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var wizard = (await hr.PostFormAsync("/hire", "start-hire", [])).RedirectPath();
        await hr.PostFormExpectingRedirectAsync(wizard, "basics", new() { ["Basics.Type"] = "EorEmployee", ["Basics.CountryCode"] = "DE" });
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=2", "person", new() { ["Person.FirstName"] = "Lukas", ["Person.LastName"] = "Weber", ["Person.Email"] = $"lw-{Guid.NewGuid():N}@example.test", ["Person.JobTitle"] = "Engineer" });
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=3", "compensation", new() { ["Comp.Amount"] = "60000", ["Comp.StartDate"] = PeopleSupport.Today.AddDays(20).Iso() });

        var response = await hr.PostFormAsync(wizard + "?step=4", "terms", new() { ["Terms.ProbationDays"] = "365", ["Terms.NoticePeriodDays"] = "7", ["Terms.PaidLeaveDays"] = "10" });

        var errors = await response.ErrorsAsync();
        Assert.Contains(errors, e => e.Contains("probation period of at most 180 days"));
        Assert.Contains(errors, e => e.Contains("at least 28 days of notice"));
        Assert.Contains(errors, e => e.Contains("at least 20 days of paid leave"));
        // What the user typed is still in the form.
        Assert.Equal("365", (await response.ReadPageAsync()).QuerySelector("input[name='Terms.ProbationDays']")!.GetAttribute("value"));
    }

    [Fact]
    public async Task Compensation_step_rejects_a_past_start_date_and_a_non_number()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var wizard = (await hr.PostFormAsync("/hire", "start-hire", [])).RedirectPath();
        await hr.PostFormExpectingRedirectAsync(wizard, "basics", new() { ["Basics.Type"] = "Contractor", ["Basics.CountryCode"] = "ES" });
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=2", "person", new() { ["Person.FirstName"] = "Sofia", ["Person.LastName"] = "Marin", ["Person.Email"] = $"sm-{Guid.NewGuid():N}@example.test", ["Person.JobTitle"] = "Designer" });

        var response = await hr.PostFormAsync(wizard + "?step=3", "compensation", new() { ["Comp.Amount"] = "lots", ["Comp.Currency"] = "EUR", ["Comp.PayBasis"] = "Monthly", ["Comp.StartDate"] = PeopleSupport.Today.AddDays(-1).Iso() });

        var errors = await response.ErrorsAsync();
        Assert.Contains(errors, e => e.Contains("amount greater than zero"));
        Assert.Contains(errors, e => e.Contains("cannot be in the past"));
    }

    [Fact]
    public async Task Api_hire_reports_every_problem_at_once_and_creates_contractors()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);

        var invalid = await hr.PostJsonAsync("/api/v1/workers", new { type = "EorEmployee", countryCode = "DE", firstName = "", email = "nope", compensationAmount = 0, compensationCurrency = "USD", noticePeriodDays = 3 });
        Assert.Equal(["compensationAmount", "compensationCurrency", "email", "firstName", "jobTitle", "lastName", "noticePeriodDays", "startDate"], await invalid.ProblemFieldsAsync());

        var contractor = await hr.HireAsync("ES", 4_800m, WorkerType.Contractor);
        var contract = await factory.ContractAsync(org, contractor.WorkerId);
        Assert.Equal((ContractKind.Contractor, 0, 0), (contract.Kind, contract.ProbationDays, contract.PaidLeaveDays));
        Assert.Contains("Independent contractor agreement", (await hr.GetPageAsync($"/contracts/{contract.Id}")).Text());

        var misclassified = await hr.PostJsonAsync("/api/v1/workers", new
        {
            type = "Contractor", countryCode = "ES", firstName = "A", lastName = "B", email = $"c-{Guid.NewGuid():N}@example.test", jobTitle = "Designer",
            compensationAmount = 100, compensationCurrency = "EUR", payBasis = "Annual", startDate = PeopleSupport.Today.AddDays(5).Iso(), paidLeaveDays = 20, scopeOfWork = "Design",
        });
        Assert.Equal(["paidLeaveDays", "payBasis"], await misclassified.ProblemFieldsAsync());
    }

    [Fact]
    public async Task The_same_email_cannot_be_hired_twice()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var first = await hr.HireAsync();

        var again = await hr.PostJsonAsync("/api/v1/workers", new { type = "EorEmployee", countryCode = "DE", firstName = "Dup", lastName = "Licate", email = first.Email.ToUpperInvariant(), jobTitle = "Engineer", compensationAmount = 50000, startDate = PeopleSupport.Today.AddDays(9).Iso() });

        Assert.Equal(["email"], await again.ProblemFieldsAsync());
    }

    [Fact]
    public async Task Completing_a_draft_twice_creates_one_worker()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var wizard = (await hr.PostFormAsync("/hire", "start-hire", [])).RedirectPath();
        await hr.PostFormExpectingRedirectAsync(wizard, "basics", new() { ["Basics.Type"] = "EorEmployee", ["Basics.CountryCode"] = "GB" });
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=2", "person", new() { ["Person.FirstName"] = "Emily", ["Person.LastName"] = "Once", ["Person.Email"] = $"once-{Guid.NewGuid():N}@example.test", ["Person.JobTitle"] = "Manager" });
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=3", "compensation", new() { ["Comp.Amount"] = "98000", ["Comp.StartDate"] = PeopleSupport.Today.AddDays(20).Iso() });
        await hr.PostFormExpectingRedirectAsync(wizard + "?step=4", "terms", new() { ["Terms.ProbationDays"] = "90", ["Terms.NoticePeriodDays"] = "30", ["Terms.PaidLeaveDays"] = "28" });

        // Two browser tabs both showing the review step: load both forms first, then submit both.
        var tabA = await hr.GetPageAsync(wizard + "?step=5");
        var token = tabA.QuerySelector("form input[name='__RequestVerificationToken']")!.GetAttribute("value")!;
        FormUrlEncodedContent Submit() => new([new("__RequestVerificationToken", token), new("_handler", "complete")]);
        var first = await hr.PostAsync(wizard + "?step=5", Submit());
        var second = await hr.PostAsync(wizard + "?step=5", Submit());

        Assert.Equal(HttpStatusCode.Found, first.StatusCode);
        Assert.NotEqual(HttpStatusCode.Found, second.StatusCode);
        Assert.Equal(1, await factory.DbAsync(org, db => db.Set<Worker>().CountAsync()));
        Assert.Equal(1, await factory.DbAsync(org, db => db.Set<Contract>().CountAsync()));
    }

    [Fact]
    public async Task Hire_drafts_are_tenant_scoped_and_need_workers_manage()
    {
        var org = await factory.CreateOrgAsync();
        var other = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var wizard = (await hr.PostFormAsync("/hire", "start-hire", [])).RedirectPath();

        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.ClientForAsync(other.Hr)).GetAsync(wizard)).StatusCode);
        Assert.StartsWith("/forbidden", (await (await factory.ClientForAsync(org.Finance)).GetAsync("/hire")).RedirectPath());
        Assert.StartsWith("/forbidden", (await (await factory.ClientForAsync(org.Manager)).GetAsync(wizard)).RedirectPath());

        await hr.PostFormExpectingRedirectAsync("/hire", $"discard-{wizard["/hire/".Length..]}", []);
        Assert.Contains("No hires in progress", (await hr.GetPageAsync("/hire")).Text());
        Assert.Contains("discarded", (await hr.GetPageAsync(wizard)).Text());
        Assert.Equal(0, await factory.DbAsync(org, db => db.Set<AuditEntry>().CountAsync(a => a.Action == "worker.hired")));
    }
}
