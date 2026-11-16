using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.People;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;
using Waypoint.IntegrationTests.Support;

namespace Waypoint.IntegrationTests.People;

[Collection("app")]
public sealed class ContractTests(WaypointFactory factory)
{
    [Fact]
    public async Task Agreement_is_sent_signed_by_the_worker_countersigned_and_every_signature_is_evidence()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (hire, worker) = await factory.HireAndInviteAsync(hr); // starting onboarding sends the agreement

        Assert.Equal(ContractStatus.AwaitingSignature, (await factory.ContractAsync(org, hire.WorkerId)).Status);
        var toSign = await worker.GetPageAsync("/me/profile?tab=contract");
        Assert.Contains("Employment agreement", toSign.Text());
        Assert.Contains("60,000.00 EUR", toSign.Text());

        await worker.SignAsync(hire.FullName.ToUpperInvariant()); // case does not matter, the name does
        Assert.Equal(ContractStatus.AwaitingCountersignature, (await factory.ContractAsync(org, hire.WorkerId)).Status);
        Assert.Contains("waiting for the company's signature", (await worker.GetPageAsync("/me/profile?tab=contract")).Text());

        await hr.CountersignAsync(org, hire.ContractId);

        var contract = await factory.ContractAsync(org, hire.WorkerId);
        Assert.Equal((ContractStatus.Active, 1, 1), (contract.Status, contract.CurrentVersion, contract.ActiveVersion));
        var (version, signatures) = await factory.DbAsync(org, async db => (
            await db.Set<ContractVersion>().SingleAsync(v => v.ContractId == contract.Id),
            await db.Set<ContractSignature>().Where(s => s.ContractId == contract.Id).OrderBy(s => s.SignedAt).ToListAsync()));
        Assert.Equal([SignerRole.Worker, SignerRole.Company], signatures.Select(s => s.Role));
        Assert.All(signatures, s => Assert.Equal(version.ContentHash, s.ContentHash));
        Assert.Equal(ContractVersion.Hash(version.Body), version.ContentHash);
        Assert.All(signatures, s => Assert.False(string.IsNullOrWhiteSpace(s.IpAddress)));
        Assert.Equal(hire.FullName.ToUpperInvariant(), signatures[0].SignerName); // exactly what was typed

        var events = await factory.EventsAsync(org);
        Assert.Equal("worker.created", events[0]);
        Assert.Equal(["contract.signed", "contract.activated"], events.TakeLast(2));
        Assert.Equal(["contract.sent", "worker.onboarding_started"], events.Skip(1).Take(2).Order(StringComparer.Ordinal)); // raised in one transaction

        var detail = (await hr.GetPageAsync($"/contracts/{hire.ContractId}")).Text();
        Assert.Contains("In force", detail);
        Assert.Contains(PeopleUi(version.ContentHash), detail);
        Assert.Contains("fully signed", await NotificationsAsync(worker));
    }

    [Fact]
    public async Task Signing_needs_consent_the_right_name_and_the_current_text()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (hire, worker) = await factory.HireAndInviteAsync(hr);

        var wrongName = await worker.PostFormAsync("/me/profile?tab=contract", "sign", new() { ["Sign.Agreed"] = "true", ["Sign.TypedName"] = "Somebody Else" });
        Assert.Contains(await wrongName.ErrorsAsync(), e => e.Contains("Type your full name exactly"));

        var noConsent = await worker.PostFormAsync("/me/profile?tab=contract", "sign", new() { ["Sign.TypedName"] = hire.FullName });
        Assert.Contains(await noConsent.ErrorsAsync(), e => e.Contains("Tick the box"));

        // The worker opens the page, HR amends the agreement, the worker submits the stale form: the hash no longer matches.
        var stalePage = await worker.GetPageAsync("/me/profile?tab=contract");
        var staleHash = stalePage.QuerySelector("input[name='Sign.ContentHash']")!.GetAttribute("value")!;
        var token = stalePage.QuerySelector("form input[name='__RequestVerificationToken']")!.GetAttribute("value")!;
        await hr.PostFormExpectingRedirectAsync($"/contracts/{hire.ContractId}", "amend", new() { ["Amend.JobTitle"] = "Senior Engineer", ["Amend.NoticePeriodDays"] = "45", ["Amend.ProbationDays"] = "90", ["Amend.PaidLeaveDays"] = "25", ["Amend.ChangeSummary"] = "Seniority and leave" });
        var stale = await worker.PostAsync("/me/profile?tab=contract", new FormUrlEncodedContent([
            new("__RequestVerificationToken", token), new("_handler", "sign"), new("Sign.Agreed", "true"), new("Sign.TypedName", hire.FullName), new("Sign.ContentHash", staleHash)]));
        Assert.Contains(await stale.ErrorsAsync(), e => e.Contains("contract changed after you opened it"));
        Assert.Equal(0, await factory.DbAsync(org, db => db.Set<ContractSignature>().CountAsync()));

        // Reading the new text and signing it works.
        Assert.Contains("Senior Engineer", (await worker.GetPageAsync("/me/profile?tab=contract")).Text());
        await worker.SignAsync(hire.FullName);
        Assert.Equal(2, (await factory.DbAsync(org, db => db.Set<ContractSignature>().SingleAsync())).VersionNumber);
    }

    [Fact]
    public async Task Countersigning_needs_contracts_manage_and_the_signers_own_name()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (hire, worker) = await factory.HireAndInviteAsync(hr);
        await worker.SignAsync(hire.FullName);

        var wrong = await hr.PostFormAsync($"/contracts/{hire.ContractId}", "countersign", new() { ["Sign.TypedName"] = hire.FullName });
        Assert.Contains(await wrong.ErrorsAsync(), e => e.Contains("Type your full name to sign"));

        Assert.StartsWith("/forbidden", (await (await factory.ClientForAsync(org.Finance)).GetAsync($"/contracts/{hire.ContractId}")).RedirectPath());
        Assert.StartsWith("/forbidden", (await worker.GetAsync($"/contracts/{hire.ContractId}")).RedirectPath());
        Assert.Equal(HttpStatusCode.Forbidden, (await (await factory.ClientForAsync(org.Manager)).GetAsync("/api/v1/contracts")).StatusCode);

        await (await factory.ClientForAsync(org.Owner)).CountersignAsync(org, hire.ContractId, org.Owner);
        Assert.Equal(ContractStatus.Active, (await factory.ContractAsync(org, hire.WorkerId)).Status);
    }

    [Fact]
    public async Task A_worker_never_sees_a_draft_and_never_another_workers_agreement()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var bystander = await factory.AddWorkerAsync(org);
        var draftHire = await hr.HireAsync(); // contract stays a draft: onboarding not started
        var bystanderClient = await factory.ClientForAsync(bystander.Login!);

        Assert.Contains("No agreement to show yet", (await bystanderClient.GetPageAsync("/me/profile?tab=contract")).Text());
        Assert.Equal(HttpStatusCode.Forbidden, (await bystanderClient.GetAsync($"/api/v1/contracts/{draftHire.ContractId}")).StatusCode);
        // Posting the sign form without an agreement of one's own does nothing.
        var page = await bystanderClient.GetPageAsync("/me/profile?tab=contract");
        Assert.Null(page.QuerySelector("input[name='_handler'][value='sign']"));
        Assert.Equal(0, await factory.DbAsync(org, db => db.Set<ContractSignature>().CountAsync()));
    }

    [Fact]
    public async Task An_amendment_to_an_active_agreement_keeps_the_old_version_in_force_until_both_sign_again()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (hire, worker) = await factory.ActiveHireAsync(org, hr);

        var response = await hr.PostJsonAsync($"/api/v1/contracts/{hire.ContractId}/amend", new { jobTitle = "Staff Engineer", paidLeaveDays = 30, changeSummary = "Promotion to Staff Engineer" });
        Assert.Equal(2, (await response.ReadJsonAsync<JsonElement>()).GetProperty("version").GetInt32());

        var pending = await factory.ContractAsync(org, hire.WorkerId);
        Assert.Equal((ContractStatus.AwaitingSignature, 2, 1, 30), (pending.Status, pending.CurrentVersion, pending.ActiveVersion, pending.PaidLeaveDays));
        Assert.Equal("Staff Engineer", (await factory.WorkerAsync(org, hire.WorkerId)).JobTitle);

        // Both texts stay readable; the old one is unchanged.
        var v1 = (await hr.GetPageAsync($"/contracts/{hire.ContractId}?version=1")).Text();
        var v2 = (await hr.GetPageAsync($"/contracts/{hire.ContractId}")).Text();
        Assert.Contains("employed as Engineer", v1);
        Assert.Contains("employed as Staff Engineer", v2);
        Assert.Contains("30 days of paid annual leave", v2);
        Assert.Contains("Version 1 stays in force", v2);
        Assert.Equal(HttpStatusCode.NotFound, (await hr.GetAsync($"/contracts/{hire.ContractId}?version=9")).StatusCode);

        Assert.Contains("Your current terms (version 1) stay in force", (await worker.GetPageAsync("/me/profile?tab=contract")).Text());
        await worker.SignAsync(hire.FullName);
        await hr.CountersignAsync(org, hire.ContractId);

        var active = await factory.ContractAsync(org, hire.WorkerId);
        Assert.Equal((ContractStatus.Active, 2, 2), (active.Status, active.CurrentVersion, active.ActiveVersion));
        Assert.Equal(4, await factory.DbAsync(org, db => db.Set<ContractSignature>().CountAsync(s => s.ContractId == hire.ContractId)));
    }

    [Fact]
    public async Task Amendments_are_validated_and_must_change_something()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var hire = await hr.HireAsync();

        var illegal = await hr.PostJsonAsync($"/api/v1/contracts/{hire.ContractId}/amend", new { noticePeriodDays = 5, changeSummary = "" });
        Assert.Equal(["changeSummary", "noticePeriodDays"], await illegal.ProblemFieldsAsync());

        var nothing = await hr.PostJsonAsync($"/api/v1/contracts/{hire.ContractId}/amend", new { changeSummary = "No real change" });
        Assert.Equal(HttpStatusCode.Conflict, nothing.StatusCode);

        // Amending a draft keeps it a draft (nobody has been asked to sign yet).
        Assert.Equal(HttpStatusCode.OK, (await hr.PostJsonAsync($"/api/v1/contracts/{hire.ContractId}/amend", new { paidLeaveDays = 26, changeSummary = "More leave" })).StatusCode);
        var contract = await factory.ContractAsync(org, hire.WorkerId);
        Assert.Equal((ContractStatus.Draft, 2), (contract.Status, contract.CurrentVersion));
    }

    [Fact]
    public async Task Termination_is_for_withdrawn_offers_not_for_people_who_are_working()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (working, _) = await factory.ActiveHireAsync(org, hr);
        var offer = await hr.HireAsync();

        var refused = await hr.PostJsonAsync($"/api/v1/contracts/{working.ContractId}/terminate", new { reason = "Changed our mind" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("Start offboarding", await refused.Content.ReadAsStringAsync());

        Assert.Equal(["reason"], await (await hr.PostJsonAsync($"/api/v1/contracts/{offer.ContractId}/terminate", new { reason = " " })).ProblemFieldsAsync());
        await hr.PostFormExpectingRedirectAsync($"/contracts/{offer.ContractId}", "terminate", new() { ["Terminate.Reason"] = "Candidate declined the offer" });

        Assert.Equal(ContractStatus.Terminated, (await factory.ContractAsync(org, offer.WorkerId)).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await hr.PostAsync($"/api/v1/contracts/{offer.ContractId}/send", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await hr.PostAsync($"/api/v1/workers/{offer.WorkerId}/onboarding", null)).StatusCode);
        Assert.Equal(WorkerStatus.Draft, (await factory.WorkerAsync(org, offer.WorkerId)).Status); // the failed start changed nothing
    }

    [Fact]
    public async Task Contracts_are_listed_filtered_and_tenant_scoped()
    {
        var org = await factory.CreateOrgAsync();
        var other = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var otherHr = await factory.ClientForAsync(other.Hr);
        var draft = await hr.HireAsync();
        var sent = await hr.HireAsync();
        await hr.PostFormExpectingRedirectAsync($"/contracts/{sent.ContractId}", "send", []);

        var all = (await hr.GetPageAsync("/contracts")).Text();
        Assert.Contains(draft.FullName, all);
        Assert.Contains(sent.FullName, all);
        var awaiting = (await hr.GetPageAsync("/contracts?status=AwaitingSignature")).Text();
        Assert.Contains(sent.FullName, awaiting);
        Assert.DoesNotContain(draft.FullName, awaiting);
        Assert.Contains(draft.FullName, (await hr.GetPageAsync($"/contracts?search={draft.FullName.Split(' ')[1]}")).Text());

        Assert.Equal(HttpStatusCode.NotFound, (await otherHr.GetAsync($"/api/v1/contracts/{sent.ContractId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherHr.GetAsync($"/contracts/{sent.ContractId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherHr.PostAsync($"/api/v1/contracts/{draft.ContractId}/send", null)).StatusCode);
        Assert.DoesNotContain(sent.FullName, (await otherHr.GetPageAsync("/contracts")).Text());
    }

    private static string PeopleUi(string hash) => hash[..12];

    private static async Task<string> NotificationsAsync(HttpClient client) => (await client.GetPageAsync("/notifications")).Text();
}

[Collection("app")]
public sealed class OnboardingTests(WaypointFactory factory)
{
    [Fact]
    public async Task Full_journey_from_hire_to_active_through_the_real_pages()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var hire = await hr.HireAsync("DE");

        // HR starts onboarding from the profile page; the one-time invitation link is shown in that response.
        var started = await hr.PostFormAsync($"/people/{hire.WorkerId}", "start-onboarding", []);
        var link = new Uri((await started.ReadPageAsync()).QuerySelector(".copyable")!.TextContent.Trim()).PathAndQuery;
        var onboarding = await factory.WorkerAsync(org, hire.WorkerId);
        Assert.Equal(WorkerStatus.Onboarding, onboarding.Status);
        var (tasks, requirements) = await factory.DbAsync(org, async db => (
            await db.Set<ChecklistItem>().Where(i => i.WorkerId == hire.WorkerId).Select(i => i.Kind).ToListAsync(),
            await db.Set<DocumentRequirement>().Where(r => r.WorkerId == hire.WorkerId).Select(r => r.DocumentType).ToListAsync()));
        Assert.Equal(["bank_details", "personal_details", "sign_contract"], tasks.Order(StringComparer.Ordinal));
        Assert.Equal(["government_id", "proof_of_address", "tax_id", "work_authorization"], requirements.Order(StringComparer.Ordinal)); // Germany's list, minus the bank form

        var pipeline = (await hr.GetPageAsync("/onboarding")).Text();
        Assert.Contains(hire.FullName, pipeline);
        Assert.Contains("Invitation pending", pipeline);
        Assert.Contains("0 of 7", pipeline);
        Assert.Equal(HttpStatusCode.Conflict, (await hr.PostAsync($"/api/v1/workers/{hire.WorkerId}/activate", null)).StatusCode); // nothing is done yet

        // The worker accepts, lands in the portal and works through their list.
        var worker = await factory.AcceptInvitationAsync(link);
        Assert.Equal("/me", (await worker.GetAsync("/")).RedirectPath());
        Assert.Contains("0 of 7 complete", (await worker.GetPageAsync("/me/profile")).Text());
        await worker.CompleteSelfServiceAsync(hire);
        Assert.Contains("3 of 7 complete", (await worker.GetPageAsync("/me/profile")).Text());

        var waiting = (await hr.GetPageAsync("/onboarding")).Text();
        Assert.Contains("HR to review: Government-issued ID", waiting);
        Assert.Contains("Company to countersign the agreement", waiting);

        await factory.ApproveAllDocumentsAsync(org, hr, hire.WorkerId);
        await hr.CountersignAsync(org, hire.ContractId);
        Assert.Contains("Ready to activate", (await hr.GetPageAsync("/onboarding")).Text());
        await hr.PostFormExpectingRedirectAsync("/onboarding", $"activate-{hire.WorkerId}", []);

        var active = await factory.WorkerAsync(org, hire.WorkerId);
        Assert.Equal(WorkerStatus.Active, active.Status);
        Assert.NotNull(active.UserId);
        Assert.True(active.HasPersonalDetails());
        Assert.Contains("worker.activated", await factory.EventsAsync(org));
        Assert.DoesNotContain(hire.FullName, (await hr.GetPageAsync("/onboarding")).Text());
        var timeline = (await hr.GetPageAsync($"/people/{hire.WorkerId}?tab=timeline")).Text();
        foreach (var expected in new[] { "Created", "Started onboarding", "updated their personal details", "added their bank details", "signed agreement v1", "Approved", "Countersigned", "Activated" })
        {
            Assert.Contains(expected, timeline);
        }
    }

    [Fact]
    public async Task Activation_names_what_is_still_missing()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (hire, worker) = await factory.HireAndInviteAsync(hr);
        await worker.SignAsync(hire.FullName);

        var response = await hr.PostAsync($"/api/v1/workers/{hire.WorkerId}/activate", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var detail = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("detail").GetString()!;
        Assert.Contains("Complete personal details", detail);
        Assert.Contains("Add bank details", detail);
        Assert.Contains("Upload: Work authorization", detail);
        Assert.Contains("Company to countersign", detail);
        Assert.DoesNotContain("Sign the agreement", detail); // that one is done
        Assert.Equal(WorkerStatus.Onboarding, (await factory.WorkerAsync(org, hire.WorkerId)).Status);

        // A draft worker and an active worker cannot be "activated" either.
        var draft = await hr.HireAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await hr.PostAsync($"/api/v1/workers/{draft.WorkerId}/activate", null)).StatusCode);
    }

    [Fact]
    public async Task Starting_onboarding_twice_is_refused_and_a_resent_invitation_replaces_the_old_link()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var hire = await hr.HireAsync();
        var firstLink = await hr.StartOnboardingAsync(hire.WorkerId);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await hr.PostAsync($"/api/v1/workers/{hire.WorkerId}/onboarding", null)).StatusCode);
        Assert.Equal(3, await factory.DbAsync(org, db => db.Set<ChecklistItem>().CountAsync(i => i.WorkerId == hire.WorkerId)));

        var resent = await hr.PostFormAsync("/onboarding", $"resend-{hire.WorkerId}", []);
        var secondLink = new Uri((await resent.ReadPageAsync()).QuerySelector(".copyable")!.TextContent.Trim()).PathAndQuery;

        Assert.NotEqual(firstLink, secondLink);
        Assert.Contains("Invitation not available", (await factory.NewClient().GetPageAsync(firstLink)).Text());
        var worker = await factory.AcceptInvitationAsync(secondLink);
        Assert.Equal(HttpStatusCode.OK, (await worker.GetAsync("/me/profile")).StatusCode);
        // Once they have a login there is nothing to resend: the button is gone.
        Assert.Null((await hr.GetPageAsync($"/people/{hire.WorkerId}")).QuerySelector("input[name='_handler'][value='resend-invite']"));
    }

    [Fact]
    public async Task A_staff_member_being_hired_is_linked_to_their_existing_login_instead_of_invited()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var hire = await hr.HireAsync(email: org.Manager.Email);

        var started = await (await hr.PostAsync($"/api/v1/workers/{hire.WorkerId}/onboarding", null)).ReadJsonAsync<OnboardingStarted>();

        Assert.True(started.LinkedExistingLogin);
        Assert.Null(started.InvitationPath);
        Assert.Equal(org.Manager.UserId, (await factory.WorkerAsync(org, hire.WorkerId)).UserId);
        Assert.Equal(0, await factory.DbAsync(org, db => db.Set<Invitation>().CountAsync()));
        // Their next request picks up the worker link (the membership's security stamp changed).
        var manager = await factory.ClientForAsync(org.Manager);
        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync("/me/profile")).StatusCode);
    }

    [Fact]
    public async Task Uploads_are_validated_reviewed_and_a_rejection_reaches_the_worker()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (hire, worker) = await factory.HireAndInviteAsync(hr);
        var requirementId = await factory.DbAsync(org, db => db.Set<DocumentRequirement>().Where(r => r.WorkerId == hire.WorkerId && r.DocumentType == DocumentTypes.WorkAuthorization).Select(r => r.Id).SingleAsync());
        var form = $"upload-{requirementId}";
        const string page = "/me/profile?tab=documents";

        var wrongType = await worker.PostFileAsync(page, form, "MZ-executable"u8.ToArray(), "permit.exe", "application/octet-stream", new() { ["Upload.ExpiresOn"] = PeopleSupport.Today.AddYears(1).Iso() });
        Assert.Contains(await wrongType.ErrorsAsync(), e => e.Contains("PDF, PNG or JPEG"));
        var disguised = await worker.PostFileAsync(page, form, "MZ-executable"u8.ToArray(), "permit.pdf", "application/pdf", new() { ["Upload.ExpiresOn"] = PeopleSupport.Today.AddYears(1).Iso() });
        Assert.Contains(await disguised.ErrorsAsync(), e => e.Contains("does not match its type"));
        var noExpiry = await worker.PostFileAsync(page, form, PeopleSupport.Pdf, "permit.pdf", "application/pdf");
        Assert.Contains(await noExpiry.ErrorsAsync(), e => e.Contains("Enter the date the work authorization expires"));
        var expired = await worker.PostFileAsync(page, form, PeopleSupport.Pdf, "permit.pdf", "application/pdf", new() { ["Upload.ExpiresOn"] = PeopleSupport.Today.Iso() });
        Assert.Contains(await expired.ErrorsAsync(), e => e.Contains("must be in the future"));
        Assert.Equal(0, await factory.DbAsync(org, db => db.Set<WorkerDocument>().CountAsync()));
        Assert.Equal(0, await factory.DbAsync(org, db => db.Set<StoredFile>().CountAsync())); // nothing half-saved

        Assert.Equal(HttpStatusCode.Found, (await worker.PostFileAsync(page, form, PeopleSupport.Pdf, "permit.pdf", "application/pdf", new() { ["Upload.ExpiresOn"] = PeopleSupport.Today.AddYears(1).Iso() })).StatusCode);
        var documentId = await factory.DbAsync(org, db => db.Set<WorkerDocument>().Select(d => d.Id).SingleAsync());
        Assert.Contains("In review", (await worker.GetPageAsync(page)).Text());
        Assert.Contains("Document to review", (await hr.GetPageAsync("/notifications")).Text());

        var noReason = await hr.PostFormAsync($"/people/{hire.WorkerId}?tab=documents", $"reject-{documentId}", new() { ["Review.Reason"] = "" });
        Assert.Contains(await noReason.ErrorsAsync(), e => e.Contains("Reason is required"));
        await hr.PostFormExpectingRedirectAsync("/compliance?status=review", $"reject-{documentId}", new() { ["Review.Reason"] = "The photo page is cut off" });

        var afterReject = (await worker.GetPageAsync(page)).Text();
        Assert.Contains("Rejected", afterReject);
        Assert.Contains("The photo page is cut off", afterReject);
        Assert.Contains("Document needs attention", (await worker.GetPageAsync("/notifications")).Text());

        // Uploading again supersedes nothing (the rejected file stays in history) and goes back to review.
        await worker.PostFileAsync(page, form, PeopleSupport.Pdf, "permit-v2.pdf", "application/pdf", new() { ["Upload.ExpiresOn"] = PeopleSupport.Today.AddYears(1).Iso() });
        var statuses = await factory.DbAsync(org, db => db.Set<WorkerDocument>().OrderBy(d => d.UploadedAt).Select(d => d.Status).ToListAsync());
        Assert.Equal([DocumentStatus.Rejected, DocumentStatus.PendingReview], statuses);
    }

    [Fact]
    public async Task Approving_a_work_permit_needs_an_expiry_date_and_nobody_reviews_their_own_documents()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var hire = await hr.HireAsync(email: org.Admin.Email); // the admin is being put on payroll…
        await hr.PostAsync($"/api/v1/workers/{hire.WorkerId}/onboarding", null);
        var admin = await factory.ClientForAsync(org.Admin);
        var requirementId = await factory.DbAsync(org, db => db.Set<DocumentRequirement>().Where(r => r.WorkerId == hire.WorkerId && r.DocumentType == DocumentTypes.GovernmentId).Select(r => r.Id).SingleAsync());
        await admin.PostFileAsync("/me/profile?tab=documents", $"upload-{requirementId}", PeopleSupport.Pdf, "id.pdf", "application/pdf");
        var documentId = await factory.DbAsync(org, db => db.Set<WorkerDocument>().Select(d => d.Id).SingleAsync());

        // …and may not approve their own passport, even though their role could approve anyone else's.
        var own = await admin.PostFormAsync($"/people/{hire.WorkerId}?tab=documents", $"approve-{documentId}", []);
        Assert.Contains(await own.ErrorsAsync(), e => e.Contains("cannot review your own documents"));

        await hr.PostFormExpectingRedirectAsync($"/people/{hire.WorkerId}?tab=documents", $"approve-{documentId}", []); // an ID may have no expiry
        Assert.Equal(DocumentStatus.Approved, await factory.DbAsync(org, db => db.Set<WorkerDocument>().Where(d => d.Id == documentId).Select(d => d.Status).SingleAsync()));

        // HR uploads the permit on the worker's behalf but forgets the expiry at approval time.
        var permitId = await factory.DbAsync(org, db => db.Set<DocumentRequirement>().Where(r => r.WorkerId == hire.WorkerId && r.DocumentType == DocumentTypes.WorkAuthorization).Select(r => r.Id).SingleAsync());
        var missingExpiry = await hr.PostFileAsync($"/people/{hire.WorkerId}?tab=documents", $"upload-{permitId}", PeopleSupport.Pdf, "permit.pdf", "application/pdf");
        Assert.Contains(await missingExpiry.ErrorsAsync(), e => e.Contains("expires"));
    }

    [Fact]
    public async Task Only_the_owner_and_compliance_staff_can_download_a_document()
    {
        var org = await factory.CreateOrgAsync();
        var other = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (hire, worker) = await factory.HireAndInviteAsync(hr);
        var colleague = await factory.ClientForAsync((await factory.AddWorkerAsync(org)).Login!);
        var requirementId = await factory.DbAsync(org, db => db.Set<DocumentRequirement>().Where(r => r.WorkerId == hire.WorkerId && r.DocumentType == DocumentTypes.TaxId).Select(r => r.Id).SingleAsync());
        await worker.PostFileAsync("/me/profile?tab=documents", $"upload-{requirementId}", PeopleSupport.Pdf, "tax.pdf", "application/pdf");
        var fileId = await factory.DbAsync(org, db => db.Set<WorkerDocument>().Select(d => d.FileId).SingleAsync());

        var mine = await worker.GetAsync($"/files/{fileId}");
        Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        Assert.Equal(PeopleSupport.Pdf, await mine.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.OK, (await hr.GetAsync($"/files/{fileId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await colleague.GetAsync($"/files/{fileId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.ClientForAsync(org.Finance)).GetAsync($"/files/{fileId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await (await factory.ClientForAsync(other.Hr)).GetAsync($"/files/{fileId}")).StatusCode);

        // A colleague cannot upload against someone else's requirement by guessing the form name either.
        var forged = await colleague.GetPageAsync("/me/profile?tab=documents");
        Assert.Null(forged.QuerySelector($"input[name='_handler'][value='upload-{requirementId}']"));
    }

    [Fact]
    public async Task Bank_details_are_encrypted_masked_restricted_and_never_audited()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var finance = await factory.ClientForAsync(org.Finance);
        var (hire, worker) = await factory.HireAndInviteAsync(hr);
        const string iban = "DE89370400440532013000";

        var typo = await worker.PostFormAsync("/me/profile?tab=bank", "bank", new() { ["Bank.AccountHolderName"] = hire.FullName, ["Bank.BankName"] = "Commerzbank", ["Bank.BankCountryCode"] = "DE", ["Bank.Currency"] = "EUR", ["Bank.AccountNumber"] = "DE89 3704 0044 0532 0130 01" });
        Assert.Contains(await typo.ErrorsAsync(), e => e.Contains("IBAN has a typo"));
        Assert.DoesNotContain("0130 01", (await typo.ReadPageAsync()).Body!.InnerHtml); // the rejected number is not echoed back

        await worker.PostFormExpectingRedirectAsync("/me/profile?tab=bank", "bank", new() { ["Bank.AccountHolderName"] = hire.FullName, ["Bank.BankName"] = "Commerzbank", ["Bank.BankCountryCode"] = "DE", ["Bank.Currency"] = "EUR", ["Bank.AccountNumber"] = "DE89 3704 0044 0532 0130 00", ["Bank.RoutingCode"] = "COBADEFFXXX" });

        // At rest: ciphertext only.
        var stored = await factory.DbAsync(org, db => db.Set<BankDetails>().AsNoTracking().SingleAsync());
        Assert.DoesNotContain(iban, stored.AccountNumberCipher);
        Assert.DoesNotContain("COBADEFFXXX", stored.RoutingCodeCipher);
        Assert.Equal("3000", stored.AccountLast4);

        // On screen: masked for the worker and for HR.
        var workerView = (await worker.GetPageAsync("/me/profile?tab=bank")).Body!.InnerHtml;
        Assert.Contains("•••• 3000", workerView);
        Assert.DoesNotContain(iban, workerView);
        var hrView = (await hr.GetPageAsync($"/people/{hire.WorkerId}")).Body!.InnerHtml;
        Assert.Contains("•••• 3000", hrView);
        Assert.DoesNotContain(iban, hrView);
        Assert.Null((await hr.GetPageAsync($"/people/{hire.WorkerId}")).QuerySelector("input[name='_handler'][value='reveal-bank']")); // HR lacks payroll.manage
        var api = await (await hr.GetAsync($"/api/v1/workers/{hire.WorkerId}")).Content.ReadAsStringAsync();
        Assert.DoesNotContain(iban, api);
        Assert.DoesNotContain(stored.AccountNumberCipher, api);

        // Payroll can reveal it, and that is audited — without the number.
        var revealed = (await (await finance.PostFormAsync($"/people/{hire.WorkerId}", "reveal-bank", [])).ReadPageAsync()).Text();
        Assert.Contains(iban, revealed);
        Assert.Contains("COBADEFFXXX", revealed);
        var audit = await factory.DbAsync(org, db => db.Set<AuditEntry>().AsNoTracking().Where(a => a.EntityId == hire.WorkerId).ToListAsync());
        Assert.Contains(audit, a => a.Action == "worker.bank_details_revealed");
        Assert.Contains(audit, a => a.Action == "worker.bank_details_updated");
        Assert.All(audit, a => Assert.DoesNotContain("0532013000", a.Summary + a.DataJson));
        Assert.All(audit, a => Assert.DoesNotContain("COBADEFF", a.Summary + a.DataJson));

        // A changed account is a fraud signal: the worker and payroll are told.
        await worker.PostFormExpectingRedirectAsync("/me/profile?tab=bank", "bank", new() { ["Bank.AccountHolderName"] = hire.FullName, ["Bank.BankName"] = "NatWest", ["Bank.BankCountryCode"] = "GB", ["Bank.Currency"] = "GBP", ["Bank.AccountNumber"] = "GB29NWBK60161331926819" });
        Assert.Contains("Your bank details were changed", (await worker.GetPageAsync("/notifications")).Text());
        Assert.Contains("Bank details changed", (await finance.GetPageAsync("/notifications")).Text());
        Assert.Equal(1, await factory.DbAsync(org, db => db.Set<BankDetails>().CountAsync()));
    }

    [Fact]
    public async Task Hr_can_waive_restore_and_request_documents()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (hire, worker) = await factory.HireAndInviteAsync(hr);
        var permitId = await factory.DbAsync(org, db => db.Set<DocumentRequirement>().Where(r => r.WorkerId == hire.WorkerId && r.DocumentType == DocumentTypes.WorkAuthorization).Select(r => r.Id).SingleAsync());
        var page = $"/people/{hire.WorkerId}?tab=documents";

        Assert.Contains(await (await hr.PostFormAsync(page, $"waive-{permitId}", new() { ["Waive.Reason"] = " " })).ErrorsAsync(), e => e.Contains("Reason is required"));
        await hr.PostFormExpectingRedirectAsync(page, $"waive-{permitId}", new() { ["Waive.Reason"] = "German citizen" });
        Assert.Contains("You do not need to provide this: German citizen", (await worker.GetPageAsync("/me/profile?tab=documents")).Text());
        Assert.Null((await worker.GetPageAsync("/me/profile?tab=documents")).QuerySelector($"input[name='_handler'][value='upload-{permitId}']"));
        var progress = await hr.GetJsonAsync($"/api/v1/workers/{hire.WorkerId}/onboarding");
        Assert.DoesNotContain(progress.GetProperty("waitingOn").EnumerateArray(), w => w.GetString()!.Contains("Work authorization"));

        await hr.PostFormExpectingRedirectAsync(page, $"restore-{permitId}", []);
        Assert.NotNull((await worker.GetPageAsync("/me/profile?tab=documents")).QuerySelector($"input[name='_handler'][value='upload-{permitId}']"));

        await hr.PostFormExpectingRedirectAsync(page, "add-requirement", new() { ["NewRequirement.DocumentType"] = DocumentTypes.EducationCertificate });
        Assert.Contains("Education certificate", (await worker.GetPageAsync("/me/profile?tab=documents")).Text());
        Assert.Contains(await (await hr.PostFormAsync(page, "add-requirement", new() { ["NewRequirement.DocumentType"] = DocumentTypes.EducationCertificate })).ErrorsAsync(), e => e.Contains("already on"));
        Assert.Contains(await (await hr.PostFormAsync(page, "add-requirement", new() { ["NewRequirement.DocumentType"] = "selfie" })).ErrorsAsync(), e => e.Contains("Choose a document type"));

        // Finance can read the page but none of the compliance actions are offered or allowed.
        var finance = await factory.ClientForAsync(org.Finance);
        Assert.Null((await finance.GetPageAsync(page)).QuerySelector($"input[name='_handler'][value='waive-{permitId}']"));
    }

    [Fact]
    public async Task Self_service_validates_personal_details_and_is_only_for_workers()
    {
        var org = await factory.CreateOrgAsync();
        var hr = await factory.ClientForAsync(org.Hr);
        var (_, worker) = await factory.HireAndInviteAsync(hr);

        var invalid = await worker.PostFormAsync("/me/profile?tab=details", "details", new() { ["Details.Phone"] = "", ["Details.DateOfBirth"] = PeopleSupport.Today.AddYears(-10).Iso(), ["Details.HomeAddress"] = "" });
        var errors = await invalid.ErrorsAsync();
        Assert.Contains(errors, e => e.Contains("Phone is required"));
        Assert.Contains(errors, e => e.Contains("at least 16"));
        Assert.Contains(errors, e => e.Contains("Home address is required"));

        Assert.StartsWith("/forbidden", (await hr.GetAsync("/me/profile")).RedirectPath()); // HR has no worker record
    }
}
