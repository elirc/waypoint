using System.Text;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Integrations;
using Waypoint.Application.Reporting;
using Waypoint.Application.TimeOff;
using Waypoint.Domain.Benefits;
using Waypoint.Domain.Common;
using Waypoint.Domain.Expenses;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Integrations;
using Waypoint.Domain.Platform;
using Waypoint.Domain.TimeOff;
using Waypoint.Domain.Workforce;
using DomainDelivery = Waypoint.Domain.Integrations.WebhookDelivery;

namespace Waypoint.Infrastructure.Manage;

/// <summary>
/// Demo data for every Manage screen. Everything is dated relative to "today" so the demo never looks stale, and
/// everything goes through the same domain methods the product uses — a seeder that pokes columns directly would
/// produce states the real system can never reach.
/// </summary>
public sealed class ManageDemoSeeder(IAppDb db, LeaveBalances balances, ISecretProtector protector, IFileStorage storage, IAuditLog audit, TimeProvider clock) : IDemoSeeder
{
    public int Order => 300;

    public async Task SeedAsync(DemoSeedContext context, CancellationToken ct)
    {
        var organizationId = context.OrganizationId;
        var today = clock.Today();
        var now = clock.GetUtcNow();
        var workers = await db.Set<Worker>().ToDictionaryAsync(w => w.Email, ct); // the demo organization has ten workers
        Worker Person(string first) => workers.Values.First(w => w.FirstName == first);
        var (emily, lukas, aiko, priya, james, camille, sofia) = (Person("Emily"), Person("Lukas"), Person("Aiko"), Person("Priya"), Person("James"), Person("Camille"), Person("Sofia"));

        // ── Time off: policies, two leave years, a spread of requests ───────────────
        db.Set<LeavePolicy>().Add(LeavePolicy.Create(organizationId, "DE", LeaveType.Annual, 28m, 5m));
        db.Set<LeavePolicy>().Add(LeavePolicy.Create(organizationId, "GB", LeaveType.Annual, 30m, 5m));
        db.Set<LeavePolicy>().Add(LeavePolicy.Create(organizationId, "IN", LeaveType.Sick, 12m, 0m));
        await db.SaveChangesAsync(ct); // the grants below read these policies back

        var employees = workers.Values.Where(w => w.Type == WorkerType.EorEmployee && w.Status == WorkerStatus.Active).ToList();
        await balances.GrantYearAsync(employees, today.Year - 1, new DateOnly(today.Year - 1, 1, 1), ct);
        await db.SaveChangesAsync(ct);
        await balances.GrantYearAsync(employees, today.Year, new DateOnly(today.Year, 1, 1), ct);
        await db.SaveChangesAsync(ct);

        DateOnly Workday(Worker worker, DateOnly date, int step = 1)
        {
            while (!LeaveCalculator.IsWorkingDay(worker.CountryCode, date))
            {
                date = date.AddDays(step);
            }

            return date;
        }

        // Keeps a demo range inside one leave year, whatever day the demo is seeded on.
        (DateOnly Start, DateOnly End) Range(Worker worker, int offsetDays, int length)
        {
            var start = Workday(worker, today.AddDays(offsetDays));
            var end = Workday(worker, start.AddDays(length - 1), -1);
            if (end.Year != start.Year)
            {
                end = Workday(worker, new DateOnly(start.Year, 12, 31), -1);
            }

            return (start, end < start ? start : end);
        }

        LeaveRequest Leave(Worker worker, LeaveType type, int offsetDays, int length, string? note, bool halfDay = false)
        {
            var (start, end) = Range(worker, offsetDays, length);
            var endsAtMidday = halfDay && start != end;
            var parts = LeaveCalculator.WorkingDays(worker.CountryCode, start, end, false, endsAtMidday);
            // "Requested" two weeks before it starts (or today for future leave) — time is an input to the domain.
            var requestedOn = start.AddDays(-14) < today ? start.AddDays(-14) : today;
            var request = LeaveRequest.Submit(organizationId, worker.Id, type, start, end, false, endsAtMidday, parts, note, requestedOn, now.AddDays(requestedOn.DayNumber - today.DayNumber));
            db.Set<LeaveRequest>().Add(request);
            db.Set<LeaveDay>().AddRange(parts.Select(p => LeaveDay.Create(request, p)));
            return request;
        }

        void Approve(LeaveRequest request, string approver)
        {
            request.Approve(null, approver, request.RequestedAt.AddHours(20));
            if (LeaveTypes.TracksBalance(request.Type))
            {
                db.Set<LeaveLedgerEntry>().Add(LeaveLedgerEntry.Taken(request, DateOnly.FromDateTime(request.RequestedAt.UtcDateTime).AddDays(1)));
            }

            audit.Record("leave_request.approved", nameof(LeaveRequest), request.Id, $"Approved {request.Days:0.#} days of {request.Type.ToString().ToLowerInvariant()} leave ({approver})");
        }

        Approve(Leave(lukas, LeaveType.Annual, -70, 5, "Family trip"), "Emily Clarke");
        Approve(Leave(lukas, LeaveType.Unpaid, -24, 2, "Moving house — agreed unpaid"), "Hannah Reyes");
        Leave(lukas, LeaveType.Annual, 21, 4, "Long weekend in the Alps", halfDay: true);
        Approve(Leave(aiko, LeaveType.Annual, -2, 6, "Visiting family in Osaka"), "Emily Clarke");
        Leave(aiko, LeaveType.Annual, 35, 3, null);
        Leave(priya, LeaveType.Sick, -1, 1, "Flu");
        Approve(Leave(priya, LeaveType.Annual, -45, 3, "Diwali"), "Emily Clarke");
        Approve(Leave(emily, LeaveType.Annual, 12, 5, "Half-term holiday"), "Hannah Reyes");
        Approve(Leave(james, LeaveType.Sick, -12, 2, null), "Hannah Reyes");
        Leave(james, LeaveType.Annual, 28, 5, "Wedding in Abuja");
        var rejected = Leave(camille, LeaveType.Annual, 9, 8, "Ski trip");
        rejected.Reject(null, "Hannah Reyes", "Quarter-end close: only one account executive can be away that week. Could you move it a week later?", now.AddDays(-1));
        db.Set<LeaveLedgerEntry>().Add(LeaveLedgerEntry.Adjustment(organizationId, camille.Id, LeaveType.Annual, today.Year, 1m, "Worked the 14 July public holiday for a customer launch", today.AddDays(-20)));
        foreach (var worker in employees)
        {
            if (!await db.Set<LeaveAccount>().AnyAsync(a => a.WorkerId == worker.Id, ct))
            {
                db.Set<LeaveAccount>().Add(LeaveAccount.Open(organizationId, worker.Id));
            }
        }

        // ── Expenses: limits and claims in every state ──────────────────────────────
        db.Set<ExpenseLimit>().Add(ExpenseLimit.Create(organizationId, ExpenseCategory.Meals, new Money(75m, "USD")));
        db.Set<ExpenseLimit>().Add(ExpenseLimit.Create(organizationId, ExpenseCategory.Accommodation, new Money(300m, "USD")));
        db.Set<ExpenseLimit>().Add(ExpenseLimit.Create(organizationId, ExpenseCategory.Travel, new Money(1500m, "USD")));
        db.Set<ExpenseLimit>().Add(ExpenseLimit.Create(organizationId, ExpenseCategory.Equipment, new Money(1000m, "USD")));

        using var receipt = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.4\n% Waypoint demo receipt\n1 0 obj << /Type /Catalog >> endobj\ntrailer << /Root 1 0 R >>\n%%EOF\n"));
        var receiptFile = await storage.SaveAsync(receipt, "train-berlin-munich.pdf", "application/pdf", "expense_receipt", lukas.Id, Permissions.ExpensesApprove, ct);

        ExpenseClaim Claim(Worker worker, ExpenseCategory category, int daysAgo, decimal amount, string currency, string description, decimal? limitUsd = null, string? justification = null, Guid? receiptId = null)
        {
            var money = new Money(amount, currency);
            decimal? limit = limitUsd is { } usd ? IndicativeRates.Convert(new Money(usd, "USD"), currency).Amount : null;
            var claim = ExpenseClaim.Submit(organizationId, worker.Id, category, today.AddDays(-daysAgo), money, description, receiptId, limit, justification, today.AddDays(-Math.Max(0, daysAgo - 2)), now.AddDays(-Math.Max(0, daysAgo - 2)));
            db.Set<ExpenseClaim>().Add(claim);
            return claim;
        }

        void ApproveClaim(ExpenseClaim claim, Worker worker, int daysAgo, string approver)
        {
            var payCurrency = worker.Compensation.Currency;
            claim.Approve(null, approver, payCurrency, IndicativeRates.Rate(claim.Amount.Currency, payCurrency), today.AddDays(-daysAgo), now.AddDays(-daysAgo));
            audit.Record("expense_claim.approved", nameof(ExpenseClaim), claim.Id, $"Approved {worker.FullName}'s claim of {claim.Amount}; reimbursing {claim.Reimbursement} ({approver})");
        }

        ApproveClaim(Claim(lukas, ExpenseCategory.Travel, 16, 412.80m, "EUR", "Train Berlin–Munich return, customer workshop", 1500m, receiptId: receiptFile.Id), lukas, 12, "Farid Haddad");
        Claim(lukas, ExpenseCategory.Meals, 4, 38.50m, "EUR", "Team lunch after the release", 75m);
        Claim(lukas, ExpenseCategory.Training, 6, 499m, "USD", "Conference ticket (paid in US dollars on a personal card)");
        Claim(aiko, ExpenseCategory.Equipment, 9, 24_800m, "JPY", "Graphics tablet pen and nibs", 1000m);
        Claim(aiko, ExpenseCategory.Software, 5, 3_300m, "JPY", "Font licence, monthly");
        Claim(aiko, ExpenseCategory.Software, 5, 3_300m, "JPY", "Font licence");
        var reimbursed = Claim(priya, ExpenseCategory.Training, 40, 18_500m, "INR", "ISTQB advanced exam fee");
        ApproveClaim(reimbursed, priya, 35, "Farid Haddad");
        reimbursed.MarkReimbursed(Guid.CreateVersion7(), now.AddDays(-15));
        Claim(james, ExpenseCategory.Meals, 7, 185_000m, "NGN", "Dinner with the Lagos customer advisory board (8 people)", 75m, "Customer dinner for eight, approved in advance by the VP of Customer Success.");
        Claim(emily, ExpenseCategory.Travel, 3, 64.20m, "GBP", "Taxi to the airport, 5:10 am flight", 1500m);
        var declined = Claim(camille, ExpenseCategory.Travel, 11, 96m, "EUR", "Parking, Lyon trade fair", 1500m);
        declined.Reject(null, "Farid Haddad", "The receipt is missing. Please attach it and send the claim again.", now.AddDays(-6));

        // ── Benefits: plans by country, a few enrollments ───────────────────────────
        BenefitPlan Plan(string name, BenefitKind kind, string country, string provider, string description, decimal employer, decimal employee,
            BenefitEligibility eligibility = BenefitEligibility.EmployeesOnly, DateOnly? opens = null, DateOnly? closes = null)
        {
            var plan = BenefitPlan.Create(organizationId, name, kind, country, provider, description, employer, employee, eligibility, opens, closes);
            db.Set<BenefitPlan>().Add(plan);
            return plan;
        }

        void Enroll(BenefitPlan plan, Worker worker, int monthsAgo)
        {
            var enrolledOn = today.AddMonths(-monthsAgo);
            db.Set<BenefitEnrollment>().Add(BenefitEnrollment.Enroll(plan, worker.Id, enrolledOn, now.AddDays(enrolledOn.DayNumber - today.DayNumber)));
        }

        var deHealth = Plan("Private health top-up", BenefitKind.Health, "DE", "Nordlicht Versicherung", "Single-room hospital cover, dental up to EUR 1,000 a year and vision.", 180m, 45m);
        Plan("Company pension", BenefitKind.Pension, "DE", "Rheinwerk Vorsorge", "Employer-matched pension on top of the statutory scheme. Enrollment once a year.", 120m, 60m,
            opens: new DateOnly(today.Year, today.Month, 1), closes: new DateOnly(today.Year, today.Month, 1).AddMonths(1).AddDays(-1));
        var gbMedical = Plan("Private medical cover", BenefitKind.Health, "GB", "Harbourline Health", "Private GP, diagnostics and physiotherapy.", 95m, 20m);
        var jpWellness = Plan("Wellness stipend", BenefitKind.Wellness, "JP", "Paid with salary", "Monthly allowance for gym, sport or mental-health apps. No employee contribution.", 10_000m, 0m);
        var inHealth = Plan("Group health insurance", BenefitKind.Health, "IN", "Sahyadri General", "Hospitalisation cover of INR 5 lakh for the employee and dependants.", 2_500m, 500m);
        Plan("Complementary health (mutuelle)", BenefitKind.Health, "FR", "Mutuelle des Quais", "Top-up to the statutory scheme: optical, dental and hospital.", 60m, 30m);
        Plan("Health maintenance plan", BenefitKind.Health, "NG", "Savannah HMO", "Outpatient and inpatient care across partner hospitals.", 45_000m, 10_000m);
        Plan("Coworking stipend", BenefitKind.Wellness, "ES", "Paid on invoice", "Monthly contribution towards a coworking desk for contractors.", 150m, 0m, BenefitEligibility.ContractorsOnly);
        Plan("Life insurance (closed)", BenefitKind.LifeInsurance, "GB", "Harbourline Life", "Replaced by the group scheme.", 12m, 0m).Archive();
        Enroll(deHealth, lukas, 3);
        Enroll(gbMedical, emily, 5);
        Enroll(jpWellness, aiko, 2);
        db.Set<BenefitEnrollment>().Add(BenefitEnrollment.Waive(inHealth, priya.Id, now.AddDays(-30)));
        _ = sofia; // the contractor persona: sees the coworking stipend on /me/benefits and can enroll

        // ── Webhooks: a paused and an auto-disabled subscription with history ───────
        // Deliberately not "Active": the background sender must never call out to the internet from demo data.
        WebhookSubscription Subscription(string url, string description, params string[] events)
        {
            var secret = "whsec_" + Convert.ToHexStringLower(Guid.CreateVersion7().ToByteArray());
            var subscription = WebhookSubscription.Create(organizationId, url, description, events, protector.Protect(secret), secret[^4..]);
            db.Set<WebhookSubscription>().Add(subscription);
            return subscription;
        }

        DomainDelivery Delivery(WebhookSubscription subscription, string eventType, int hoursAgo, string payload)
        {
            var at = now.AddHours(-hoursAgo);
            var eventId = Guid.CreateVersion7();
            var delivery = DomainDelivery.Create(organizationId, subscription.Id, eventId, eventType, WebhookEvents.Body(eventId, eventType, organizationId, at, payload), at);
            db.Set<DomainDelivery>().Add(delivery);
            return delivery;
        }

        var hris = Subscription("https://hris.acme.test/hooks/waypoint", "HRIS sync (staging)", "worker.*", "leave_request.approved");
        Delivery(hris, "worker.activated", 96, $$"""{"workerId":"{{camille.Id}}","startDate":"2025-09-01"}""").RecordSuccess(200, "{\"ok\":true}", 184, now.AddHours(-96));
        Delivery(hris, "leave_request.approved", 50, $$"""{"workerId":"{{lukas.Id}}","type":"Annual","days":5}""").RecordSuccess(202, null, 231, now.AddHours(-50));
        var flaky = Delivery(hris, "worker.compensation_changed", 30, $$"""{"workerId":"{{priya.Id}}","amount":2400000,"currency":"INR"}""");
        flaky.RecordFailure(503, "HTTP 503", "Service Unavailable", 9120, now.AddHours(-30));
        flaky.RecordSuccess(200, "{\"ok\":true}", 402, now.AddHours(-29));
        hris.RecordSuccess(now.AddHours(-29));
        hris.Pause();

        var bi = Subscription("https://bi.acme.test/ingest/waypoint-events", "Data warehouse ingest", "*");
        var dead = Delivery(bi, "expense_claim.approved", 20, $$"""{"claimId":"{{reimbursed.Id}}","workerId":"{{priya.Id}}"}""");
        for (var i = 0; i < DomainDelivery.MaxAttempts; i++)
        {
            dead.RecordFailure(null, "Connection failed: No such host is known. (bi.acme.test:443)", null, 35, now.AddHours(-20 + i));
        }

        for (var i = 0; i < WebhookSubscription.AutoDisableAfterFailures; i++)
        {
            bi.RecordFailure("Connection failed: No such host is known. (bi.acme.test:443)", now.AddHours(-20 + i));
        }

        // ── Operations console: one dead letter to retry ────────────────────────────
        var stuck = OutboxMessage.Create(organizationId, "integration.sync_requested", """{"target":"hris","reason":"demo"}""", now.AddDays(-2));
        for (var i = 0; i < OutboxMessage.MaxAttempts; i++)
        {
            stuck.MarkFailed("Subscriber timed out talking to the HRIS connector (demo data: retry it to see it clear).", now.AddDays(-2).AddMinutes(i * 10));
        }

        db.Set<OutboxMessage>().Add(stuck);

        audit.Record("leave_policy.saved", nameof(LeavePolicy), organizationId, "Germany annual leave: 28 days a year, carry over up to 5");
        audit.Record("expense_limit.saved", nameof(ExpenseLimit), organizationId, "Set the meals expense limit to 75.00 USD per claim");
        audit.Record("webhook.paused", nameof(WebhookSubscription), hris.Id, "Paused webhook to hris.acme.test");
        audit.Record("benefit_plan.created", nameof(BenefitPlan), deHealth.Id, "Created health plan 'Private health top-up' for Germany");
    }
}
