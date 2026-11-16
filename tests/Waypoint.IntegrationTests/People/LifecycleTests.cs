using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;
using Waypoint.Infrastructure.Persistence;
using Waypoint.Infrastructure.Seeding;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.People;

[Collection("app")]
public sealed class ComplianceTests(WaypointFactory factory)
{
    private static readonly DateOnly Today = PeopleSupport.Today;

    /// <summary>Gives a worker one requirement in each interesting state, straight through the domain model.</summary>
    private async Task SeedRequirementsAsync(TestOrg org, Guid workerId)
    {
        await factory.DbAsync(org, async db =>
        {
            var past = new DateTimeOffset(Today.AddDays(-200).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            DocumentRequirement Add(string type)
            {
                var requirement = DocumentRequirement.Create(org.OrganizationId, workerId, type);
                db.Set<DocumentRequirement>().Add(requirement);
                return requirement;
            }

            WorkerDocument Upload(DocumentRequirement requirement, DateOnly? expiresOn)
            {
                var document = WorkerDocument.Create(requirement, Guid.NewGuid(), "file.pdf", expiresOn, past, "Test Worker");
                db.Set<WorkerDocument>().Add(document);
                requirement.Submit(document.Id);
                return document;
            }

            void Approve(DocumentRequirement requirement, DateOnly? expiresOn)
            {
                var document = Upload(requirement, expiresOn);
                document.Approve(past, "Reviewer", expiresOn, Today.AddDays(-200));
                requirement.Approve(document.Id, expiresOn);
            }

            Approve(Add(DocumentTypes.GovernmentId), Today.AddDays(10)); // expiring soon
            Add(DocumentTypes.TaxId); // missing
            Upload(Add(DocumentTypes.ProofOfAddress), null); // in review
            Approve(Add(DocumentTypes.WorkAuthorization), Today.AddDays(-3)); // expired
            Add(DocumentTypes.EducationCertificate).Waive("Not needed for this role"); // waived: never an issue
            Approve(Add(DocumentTypes.BackgroundCheckConsent), null); // valid forever
            await db.SaveChangesAsync();
            return true;
        });
    }

    [Fact]
    public async Task Compliance_view_counts_and_tabs_agree_with_the_domain_rule()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE", withLogin: false);
        var draft = await factory.AddWorkerAsync(org, status: WorkerStatus.Draft, withLogin: false);
        await SeedRequirementsAsync(org, worker.WorkerId);
        await SeedRequirementsAsync(org, draft.WorkerId); // a draft worker's rows are not compliance issues yet
        var hr = await factory.ClientForAsync(org.Hr);

        var issues = (await hr.GetPageAsync("/compliance")).Text();
        Assert.Contains("To review 1", issues);
        Assert.Contains("Missing 1", issues);
        Assert.Contains("Expiring soon 1", issues);
        Assert.Contains("Expired 1", issues);
        Assert.DoesNotContain(draft.FullName, issues);
        Assert.DoesNotContain("Education certificate", issues);
        Assert.DoesNotContain("Background check consent", issues);

        // Each tab shows exactly the requirement that DocumentRequirement.Evaluate puts in that state.
        var expected = new Dictionary<string, (string Label, string Status)>
        {
            ["review"] = ("Proof of address", "In review"),
            ["missing"] = ("Tax identification", "Missing"),
            ["expiring"] = ("Government-issued ID", "Expiring soon"),
            ["expired"] = ("Work authorization", "Expired"),
        };
        foreach (var (tab, (label, status)) in expected)
        {
            var rows = (await hr.GetPageAsync($"/compliance?status={tab}")).QuerySelectorAll("tbody tr");
            var row = Assert.Single(rows);
            Assert.Contains(label, row.TextContent);
            Assert.Contains(status, row.TextContent);
        }

        Assert.Contains("in 10 days", (await hr.GetPageAsync("/compliance?status=expiring")).Text());
        Assert.Contains("3 days ago", (await hr.GetPageAsync("/compliance?status=expired")).Text());
        Assert.Contains("Nothing in this view", (await hr.GetPageAsync("/compliance?status=expired&country=JP")).Text());
    }

    [Fact]
    public async Task Expiry_reminders_go_out_once_per_stage()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org);
        await SeedRequirementsAsync(org, worker.WorkerId);

        var first = await factory.RunJobsAsync(org, Today); // 10 days left → the 30-day stage; 3 days overdue → the "expired" stage
        var again = await factory.RunJobsAsync(org, Today);
        var later = await factory.RunJobsAsync(org, Today.AddDays(4)); // 6 days left → the 7-day stage
        var afterExpiry = await factory.RunJobsAsync(org, Today.AddDays(11)); // the ID has now expired too
        var longAfter = await factory.RunJobsAsync(org, Today.AddDays(40));

        Assert.Equal(2, first.ExpiryNotices);
        Assert.Equal(0, again.ExpiryNotices);
        Assert.Equal(1, later.ExpiryNotices);
        Assert.Equal(1, afterExpiry.ExpiryNotices);
        Assert.Equal(0, longAfter.ExpiryNotices);

        var notifications = await factory.DbAsync(org, db => db.Set<Notification>().AsNoTracking().ToListAsync());
        Assert.Equal(4, notifications.Count(n => n.UserId == worker.Login!.UserId)); // one per notice
        Assert.Equal(2, notifications.Count(n => n.UserId == org.Hr.UserId && n.Title == "Document expired"));
        Assert.Equal(2, notifications.Count(n => n.UserId == org.Hr.UserId && n.Title == "Document expiring"));
        Assert.DoesNotContain(notifications, n => n.UserId == org.Finance.UserId); // no compliance permission, no reminder
    }

    [Fact]
    public async Task Workers_who_skipped_onboarding_get_their_countrys_requirements_backfilled_once()
    {
        var org = await factory.CreateOrgAsync();
        var imported = await factory.AddWorkerAsync(org, country: "IN", amount: 2_400_000m, withLogin: false);
        await factory.AddWorkerAsync(org, status: WorkerStatus.Draft, withLogin: false);

        var first = await factory.RunJobsAsync(org, Today);
        var second = await factory.RunJobsAsync(org, Today);

        Assert.Equal(3, first.RequirementsCreated); // India: ID, tax ID, proof of address (no work permit in its list)
        Assert.Equal(0, second.RequirementsCreated);
        var types = await factory.DbAsync(org, db => db.Set<DocumentRequirement>().Select(r => new { r.WorkerId, r.DocumentType }).ToListAsync());
        Assert.All(types, t => Assert.Equal(imported.WorkerId, t.WorkerId));
    }

    [Fact]
    public async Task Compliance_is_closed_to_roles_without_the_permission()
    {
        var org = await factory.CreateOrgAsync();

        Assert.StartsWith("/forbidden", (await (await factory.ClientForAsync(org.Manager)).GetAsync("/compliance")).RedirectPath());
        Assert.StartsWith("/forbidden", (await (await factory.ClientForAsync(org.Finance)).GetAsync("/compliance")).RedirectPath());
        Assert.Equal(HttpStatusCode.OK, (await (await factory.ClientForAsync(org.Admin)).GetAsync("/compliance")).StatusCode);
    }
}

[Collection("app")]
public sealed class CompensationTests(WaypointFactory factory)
{
    private static readonly DateOnly Today = PeopleSupport.Today;

    [Fact]
    public async Task A_change_effective_today_applies_now_is_recorded_and_amends_the_agreement()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (hire, worker) = await factory.ActiveHireAsync(org, hr, startDate: Today);
        await factory.EventsAsync(org);

        var response = await hr.PostJsonAsync($"/api/v1/workers/{hire.WorkerId}/compensation", new { amount = 66_000, effectiveFrom = Today.Iso(), reason = "Annual review" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(new Money(66_000m, "EUR"), (await factory.WorkerAsync(org, hire.WorkerId)).Compensation);
        var history = await hr.GetJsonAsync($"/api/v1/workers/{hire.WorkerId}/compensation");
        Assert.Equal(2, history.GetArrayLength());
        Assert.Equal(60_000m, history[0].GetProperty("previous").GetProperty("amount").GetDecimal());
        Assert.Equal(66_000m, history[0].GetProperty("new").GetProperty("amount").GetDecimal());
        Assert.Equal("Applied", history[0].GetProperty("status").GetString());
        Assert.Equal(2, history[0].GetProperty("contractVersion").GetInt32());
        Assert.StartsWith("HrManager", history[0].GetProperty("changedByName").GetString());

        // The agreement was amended in the same transaction and waits for the worker; version 1 stays in force.
        var contract = await factory.ContractAsync(org, hire.WorkerId);
        Assert.Equal((ContractStatus.AwaitingSignature, 2, 1), (contract.Status, contract.CurrentVersion, contract.ActiveVersion));
        Assert.Contains("66,000.00 EUR", (await worker.GetPageAsync("/me/profile?tab=contract")).Text());
        Assert.Contains("Your agreement was updated", (await worker.GetPageAsync("/notifications")).Text());

        var events = (await factory.EventsAsync(org)).Where(e => e is "worker.compensation_changed" or "contract.amended").ToList();
        Assert.Equal(["contract.amended", "worker.compensation_changed"], events.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_future_change_is_scheduled_and_applied_exactly_once_on_its_date()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "JP", amount: 9_200_000m, withLogin: false);
        var hr = await factory.ClientForAsync(org.Hr);
        var effective = Today.AddDays(30);
        await factory.EventsAsync(org);

        await hr.PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/compensation", new { amount = 9_800_000.6, effectiveFrom = effective.Iso(), reason = "Promotion" });

        Assert.Equal(new Money(9_200_000m, "JPY"), (await factory.WorkerAsync(org, worker.WorkerId)).Compensation); // payroll still sees the old amount
        Assert.Contains("Payroll keeps using the current amount until then", (await hr.GetPageAsync($"/people/{worker.WorkerId}?tab=compensation")).Text());

        Assert.Equal(0, (await factory.RunJobsAsync(org, effective.AddDays(-1))).CompensationChangesApplied);
        Assert.Equal(1, (await factory.RunJobsAsync(org, effective)).CompensationChangesApplied);
        Assert.Equal(0, (await factory.RunJobsAsync(org, effective)).CompensationChangesApplied);
        Assert.Equal(0, (await factory.RunJobsAsync(org, effective.AddDays(1))).CompensationChangesApplied);

        Assert.Equal(new Money(9_800_001m, "JPY"), (await factory.WorkerAsync(org, worker.WorkerId)).Compensation); // whole yen
        await factory.DispatchOutboxAsync();
        var changed = Assert.Single(factory.DeliveredEvents, e => e.OrganizationId == org.OrganizationId && e.EventType == "worker.compensation_changed");
        var payload = changed.Payload<WorkerCompensationChanged>();
        Assert.Equal((9_800_001m, "JPY", effective), (payload.Amount, payload.Currency, payload.EffectiveFrom));
    }

    [Fact]
    public async Task Only_one_change_can_be_pending_and_it_can_be_cancelled()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, withLogin: false);
        var hr = await factory.ClientForAsync(org.Hr);
        var page = $"/people/{worker.WorkerId}?tab=compensation";

        await hr.PostFormExpectingRedirectAsync(page, "change-compensation", new() { ["Comp.Amount"] = "64,000", ["Comp.EffectiveFrom"] = Today.AddDays(14).Iso(), ["Comp.Reason"] = "Market adjustment" });
        var second = await hr.PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/compensation", new { amount = 65_000, effectiveFrom = Today.AddDays(20).Iso(), reason = "Another" });
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);

        var changeId = await factory.DbAsync(org, db => db.Set<CompensationChange>().Where(c => c.Status == CompensationChangeStatus.Scheduled).Select(c => c.Id).SingleAsync());
        await hr.PostFormExpectingRedirectAsync(page, $"cancel-change-{changeId}", []);

        Assert.Equal(0, (await factory.RunJobsAsync(org, Today.AddDays(14))).CompensationChangesApplied);
        Assert.Equal(new Money(60_000m, "EUR"), (await factory.WorkerAsync(org, worker.WorkerId)).Compensation);
        Assert.Contains("Cancelled", (await hr.GetPageAsync(page)).Text());
        Assert.Equal(HttpStatusCode.Created, (await hr.PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/compensation", new { amount = 65_000, effectiveFrom = Today.AddDays(20).Iso(), reason = "Another" })).StatusCode);
    }

    [Fact]
    public async Task Changes_are_validated_against_the_worker()
    {
        var org = await factory.CreateOrgAsync();
        var employee = await factory.AddWorkerAsync(org, withLogin: false, startDate: Today.AddDays(-100));
        var contractor = await factory.AddWorkerAsync(org, WorkerType.Contractor, country: "BR", amount: 55m, basis: PayBasis.Hourly, withLogin: false);
        var hr = await factory.ClientForAsync(org.Hr);
        string Url(TestWorker w) => $"/api/v1/workers/{w.WorkerId}/compensation";

        Assert.Equal(["amount", "effectiveFrom", "reason"], await (await hr.PostJsonAsync(Url(employee), new { amount = 0 })).ProblemFieldsAsync());
        Assert.Equal(["currency"], await (await hr.PostJsonAsync(Url(employee), new { amount = 70_000, currency = "USD", effectiveFrom = Today.Iso(), reason = "x" })).ProblemFieldsAsync());
        Assert.Equal(["payBasis"], await (await hr.PostJsonAsync(Url(employee), new { amount = 70_000, payBasis = "Hourly", effectiveFrom = Today.Iso(), reason = "x" })).ProblemFieldsAsync());
        Assert.Equal(["effectiveFrom"], await (await hr.PostJsonAsync(Url(employee), new { amount = 70_000, effectiveFrom = Today.AddDays(-101).Iso(), reason = "x" })).ProblemFieldsAsync());
        Assert.Equal(["effectiveFrom"], await (await hr.PostJsonAsync(Url(employee), new { amount = 70_000, effectiveFrom = Today.AddDays(400).Iso(), reason = "x" })).ProblemFieldsAsync());
        Assert.Equal(["payBasis"], await (await hr.PostJsonAsync(Url(contractor), new { amount = 60, payBasis = "Annual", effectiveFrom = Today.Iso(), reason = "x" })).ProblemFieldsAsync());

        var same = await hr.PostJsonAsync(Url(employee), new { amount = 60_000, effectiveFrom = Today.Iso(), reason = "Nothing" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, same.StatusCode);
        Assert.Equal("no_change", JsonDocument.Parse(await same.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());

        // A back-dated change (inside the engagement) applies immediately and tells payroll the real effective date.
        Assert.Equal(HttpStatusCode.Created, (await hr.PostJsonAsync(Url(employee), new { amount = 63_000, effectiveFrom = Today.AddDays(-20).Iso(), reason = "Correction" })).StatusCode);
        // Contractors may switch basis and currency.
        Assert.Equal(HttpStatusCode.Created, (await hr.PostJsonAsync(Url(contractor), new { amount = 8_000, currency = "BRL", payBasis = "Monthly", effectiveFrom = Today.Iso(), reason = "Moved to a retainer" })).StatusCode);
        var after = await factory.WorkerAsync(org, contractor.WorkerId);
        Assert.Equal((new Money(8_000m, "BRL"), PayBasis.Monthly), (after.Compensation, after.PayBasis));
    }

    [Fact]
    public async Task A_manager_can_read_a_reports_history_but_not_change_pay()
    {
        var org = await factory.CreateOrgAsync();
        var managerWorker = await factory.AddWorkerAsync(org, withLogin: false);
        var managerLogin = await factory.LinkStaffToWorkerAsync(org, org.Manager, managerWorker.WorkerId);
        var report = await factory.AddWorkerAsync(org, managerWorkerId: managerWorker.WorkerId, withLogin: false);
        var manager = await factory.ClientForAsync(managerLogin);

        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync($"/api/v1/workers/{report.WorkerId}/compensation")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostJsonAsync($"/api/v1/workers/{report.WorkerId}/compensation", new { amount = 99_000, effectiveFrom = Today.Iso(), reason = "I like them" })).StatusCode);
        Assert.Null((await manager.GetPageAsync($"/people/{report.WorkerId}?tab=compensation")).QuerySelector("input[name='_handler'][value='change-compensation']"));
    }
}

[Collection("app")]
public sealed class OffboardingTests(WaypointFactory factory)
{
    private static readonly DateOnly Today = PeopleSupport.Today;

    private Task<Contract> AddActiveContractAsync(TestOrg org, Guid workerId, WorkerType type, int noticeDays) => factory.DbAsync(org, async db =>
    {
        var contract = Contract.Draft(org.OrganizationId, workerId, type == WorkerType.EorEmployee ? ContractKind.Employment : ContractKind.Contractor, new ContractTerms(0, noticeDays, type == WorkerType.EorEmployee ? 20 : 0, type == WorkerType.Contractor ? "Services" : null));
        contract.Send(DateTimeOffset.UtcNow);
        contract.RecordWorkerSignature(DateTimeOffset.UtcNow);
        contract.Countersign(DateTimeOffset.UtcNow);
        db.Set<Contract>().Add(contract);
        await db.SaveChangesAsync();
        return contract;
    });

    [Fact]
    public async Task Offboarding_enforces_notice_then_tracks_a_checklist()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, country: "DE");
        await AddActiveContractAsync(org, worker.WorkerId, WorkerType.EorEmployee, noticeDays: 60);
        var hr = await factory.ClientForAsync(org.Hr);
        var page = $"/people/{worker.WorkerId}";
        await factory.EventsAsync(org);

        var tooSoon = await hr.PostFormAsync(page, "offboard", new() { ["Offboard.Reason"] = "Resignation", ["Offboard.NoticeGivenOn"] = Today.Iso(), ["Offboard.EndDate"] = Today.AddDays(30).Iso() });
        Assert.Contains(await tooSoon.ErrorsAsync(), e => e.Contains("60 days of notice are required"));
        Assert.Equal(WorkerStatus.Active, (await factory.WorkerAsync(org, worker.WorkerId)).Status);

        await hr.PostFormExpectingRedirectAsync(page, "offboard", new() { ["Offboard.Reason"] = "Resignation", ["Offboard.NoticeGivenOn"] = Today.AddDays(-5).Iso(), ["Offboard.EndDate"] = Today.AddDays(55).Iso(), ["Offboard.Detail"] = "Relocating" });

        var offboarding = await factory.WorkerAsync(org, worker.WorkerId);
        Assert.Equal((WorkerStatus.Offboarding, Today.AddDays(55), "Resignation: Relocating"), (offboarding.Status, offboarding.EndDate!.Value, offboarding.EndReason));
        Assert.Contains("worker.offboarding_started", await factory.EventsAsync(org));
        Assert.Contains("Your last working day is confirmed", (await (await factory.ClientForAsync(worker.Login!)).GetPageAsync("/notifications")).Text());

        var items = await factory.DbAsync(org, db => db.Set<ChecklistItem>().Where(i => i.WorkerId == worker.WorkerId && i.Phase == ChecklistPhase.Offboarding).OrderBy(i => i.SortOrder).ToListAsync());
        Assert.Equal([ChecklistKinds.FinalPay, ChecklistKinds.AssetReturn, ChecklistKinds.AccessRevocation, ChecklistKinds.Handover], items.Select(i => i.Kind));
        await hr.PostFormExpectingRedirectAsync(page, $"item-{items[1].Id}", []);
        var profile = (await hr.GetPageAsync(page)).Text();
        Assert.Contains("Collect company equipment", profile);
        Assert.Contains("Done", profile);
        Assert.Equal(ChecklistStatus.Done, await factory.DbAsync(org, db => db.Set<ChecklistItem>().Where(i => i.Id == items[1].Id).Select(i => i.Status).SingleAsync()));

        // Already offboarding: a second start is a conflict, not a second case.
        Assert.Equal(HttpStatusCode.Conflict, (await hr.PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/offboarding", new { reason = "Resignation", noticeGivenOn = Today.Iso(), endDate = Today.AddDays(90).Iso() })).StatusCode);
    }

    [Fact]
    public async Task Reasons_have_different_rules()
    {
        var org = await factory.CreateOrgAsync();
        var employee = await factory.AddWorkerAsync(org, country: "DE", withLogin: false); // no contract on file: the statutory 28 days apply
        var contractor = await factory.AddWorkerAsync(org, WorkerType.Contractor, country: "ES", withLogin: false);
        var hr = await factory.ClientForAsync(org.Hr);
        string Url(TestWorker w) => $"/api/v1/workers/{w.WorkerId}/offboarding";

        Assert.Equal(["endDate", "noticeGivenOn", "reason"], await (await hr.PostJsonAsync(Url(employee), new { })).ProblemFieldsAsync());
        Assert.Equal(["reason"], await (await hr.PostJsonAsync(Url(employee), new { reason = "ContractEnd", noticeGivenOn = Today.Iso(), endDate = Today.AddDays(40).Iso() })).ProblemFieldsAsync());
        Assert.Equal(["detail"], await (await hr.PostJsonAsync(Url(employee), new { reason = "Termination", noticeGivenOn = Today.Iso(), endDate = Today.AddDays(40).Iso() })).ProblemFieldsAsync());
        Assert.Equal(["endDate"], await (await hr.PostJsonAsync(Url(employee), new { reason = "Termination", noticeGivenOn = Today.Iso(), endDate = Today.AddDays(27).Iso(), detail = "Role made redundant" })).ProblemFieldsAsync());
        Assert.Equal(["detail"], await (await hr.PostJsonAsync(Url(employee), new { reason = "Termination", noticeGivenOn = Today.Iso(), endDate = Today.Iso(), noticeWaived = true, detail = "Misconduct" })).ProblemFieldsAsync());
        Assert.Equal(["endDate", "noticeGivenOn"], await (await hr.PostJsonAsync(Url(employee), new { reason = "Resignation", noticeGivenOn = Today.AddDays(1).Iso(), endDate = Today.AddDays(-1).Iso() })).ProblemFieldsAsync());

        Assert.Equal(HttpStatusCode.Created, (await hr.PostJsonAsync(Url(employee), new { reason = "Termination", noticeGivenOn = Today.Iso(), endDate = Today.AddDays(28).Iso(), detail = "Role made redundant" })).StatusCode);
        // A contractor engagement can simply end today.
        Assert.Equal(HttpStatusCode.Created, (await hr.PostJsonAsync(Url(contractor), new { reason = "ContractEnd", noticeGivenOn = Today.Iso(), endDate = Today.Iso() })).StatusCode);

        var offboarding = await hr.GetJsonAsync(Url(employee));
        Assert.Equal("Termination", offboarding.GetProperty("reason").GetString());
        Assert.Equal(4, offboarding.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Cancelling_restores_the_worker_and_allows_a_later_offboarding()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, WorkerType.Contractor, country: "ES", withLogin: false);
        var hr = await factory.ClientForAsync(org.Hr);
        var url = $"/api/v1/workers/{worker.WorkerId}/offboarding";
        await hr.PostJsonAsync(url, new { reason = "ContractEnd", noticeGivenOn = Today.Iso(), endDate = Today.AddDays(10).Iso() });

        await hr.PostFormExpectingRedirectAsync($"/people/{worker.WorkerId}", "cancel-offboarding", []);

        var restored = await factory.WorkerAsync(org, worker.WorkerId);
        Assert.Equal((WorkerStatus.Active, null, null), (restored.Status, restored.EndDate, restored.EndReason));
        Assert.Equal(HttpStatusCode.NoContent, (await hr.GetAsync(url)).StatusCode); // a cancelled case is not "the" offboarding
        Assert.Equal(0, (await factory.RunJobsAsync(org, Today.AddDays(30))).WorkersEnded);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await hr.DeleteAsync(url)).StatusCode); // nothing left to cancel

        Assert.Equal(HttpStatusCode.Created, (await hr.PostJsonAsync(url, new { reason = "ContractEnd", noticeGivenOn = Today.Iso(), endDate = Today.AddDays(3).Iso() })).StatusCode);
        Assert.Equal([OffboardingStatus.Cancelled, OffboardingStatus.InProgress], await factory.DbAsync(org, db => db.Set<OffboardingCase>().OrderBy(c => c.CreatedAt).Select(c => c.Status).ToListAsync()));
    }

    [Fact]
    public async Task The_daily_job_ends_the_engagement_the_day_after_the_last_working_day_exactly_once()
    {
        var org = await factory.CreateOrgAsync();
        var worker = await factory.AddWorkerAsync(org, WorkerType.Contractor, country: "ES", withLogin: false);
        var contract = await AddActiveContractAsync(org, worker.WorkerId, WorkerType.Contractor, noticeDays: 0);
        var hr = await factory.ClientForAsync(org.Hr);
        var end = Today.AddDays(5);
        await hr.PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/offboarding", new { reason = "ContractEnd", noticeGivenOn = Today.Iso(), endDate = end.Iso(), detail = "Project delivered" });
        await hr.PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/compensation", new { amount = 70_000, effectiveFrom = end.Iso(), reason = "Never happens" });
        await factory.EventsAsync(org);

        Assert.Equal(0, (await factory.RunJobsAsync(org, end)).WorkersEnded); // still their last working day
        Assert.Equal(WorkerStatus.Offboarding, (await factory.WorkerAsync(org, worker.WorkerId)).Status);

        Assert.Equal(1, (await factory.RunJobsAsync(org, end.AddDays(1))).WorkersEnded);
        Assert.Equal(0, (await factory.RunJobsAsync(org, end.AddDays(1))).WorkersEnded);
        Assert.Equal(0, (await factory.RunJobsAsync(org, end.AddDays(2))).WorkersEnded);

        var ended = await factory.WorkerAsync(org, worker.WorkerId);
        Assert.Equal((WorkerStatus.Ended, end), (ended.Status, ended.EndDate!.Value));
        var after = await factory.ContractAsync(org, worker.WorkerId);
        Assert.Equal((ContractStatus.Terminated, "Contract end: Project delivered"), (after.Status, after.TerminationReason));
        Assert.Equal(contract.Id, after.Id);
        Assert.Equal(OffboardingStatus.Completed, await factory.DbAsync(org, db => db.Set<OffboardingCase>().Select(c => c.Status).SingleAsync()));

        var events = await factory.EventsAsync(org);
        Assert.Single(events, e => e == "worker.ended");
        Assert.Single(events, e => e == "contract.terminated");
        var payload = factory.DeliveredEvents.Single(e => e.OrganizationId == org.OrganizationId && e.EventType == "worker.ended").Payload<WorkerEnded>();
        Assert.Equal((worker.WorkerId, end), (payload.WorkerId, payload.EndDate));

        // The pay change was effective on the end date: applied by the same run, before nothing else could be.
        var changes = await factory.DbAsync(org, db => db.Set<CompensationChange>().Select(c => c.Status).ToListAsync());
        Assert.DoesNotContain(CompensationChangeStatus.Scheduled, changes);
        Assert.Contains("engagement ended", (await hr.GetPageAsync($"/people/{worker.WorkerId}?tab=timeline")).Text());
        // An ended worker's pay can no longer change.
        Assert.Equal(HttpStatusCode.Conflict, (await hr.PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/compensation", new { amount = 1, effectiveFrom = end.Iso(), reason = "x" })).StatusCode);
    }

    [Fact]
    public async Task The_job_only_touches_the_pinned_organization_and_needs_one()
    {
        var mine = await factory.CreateOrgAsync();
        var theirs = await factory.CreateOrgAsync();
        foreach (var org in new[] { mine, theirs })
        {
            var worker = await factory.AddWorkerAsync(org, WorkerType.Contractor, country: "ES", withLogin: false);
            await (await factory.ClientForAsync(org.Hr)).PostJsonAsync($"/api/v1/workers/{worker.WorkerId}/offboarding", new { reason = "ContractEnd", noticeGivenOn = Today.Iso(), endDate = Today.Iso() });
        }

        Assert.Equal(1, (await factory.RunJobsAsync(mine, Today.AddDays(1))).WorkersEnded);

        Assert.Equal(WorkerStatus.Offboarding, await factory.DbAsync(theirs, db => db.Set<Worker>().Select(w => w.Status).SingleAsync()));
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var scope = factory.Services.CreateAsyncScope(); // no tenant pinned
            await scope.ServiceProvider.GetRequiredService<Waypoint.Application.People.RunPeopleJobs>().Handle(Today, CancellationToken.None);
        });
    }
}

[Collection("app")]
public sealed class PeopleDemoSeedTests(WaypointFactory factory)
{
    [Fact]
    public async Task Demo_data_obeys_the_domain_rules_and_every_people_page_renders_for_the_demo_personas()
    {
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DatabaseInitializer>().SeedDemoAsync(CancellationToken.None);
        }

        Guid organizationId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            organizationId = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Set<Organization>().Where(o => o.Name == DatabaseInitializer.DemoOrganizationName).Select(o => o.Id).SingleAsync();
        }

        await factory.InOrgAsync(organizationId, async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            var workers = await db.Set<Worker>().AsNoTracking().ToListAsync();
            var contracts = await db.Set<Contract>().AsNoTracking().ToListAsync();
            Assert.Equal(workers.Count, contracts.Count); // every demo worker has an agreement
            var aiko = workers.Single(w => w.Email == "aiko.tanaka@acme.test");
            Assert.Equal((ContractStatus.AwaitingSignature, 2, 1), contracts.Where(c => c.WorkerId == aiko.Id).Select(c => (c.Status, c.CurrentVersion, c.ActiveVersion)).Single());
            Assert.Equal(new Money(9_200_000m, "JPY"), aiko.Compensation); // her raise is scheduled, not applied
            Assert.Equal(new Money(90_000m, "EUR"), workers.Single(w => w.Email == "lukas.weber@acme.test").Compensation);
            Assert.Equal(WorkerStatus.Offboarding, workers.Single(w => w.Email == "camille.laurent@acme.test").Status);

            // Signatures always match the text they signed.
            var versions = await db.Set<ContractVersion>().AsNoTracking().ToDictionaryAsync(v => v.Id);
            var signatures = await db.Set<ContractSignature>().AsNoTracking().ToListAsync();
            Assert.NotEmpty(signatures);
            Assert.All(signatures, s => Assert.Equal(ContractVersion.Hash(versions[s.ContractVersionId].Body), s.ContentHash));

            // Stored bank data is ciphertext.
            Assert.All(await db.Set<BankDetails>().AsNoTracking().ToListAsync(), b => Assert.StartsWith("CfDJ8", b.AccountNumberCipher)); // the Data Protection payload header

            // The daily job runs cleanly over the demo data and finds the documents that need a reminder.
            var result = await sp.GetRequiredService<Waypoint.Application.People.RunPeopleJobs>().Handle(PeopleSupport.Today, CancellationToken.None);
            Assert.True(result.ExpiryNotices >= 3, $"Expected reminders for the demo's expiring/expired documents, got {result}");
            Assert.Equal(0, result.WorkersEnded);
        });

        async Task<HttpClient> DemoClientAsync(string email)
        {
            var client = factory.NewClient();
            var login = await client.PostFormAsync("/login", "login", new() { ["Input.Email"] = email, ["Input.Password"] = DatabaseInitializer.DemoPassword });
            Assert.Equal(HttpStatusCode.Found, login.StatusCode);
            return client;
        }

        var hr = await DemoClientAsync("hr@acme.test");
        foreach (var url in new[] { "/dashboard", "/people", "/hire", "/onboarding", "/contracts", "/compliance", "/compliance?status=review", "/countries", "/tools/cost-calculator?country=JP&salary=9200000" })
        {
            Assert.Equal(HttpStatusCode.OK, (await hr.GetAsync(url)).StatusCode);
        }

        Assert.Contains("Grace Lim", (await hr.GetPageAsync("/onboarding")).Text());
        Assert.Contains("Noah Bakker", (await hr.GetPageAsync("/hire")).Text());

        var aikoClient = await DemoClientAsync("aiko.tanaka@acme.test");
        Assert.Contains("Sign the agreement", (await aikoClient.GetPageAsync("/me")).Text());
        Assert.Contains("9,800,000 JPY with effect from", (await aikoClient.GetPageAsync("/me/profile?tab=contract")).Text());

        var manager = await DemoClientAsync("emily.clarke@acme.test");
        var team = (await manager.GetPageAsync("/people")).Text();
        Assert.Contains("Lukas Weber", team);
        Assert.DoesNotContain("James Okoro", team); // not one of Emily's reports
    }
}
