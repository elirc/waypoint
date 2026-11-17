# 90 — Integration: merging three agents' work

> **You will learn:** what actually happens when three independently built modules meet; how to verify work
> you did not watch being done; why "all tests pass" on each branch says little about the merged system;
> and how to recover when an agent stops halfway.
> **Code:** `git log --graph` from `8002353` (foundation) to the merge commits; `tests/Waypoint.IntegrationTests/CrossModule/`;
> `src/Waypoint.Infrastructure/Persistence/Migrations/`.

## The problem

Chapter 06 described the plan: three agents, three worktrees, disjoint folders, pre-built seams, and an
orchestrator who re-verifies everything at the end. This chapter is the end. It records what the agents
reported, what re-running their checks showed, what broke when the modules met, and what was changed. It is
the most useful chapter in the journal for a mid-level engineer, because it is where plans meet reality.

## What the reports said, and what re-running them showed

| Module | Agent's report | Re-run by the orchestrator on the merged code |
|---|---|---|
| People | 227 tests green (94 People unit, 56 People integration), app exercised over HTTP as six personas | Merged cleanly; 227 green on the first run |
| Manage | 317 tests green (59 Manage integration), browser walk-through 31/32 + 66/66 phone checks | Merged with one conflict (both modules appended to `app.css`); 467 green on the first combined run |
| Pay | **No report.** The agent was stopped by a usage limit with its work uncommitted | Recovered from its worktree; 685 of 686 green on the first run; the one failure was a real bug (below) |

Two things are worth noticing. First, both completed reports were *accurate*. The process in chapter 06 —
ask for exact commands and counts, ask for doubts explicitly — produced honest reports, and the "known gaps"
sections turned out to be the best integration to-do list in the project. Second, accurate per-branch reports
still could not show the bugs in this chapter, because almost all of them only exist when two modules meet.

## What went wrong before any code met

### Two of three worktrees pointed at the wrong repository

The agent tooling creates each worktree from the repository the *session* started in. This session had started
in a folder that was not yet a git repository, so the tooling found a different repository higher up the
directory tree (an old, unrelated project in the user's home folder). Two of the three worktrees were checked out
at a commit of that project, with none of Waypoint's files in them.

Both affected agents noticed (the brief told them to read `CLAUDE.md` first; it was not there), found Waypoint on
disk, **cloned** it into their worktree folder and worked on a branch in the clone. That was the right recovery:
it kept isolation (their own build output) without touching the shared repository. Integration then fetched
their branches by path: `git fetch <clone path> people:people`.

*Lesson:* verify the environment you hand to an agent, not only the instructions. A one-line check after
launching — does each worktree contain the solution file at the expected commit? — would have caught it in
seconds. It is now in the orchestrator's notes.

### One agent stopped halfway

The Pay agent hit an account usage limit about an hour in. Its last message was mid-task. Nothing was committed.

What it left in its worktree was substantial: 52 files — domain, use cases, pages, API, 59 integration tests,
three unit-test files and all six journal chapters. The recovery:

1. Copy the files onto a `pay` branch of the real repository, unchanged, and build. It compiled against the
   already-merged People and Manage code on the first try — a direct payoff of the seams and ownership rules.
2. Run everything. 685 of 686 tests passed.
3. Commit the agent's work **exactly as it left it**, in its own commit, before changing anything. Then make the
   integration fixes as separate commits. `git log` now shows precisely what the agent wrote and what
   integration changed — which is the only way to make an honest statement about either.

The user chose to finish the remaining work with a different model (Claude Opus) rather than wait for the limit
to reset. The rest of this chapter, and chapters 91–92, were written in that phase.

## What broke when the modules met

### 1. Concurrent payouts deadlocked (a real production bug)

The one failing test sent five "pay this run" requests at once and expected one success and four `409 Conflict`s.
About one run in four, one request got a `500`. It never failed when run alone (twenty runs in a row), only
under the load of the whole suite — the classic signature of a race.

The server log had the answer: `40P01: deadlock detected … while inserting index tuple in relation
"ix_payments_organization_id_idempotency_key"`. Each request inserted one payment row per payslip. EF Core sends
inserts for one table **sorted by primary key**, and each request generated fresh keys, so request A might insert
"Lukas, then Aiko" while request B inserted "Aiko, then Lukas". Each blocked on the row the other had just
inserted into the unique index. PostgreSQL detected the cycle and killed one transaction.

Two things made it worse than a deadlock. EF Core classifies deadlocks as transient and, with no retry strategy
configured, wraps them in `InvalidOperationException("… likely due to a transient failure")` — so the Pay
module's careful "lost race → 409" check never saw the database error inside. The bug was invisible in the Pay
agent's own runs because it is timing-dependent.

The fix has two layers:

- **Serialize work on the aggregate.** A new foundation method, `IAppDb.LockForUpdateAsync<T>(id)`, issues
  `SELECT 1 FROM … WHERE id = @id FOR UPDATE` inside the transaction. The payout use case takes that lock on the
  run *before* reading it. The second request now waits, then reads the first request's committed payments and
  creates none. No race, so nothing to translate.
- **Translate what remains, everywhere.** `AppDbContext.SaveChangesAsync` unwraps EF's transient-failure wrapper,
  and `DatabaseRaces.IsLostRace` (unique violation, deadlock, serialization failure, by SQLSTATE) now maps to
  `409` in the API and to a friendly message on pages, in one place. This also fixed the People agent's reported
  "unique-index race returns 500" without touching People code.

After the fix: ten full Pay-suite runs, zero failures, zero deadlocks in the log. The general lesson is in the note
added to chapter 25: **a unique index proves the outcome is correct; it does not make concurrent requests behave.**

### 2. Three FX tables

People needed exchange rates for quotes, Manage for screening expense claims, Pay for billing. None could see
the others, so each shipped its own hard-coded table of indicative rates. They were copies of the same idea with
drifting values (Singapore dollar 0.75 in one, 0.74 in the others; Indian rupee 0.0119 vs 0.012). A client could be
quoted one cost and billed at another rate for the same month.

This is the predictable failure of parallel work: a need nobody put in the foundation gets solved three times.
The fix was the seam that should have existed from the start:

- one reference table in the domain kernel (`Domain/Common/ReferenceRates.cs`), with the three module tables
  reduced to one-line delegates so their callers did not change;
- an `IFxRates` port in `Ports.cs`, implemented by the Pay module's existing effective-dated lookup (Pay owns FX
  data), and used by quotes, hire estimates and expense approvals. When finance enters the organization's own
  rate, every module now uses it.

*Lesson for the orchestrator:* the briefs said "you cannot see the Pay module's FX table". That sentence was a
signal that a seam was missing. When a brief has to tell an agent to work around something, put the thing in
the foundation instead.

### 3. Events delivered out of order (a foundation bug)

The foundation test "events are delivered once, in order" began failing after the merge: a subscriber could see
`worker.activated` before `worker.created`. All events from one `SaveChanges` share a timestamp, and the
dispatcher broke ties by id — but version-7 GUIDs are only time-ordered to the millisecond; below that they are
random. The test had passed for days by luck.

The first fix was wrong, instructively. A database identity column (`sequence`) looked like the obvious answer:
"let the database number them in insertion order". The test still failed. **EF Core does not insert rows in the
order you add them**; it sorts each table's inserts by key. So the identity column faithfully recorded EF's
arbitrary order. The working fix stamps each message with its position within the transaction, in application
code, and the dispatcher orders by `(occurred_at, position, id)`.

*Lesson:* "the database assigns it in order" is only true if you control the order of the statements.

### 4. The test that was wrong

The first cross-module test expected a benefit's €45 employee contribution on the same month's payslip as the
enrollment. It came out as zero. The obvious conclusion — "the benefit provider is broken" — was wrong: the
Manage module starts coverage on the first day of the following month (`EffectiveFrom = FirstOfMonth(today) + 1
month`), which is how most employer plans work and is documented in chapter 32. The test was corrected and
extended: next month's run shows the €45 deduction, and also proves the leave and the expense are *not* paid a
second time.

*Lesson:* when an integration test fails, the first question is "which side's assumption is written down?" Here
the provider's was; the test's was only in the orchestrator's head.

## The seam that worked

The payroll seam (`IPayrollInputProvider`, chapters 03 and 33) was the riskiest design in the project: designed
before either side existed, implemented by one agent, consumed by another, never run together until integration.
It needed **no change**. The agents had raised three questions at handoff:

| Question | Resolution |
|---|---|
| Manage's providers call `SaveChangesAsync` inside `MarkIncludedAsync` — does that break Pay's one-save rule? | No. Pay calls it inside `InTransactionAsync`; an early flush inside the transaction is still atomic. Recorded as acceptable. |
| Inputs are "catch-up" (anything not yet paid up to the period end) — does payroll expect that? | Yes; it is what you want when a run is missed or leave is approved late. |
| Unpaid leave arrives as one zero-amount input per day — does the engine sum quantities? | Yes; the gross-to-net engine sums `Quantity` and caps at the period's working days. |

`CrossModule/PayrollSeamTests` now proves the contract end to end with the real providers and the real engine:
two days of unpaid leave reduce gross pay, an approved expense is reimbursed, the next month's benefit deduction
appears, and nothing is offered or paid twice. A second test proves a claim rejected *after* the run was
calculated blocks approval until the run is recalculated.

## Migrations, once

During the parallel build no migrations existed (chapter 04 explains why). After the last merge the integrator
generated one, `InitialSchema` — 47 tables — and switched the test harness from `EnsureCreated` to `MigrateAsync`,
so every test run now proves the migrations build a working schema. `dotnet ef migrations
has-pending-model-changes` reports no drift, and CI fails if that ever changes.

Two things were checked by hand in the generated file, because they are easy to get wrong: that PostgreSQL's
system column `xmin` (the concurrency token) is *not* created as a real column, and that every table name is
snake_case.

## The UI sweep, and what it could not see

A scripted sweep (Python + Playwright driving headless Chrome) visited every route for seven personas, at desktop
and 375 px widths, in light and dark mode, following links to every kind of detail page: **572 page checks**. For
each it checked the HTTP status, the error page, console and network errors, horizontal page overflow, exactly one
`<h1>`, and unlabelled inputs. Result: zero problems. The sweep was then verified itself — no persona fell back to
the login page, every forbidden redirect matched the permission matrix, all eight kinds of detail page were
reached, dark mode applied.

Then the screenshots were *looked at*. Two problems the rules could not express:

- On a phone, **My pay** showed period, pay day and gross, with net pay — the one number a worker opens the page
  for — scrolled off to the right. Net pay is now the second column.
- On a phone, the top bar wrapped "Sign out" onto its own line. The name link is hidden below 600 px and
  "Account" moved into the navigation (otherwise the account page would have become unreachable on phones —
  caught while making the change).

*Lesson:* automated checks find what you can define; people find what is wrong. Use the automation to make the
human look cheap, not to replace it.

## Smaller items from the handoff reports

- A file-download gap the Manage agent reported: a people manager holds `expenses.approve`, so they could download
  any receipt in the organization by id. Downloads now apply the direct-reports rule (`FileAccessTests`).
- The People background job checked `environment == "Testing"` to stay quiet in tests — production code knowing
  about tests. It now obeys a setting (`People:Jobs:Enabled`) that the test host turns off.
- Six personal-detail columns the People agent added to `Worker` had no database length limits; they now match
  the domain's.

## How it can go wrong (integration as a whole)

| Failure | Guard in this project |
|---|---|
| Agents work on the wrong code | Verify worktrees after launch (missed here; recovered by the agents) |
| An agent stops and its work is lost | Agents commit at the end only — next time, ask for a commit per milestone |
| Per-branch green, merged red | Re-run everything on the merge; cross-module tests written by the integrator |
| Parallel duplication of a missing seam | Treat "work around X" in a brief as a missing foundation item |
| Intermittent failure dismissed as flaky | Loop the test until it fails with logs on; fix the cause; loop until it does not |
| Visual regressions | Sweep for the measurable, then look at the screenshots |

## Working with an agent on this

Integration was done by the orchestrator, not delegated, because it needs the whole system in one head. One
thing was delegated: an **independent review** by a fresh agent that had not seen this chapter or any of the
fixes — given the code, the rules and a list of defect classes to hunt, and told to verify each finding end to
end before reporting it. Its findings and what was done about them are in chapter 91.

A prompt worth reusing when you inherit a merged branch:

> "For each pair of modules, list every way data or behaviour crosses between them (interfaces, events, shared
> tables, URLs). For each crossing, name the test that exercises both real sides together. Report crossings with
> no such test."

That question, asked here, produced `CrossModule/PayrollSeamTests` and `FileAccessTests`.

## Exercises

- **Junior:** Re-create the deadlock. Remove the `LockForUpdateAsync` call from `PayPayrollRun`, run the Pay
  integration tests in a loop until `Parallel_pay_requests_cannot_create_duplicate_payments` fails, and find the
  `40P01` line in the output. Then put the lock back and explain, in two sentences, why it removes the deadlock
  rather than merely catching it.
- **Mid-level:** `LockForUpdateAsync` takes the table name from the EF model and only parameterises the id. Write
  an architecture test that fails if any other code in `src/` calls `ExecuteSqlRaw` or `FromSqlRaw` with an
  interpolated string. Then decide whether the outbox dispatcher's `FromSql` call should be allowed, and encode
  that decision in the test.
- **Mid-level:** The three FX tables were a seam nobody designed. Look through `Ports.cs` and the three briefs
  for another capability two modules needed and solved separately (one place to start: how each module decides
  what "today" is for a tenant whose workers live in different time zones). Propose the port, and say what you would need to migrate.
