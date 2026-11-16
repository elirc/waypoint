# 30 — Time off: a ledger, not a number

> **You will learn:** why a leave balance is stored as a list of movements instead of one number; how to
> count working days across weekends, public holidays and half days; how a statutory minimum becomes an
> invariant that no screen can bypass; and how to stop two approvals from overdrawing the same balance.
> **Code:** `src/Waypoint.Domain/TimeOff/`, `src/Waypoint.Application/TimeOff/`,
> `src/Waypoint.Web/Components/Pages/Manage/{MyTimeOff,TimeOffPage,LeavePoliciesPage}.razor`,
> `tests/Waypoint.UnitTests/Manage/TimeOffDomainTests.cs`, `tests/Waypoint.IntegrationTests/Manage/TimeOffTests.cs`.

## The problem

An Employer of Record (EOR — the company that legally employs someone on a client's behalf) must give each
employee at least the paid holiday their country's law requires, track what they have used, and prove it later.

A worked example. Lukas works in Germany. The law gives him 20 days of annual leave; Acme's own policy is more
generous: 28 days, and up to 5 unused days may be carried into the next year. On 1 January 2026 he has
28 + 5 carried over = **33 days**. He takes Mon 7 – Fri 11 September (5 working days), and asks for
Mon 7 – Thu 10 December with the Thursday as a half day (3.5 days). Before that request is decided his page shows
*"5 taken · 3.5 pending · 33 granted → 24.5 available"*.

Every one of those numbers must be explainable months later, to Lukas, to HR and possibly to a labour court.

## Options we considered

**How to store a balance**

- *A mutable number per worker and leave type* (`remaining_days = 24.5`). Simple to read. Rejected: when the number
  is wrong, nobody can say why. Every bug becomes an archaeology project, and a retried request can subtract twice.
- *Recompute from requests every time* (entitlement minus approved requests). No stored balance at all. Rejected:
  it cannot express things that are not requests — carry-over, a manual correction, a prorated first year.
- **A ledger (chosen).** Each change is a row in `leave_ledger_entries`: a grant (+28), a carry-over (+5),
  leave taken (−5), a cancellation (+5), a manual adjustment. The balance is the sum. Entries are never edited
  or deleted — the entity has no method that could. Accountants have done this for five hundred years for
  the same reason: you correct a mistake with a new line, so the mistake and its correction both stay visible.

**How entitlement arrives: upfront grant or accrual**

- *Accrual*: the worker earns 1/12 of the year each month. It matches how US companies think about "PTO", and it
  limits what a leaver has taken but not earned. It needs a scheduled job, and people cannot book a summer
  holiday in January without going negative.
- **Upfront grant (chosen)**: the whole year is granted on 1 January, prorated in the first year. It is what
  statutory leave in most of our fifteen countries looks like, it needs no scheduler, and it makes the ledger easy
  to read. The cost: someone who leaves in March may have used leave they would not have "earned" under accrual.
  A real product settles that in the final payslip. Accrual is the mid-level exercise below.

**Where holidays come from**

- *A third-party holiday API*: accurate, includes moving feasts. Rejected for this build: an external dependency
  inside a domain calculation, and non-deterministic tests.
- *A table per organization*: flexible. Rejected for now: fifteen countries of seed data and an admin screen, for
  little teaching value.
- **A small calendar in code (chosen)**, the same decision the foundation made for country rules: fixed-date
  national holidays only (`HolidayCalendar`). It is honest about its limits — Easter, Thanksgiving and regional
  holidays are missing — and adding them is an exercise.

**What to do when a request crosses 31 December**

- *Split it across two leave years automatically.* Correct, but every later step (approve, cancel, restore) then
  touches two balances. Rejected.
- **Refuse it and ask for two requests (chosen).** One request is charged to exactly one leave year. Slightly more
  typing once a year; much less code that can be wrong.

## What we built and in what order

1. **Pure calculators first** (`LeaveCalculator`, `HolidayCalendar`). No database, no clock. Working days,
   proration and carry-over were unit-tested before any entity existed, because every later rule depends on them.

   ```csharp
   public static decimal ProratedEntitlement(decimal annualDays, DateOnly startDate, int leaveYear)
   {
       if (startDate.Year < leaveYear) return annualDays;
       if (startDate.Year > leaveYear) return 0m;
       var daysInYear = DateTime.IsLeapYear(leaveYear) ? 366m : 365m;
       var remaining = new DateOnly(leaveYear, 12, 31).DayNumber - startDate.DayNumber + 1;
       var raw = annualDays * remaining / daysInYear;
       return Math.Min(annualDays, Math.Ceiling(raw * 2m) / 2m);   // round UP to a half day
   }
   ```

   Someone starting on 1 July with 28 days a year gets 28 × 184 / 365 = 14.115…, rounded **up** to 14.5.
   Rounding in the worker's favour is a decision, not an accident: rounding down could take the grant below
   the statutory share.

2. **The policy with its floor** (`LeavePolicy`). `CountryProfile.StatutoryAnnualLeaveDays` is checked inside
   `LeavePolicy.Change`, so the page, the API and any future import all hit the same guard. The use case repeats
   the check to produce a message next to the field; the entity is the one that cannot be skipped.

3. **The request state machine** (`LeaveRequest`): Pending → Approved / Rejected / Cancelled. The number of days
   is computed at submission and stored. If the holiday calendar changes next year, an approved request does not
   silently change size.

4. **The ledger and its keys** (`LeaveLedgerEntry`). Each kind of entry has an *idempotency key* — a string that
   identifies the movement: `grant:{worker}:{type}:{year}`, `taken:{request}`, `restored:{request}`. A unique
   index on `(organization_id, idempotency_key)` makes "write the same movement twice" a database error.
   *Idempotent* means doing it again has no further effect.

5. **Granting** (`LeaveBalances.GrantYearAsync`), called from two places: the `worker.activated` outbox
   subscriber, and HR's "Open {year}" button, which also writes capped carry-over. Both are safe to repeat.

6. **Use cases and pages**, last: submit, approve, reject, cancel, adjust, the team calendar, balances.

Approval is the moment days leave the balance. A *pending* request holds no ledger entry; instead "available"
is `granted − taken − pending`, so two pending requests cannot both claim the same days.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| The outbox delivers `worker.activated` twice | keyed grant entries + unique index | `Activation_event_grants_the_leave_year_exactly_once_even_when_handled_twice` |
| Two approvals for one worker race and overdraw | every leave write bumps the worker's `LeaveAccount` row; the second commit fails the `xmin` concurrency check | `Two_writers_for_the_same_workers_leave_cannot_both_commit` |
| A people manager approves another team's request, or their own | `ManagerScope` in the query (404) and a self-check (403) | `People_manager_sees_and_decides_only_for_direct_reports_and_never_for_themselves` |
| Policy set below the legal minimum | invariant on the entity | `A_policy_can_be_more_generous_than_the_statutory_minimum_but_never_less` |
| Cancelled leave "loses" the history | a `Restored` entry is added; `Taken` stays | `Cancelling_approved_leave_before_it_starts_gives_the_days_back_as_a_new_ledger_entry` |
| Another organization guesses a request id | tenant filter → 404 | `Another_organization_cannot_see_or_decide_a_leave_request` |
| A request for a weekend, or across New Year | domain codes `no_working_days`, `spans_leave_years` | `Impossible_requests_are_refused_with_a_stable_code` |

`LeaveAccount` deserves a sentence. It is one row per worker that stores *no balance* — only a revision counter.
Its only job is to be a thing two transactions cannot both update. We rejected `SELECT … FOR UPDATE` on the worker
row because the application layer may not write SQL (it only sees `IAppDb`), and we rejected a cached balance
column because it would be a second source of truth beside the ledger.

## What actually went wrong while building it

- **A query that compiled and would have failed at run time.** The first version built
  `new LeaveRequestDto(…)` in a shared method and then added `.Where(r => r.Status == …)` and `.OrderBy(…)` on
  the result. EF Core cannot translate a filter on a property of a record that was built through its
  *constructor* (it can for anonymous types and for `new X { A = … }`). It was caught on re-reading, before the
  first run, and the fix is the pattern now used everywhere in the module: filter and order on entities, project
  to the DTO last (`Rows(...)` then `Project(...)` in `TimeOffQueries`).
- **A test that passed today and would fail in December.** The "not enough balance" test asked for 19 days
  starting 30 days from now. Run in mid-November, the date helper moved the range into January — a year with a
  fresh 25-day balance — and the request would have *succeeded*. The application reads the real clock, so tests
  derive dates from it (`ManageTestSupport.LeaveDates`) and assert things that are true in any month.
- **Which error for "approve your own request"?** The scope check ran first, so a manager approving their own
  request got 404 "not found" — for a request they could see on their own page. The test expected 403. The
  checks were reordered: self first (explain), scope second (hide).
- **Known limitation, not fixed:** carry-over is calculated when the next year is opened. Leave taken in the old
  year *after* that is not reflected. Pending requests are subtracted to be conservative; anything else needs a
  manual adjustment.

## Working with an agent on this

The brief said "a ledger of balance movements rather than a mutable number" and "pick one of accrual or upfront
grant, justify it". That is the right level: it fixes the property that matters and leaves the mechanism open.
What the agent had to decide alone — and therefore wrote down here — was that requests cannot span years, that
contractors have no leave balance, and that half-day overlaps on the same date are refused.

Verification was three layers: unit tests on the calculators and state machines, integration tests through
real form posts, and a headless-browser walk-through as Lukas (request) and Emily (approve) that also checked
every page at 375 px wide in light and dark mode.

One more thing an agent run teaches: check where you are. This agent's worktree had been cut from the wrong
repository. It found the real one, cloned it into its own folder and worked there — and said so in its handoff —
instead of either stopping or editing the shared checkout.

A prompt worth reusing:

> "List every place where this feature reads a value and later writes based on it. For each, say what happens if
> two requests do it at the same moment, and name the test that proves the guard."

## Exercises

- **Junior:** add Easter Monday to the German and British calendars. It moves every year, so you need the date
  of Easter (look up the "anonymous Gregorian algorithm"). Done when `LeaveCalculatorTests` has a case showing
  6 April 2026 is not a working day in Germany and all existing tests still pass.
- **Mid-level:** implement monthly accrual as an alternative grant strategy. Watch for: the ledger key (one entry
  per month, not per year), rounding that must add up to the annual figure exactly, what "available" means when
  someone books ahead of accrual, and how `OpenYearAsync` and the activation subscriber choose a strategy.
