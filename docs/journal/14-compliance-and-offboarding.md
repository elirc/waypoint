# 14 — Compliance, compensation changes and offboarding

*Entry dated 15–16 November 2026. Written by the People agent.*

> **You will learn:** how to make "things that happen when a date arrives" testable by passing the date in; what *idempotent* means for a scheduled job and how to get it without a lock; how to turn a derived status into SQL that the database can filter and page; and how notice-period rules become a pure function with field-level error messages.
> **Code:** `src/Waypoint.Application/People/ComplianceAndLifecycle.cs`, `src/Waypoint.Domain/People/CompensationAndOffboarding.cs`, `src/Waypoint.Infrastructure/People/PeopleAdapters.cs` (`PeopleJobsWorker`), pages `CompliancePage`, `WorkerProfile` (Compensation tab, offboarding cards), `tests/Waypoint.IntegrationTests/People/LifecycleTests.cs`.

## The problem

Three things in a worker's life are driven by the calendar, not by a click.

**A document expires.** Aiko's work authorization is valid until 1 November. On 2 November she is working without valid papers and nobody pressed a button. HR needs a warning before that, and a list afterwards.

**A raise takes effect.** On 14 November HR records that Aiko's salary goes from 9,200,000 to 9,800,000 JPY *from 1 January*. Until then payroll must keep paying the old amount.

**Somebody leaves.** Camille in France resigns on 6 November. Her agreement says 30 days of notice, so her last working day can be 6 December at the earliest. On 7 December she is no longer engaged. Again, nobody clicks.

All three need the same two ingredients: a rule that takes a date, and something that runs the rule every day.

## Options we considered

### How does time-driven work get triggered?

- **A delayed message in the outbox** ("deliver `end_worker` on 7 December"). Elegant for one-off timers. But the foundation's outbox delivers as soon as possible; delayed delivery would mean changing a foundation table. And an end date can move or be cancelled, which means finding and cancelling a message.
- **A database scheduler (`pg_cron`).** Keeps working when the app is down. But business rules (domain events, audit entries, notifications) live in C#, and SQL that bypasses `Worker.End()` would skip all of them.
- **A hosted background service that calls a normal use case (chosen).** `PeopleJobsWorker` wakes every 30 minutes, loops over organizations, pins the tenant and calls `RunPeopleJobs.Handle(today)`. All rules stay in one place: the same entity methods the pages use.

The job does not *remember* anything. It asks the same question every time: "which rows are past due and still in the before-state?" That is what makes the next two properties possible.

### How do we test "what happens on 1 January"?

- **Replace the clock in tests.** Possible, and `TimeProvider` is injected everywhere. But the test host shares one clock among all tests, and the `DbContext` uses it for timestamps.
- **Pass the date as a parameter (chosen).** `RunPeopleJobs.Handle(DateOnly today, …)`. The hosted service passes today's date; a test passes any date it likes:

```csharp
Assert.Equal(0, (await factory.RunJobsAsync(org, effective.AddDays(-1))).CompensationChangesApplied);
Assert.Equal(1, (await factory.RunJobsAsync(org, effective)).CompensationChangesApplied);
Assert.Equal(0, (await factory.RunJobsAsync(org, effective)).CompensationChangesApplied);   // second run: nothing left to do
```

This is house rule 6 ("time is an input") applied one level up, to a whole use case.

### How do we stop a job from doing its work twice?

A job that runs every 30 minutes will see the same rows again. Two servers may run it at the same moment. **Idempotent** means: doing it twice has the same effect as doing it once.

- **A lock or a "job ran today" table.** Works, but it is a second source of truth that can be wrong (the job crashed after taking the lock…).
- **Make each step conditional on the state it changes (chosen).**

| Step | Selects rows where… | After the step the row… |
|---|---|---|
| End engagements | status is Offboarding and end date < today | is Ended |
| Apply pay changes | status is Scheduled and effective date ≤ today | is Applied |
| Backfill requirements | worker is engaged and has no requirement rows | has rows |
| Expiry reminders | approved, expiring within 60 days, reminder stage < stage due | has stage = stage due |

  A second run finds nothing. And if two servers race, both load the same worker, both call `End()`, and the second `SaveChanges` fails on the row's concurrency token (PostgreSQL's `xmin`), rolling back its outbox events with it. One `worker.ended` event, never two.

### "Today" in which time zone?

UTC, for every tenant. A worker in San Francisco whose last day is 6 December is marked Ended when the UTC date becomes 7 December — 4 p.m. on the 6th, local time, eight hours early. Rejected alternative: a time zone per country. The catalogue has none, and several countries have more than one. The consequence is small because payroll decides who is paid by *dates* (`Worker.IsEngagedDuring`), not by the moment the status flips, and portal access is not revoked automatically. It is still a known inaccuracy, and it is exercise 2.

### Where do the notice rules live?

In a pure function, `OffboardingPolicy.Validate(request, today)`, which returns a list of `(field, message)`. The use case gathers the inputs (contract notice, statutory notice, probation length, start date) and turns the list into the same field errors as any other validation. Rejected: guards inside `Worker.BeginOffboarding`. The foundation's method takes only an end date and a reason, and a domain guard throws on the first problem, while a form should show all of them.

The rules, each one a unit test:

| Reason | Notice owed | Extra rule |
|---|---|---|
| Resignation | The contract's notice period | — |
| Termination (employee) | The **longer** of contract and statute | A written reason is required and kept on file |
| Termination without notice | None | A documented cause of at least 30 characters |
| Any, during probation | At most 7 days | — |
| Contract end | None | Contractors only; an employee on an open-ended agreement cannot "end" |
| Early release agreed | None | — |

These are illustrative. Real terminations in most countries need in-country legal review before any date is promised.

## What we built and in what order

1. **`OffboardingPolicy` and `CompensationChange`**, pure, with tests. `CompensationChange.Apply` is the only path by which People changes pay, and it goes through the foundation's `Worker.ChangeCompensation`, so the `worker.compensation_changed` event that payroll listens for is always raised by the entity:

```csharp
public void Apply(Worker worker, DateOnly today, DateTimeOffset now)
{
    Guard.Against(Status != CompensationChangeStatus.Scheduled, "invalid_transition", $"This change is already {Status.ToString().ToLowerInvariant()}.");
    Guard.Against(worker.Id != WorkerId, "wrong_worker", "This change belongs to another worker.");
    Guard.Against(EffectiveFrom > today, "not_due", "This change is not effective yet.");
    worker.ChangeCompensation(New, NewBasis, EffectiveFrom);
    Status = CompensationChangeStatus.Applied;
    AppliedAt = now;
}
```

2. **`ChangeCompensation`.** Effective today or earlier: recorded and applied in one transaction. Later: recorded as Scheduled. Either way, if the worker has an agreement, a new contract version stating the new amount "with effect from" the date is issued in the same transaction (chapter 12). One scheduled change per worker, enforced by a partial unique index.

3. **`StartOffboarding` / `CancelOffboarding`**, with a four-item checklist (final pay, equipment, access, handover). People never calls Pay: the `worker.offboarding_started` and `worker.ended` events are the whole interface. Final pay is payroll's job.

4. **The compliance query.** Chapter 10 said status is derived. A screen that filters and pages by status across the whole workforce cannot load every row and call `Evaluate`. So the same rule is written a second time, as predicates the database can run:

```csharp
var missing  = live.Where(x => x.r.ApprovedDocumentId == null && x.r.Review != RequirementReview.PendingReview);
var review   = live.Where(x => x.r.Review == RequirementReview.PendingReview);
var expiring = live.Where(x => x.r.ApprovedDocumentId != null && x.r.ExpiresOn != null && x.r.ExpiresOn >= today && x.r.ExpiresOn <= horizon);
var expired  = live.Where(x => x.r.ApprovedDocumentId != null && x.r.ExpiresOn != null && x.r.ExpiresOn < today && x.r.Review != RequirementReview.PendingReview);
```

   Two copies of a rule is a risk. The mitigation is a test that seeds one requirement in each state and asserts that each tab contains exactly the row whose `Evaluate` result names that state.

5. **`RunPeopleJobs` and the hosted service.** One scope and one transaction per organization; a failure in one tenant is logged and the loop continues.

6. **Reminders.** Each approved document remembers the highest reminder stage already sent (60 days, 30 days, 7 days, expired). The job sends a reminder only when the stage due is higher than the stage stored.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| A scheduled raise is paid early | `Worker.Compensation` is untouched until `Apply` | `CompensationTests.A_future_change_is_scheduled_and_applied_exactly_once_on_its_date` |
| The job applies a change or ends a worker twice | State-conditional selection + row version | same test; `OffboardingTests.The_daily_job_ends_the_engagement_the_day_after_the_last_working_day_exactly_once` |
| A worker is ended on their last working day | `EndDate < today`, strictly | same test (run on the end date: 0 ended) |
| The same reminder every 30 minutes | Stage stored on the document | `ComplianceTests.Expiry_reminders_go_out_once_per_stage` |
| The job touches another tenant | Tenant pinned per scope; refuses to run without one | `OffboardingTests.The_job_only_touches_the_pinned_organization_and_needs_one` |
| Notice shorter than owed | `OffboardingPolicy` | `OffboardingPolicyTests` (10 cases), `OffboardingTests.Reasons_have_different_rules` |
| Two pending pay changes | Check + partial unique index | `CompensationTests.Only_one_change_can_be_pending_and_it_can_be_cancelled` |
| Yen with decimals after a raise | `Money.Rounded()` in `Record` | `CompensationTests` (9,800,000.6 → 9,800,001 JPY) |
| SQL tabs disagree with `Evaluate` | One row per state, asserted per tab | `ComplianceTests.Compliance_view_counts_and_tabs_agree_with_the_domain_rule` |
| A worker imported without onboarding has no requirements | Backfill step | `ComplianceTests.Workers_who_skipped_onboarding_get_their_countrys_requirements_backfilled_once` |

## What actually went wrong while building it

**The background job and the tests would have fought.** A hosted service that starts with the application also starts inside the integration test host. It would have ended workers and applied pay changes at unpredictable moments while tests were arranging data. The foundation's test factory turns its own outbox worker off through configuration, but that file is not mine to edit. The job therefore checks the hosting environment and does not run when it is `Testing`; tests call the use case with explicit dates. I am not fond of production code that knows the word "Testing". The cleaner fix is one line in the foundation's test factory (`People:Jobs:Enabled = false`), and it is requested in the handoff.

**A race that ends in a 500.** If two requests schedule a pay change for the same worker at the same instant, the unique index stops the second one — with a database exception that nothing translates into a 409 Conflict. Correctness holds; the error message does not. Translating unique violations needs provider-specific code that the application layer may not reference, so it belongs in the foundation. Reported, not hidden.

**One batch, one transaction.** `RunPeopleJobs` saves once per organization. If one row in the batch cannot be processed, the whole batch rolls back and is retried every 30 minutes with the same result: a "poison row" blocks its tenant's queue. A more robust version saves per worker. For a first version with rows that are validated on the way in, I judged one transaction per tenant acceptable, and I am recording that judgement so it can be challenged.

**The demo seeder is a second consumer of the domain.** It drives real domain methods rather than inserting rows, and that surfaced a rule I had written myself: a document cannot be *approved* with an expiry date in the past. To seed Aiko's expired permit, the seeder approves it "a year ago" with a date that was then in the future. Seed data that obeys the rules took a few more lines and means every demo row is a state the application can really reach. A test now runs the whole seeder and then signs in as the demo personas.

**A cancelled raise leaves a trail.** Cancelling a scheduled change after its amendment was issued produces a *third* contract version that restates the current pay. Correct, but three versions for "we changed our mind" is noisy. A draft-amendment state that can be withdrawn would be better.

## Working with an agent on this

The brief left the mechanism open on purpose: "a background job or an outbox-driven check — your design, make it testable with `TimeProvider`". Giving the constraint (testable time) and not the design let the agent pick the option that fits the foundation it had read. The result is "the date is a parameter", which is stricter than what was asked.

What the agent should always be asked for a scheduled process: *what happens on the second run, and what happens with two servers?* If the answer involves a flag in memory, it is wrong.

Verified by: the job tests above with explicit dates; and in the running demo, the log line `People jobs for …: PeopleJobsResult { WorkersEnded = 0, CompensationChangesApplied = 0, ExpiryNotices = 3, RequirementsCreated = 0 }` twenty seconds after start-up. (The server was not left running for the 30 minutes until the next pass; the "second run does nothing" property is what the tests above prove.)

A prompt worth reusing:

> This runs on a schedule. Show me the query that selects its work, the state change that removes a row from that query, and a test that runs it twice on the same date and asserts the second run does nothing.

## Exercises

- **Junior:** The reminder stages are 60, 30 and 7 days. Add a 14-day stage. Done when `Reminder_stage_depends_on_days_left` has two new rows, the compliance page footer names the new stage, and documents that already received the 7-day reminder do not get a 14-day one.
- **Mid-level:** Make the end of an engagement respect the worker's local midnight. Decide where a time zone comes from (country default? per worker?), how `RunPeopleJobs` computes "today" per worker without loading every worker, and what happens to a worker whose zone is unknown. Watch out for: the job running at 23:55 and 00:25 around a date change, daylight-saving days, and tests that must not depend on the machine's zone.
