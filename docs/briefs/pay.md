# Brief — Pay module (payroll, contractor payments, client billing)

You are building the money side of Waypoint: paying EOR employees correctly in their own country and currency,
paying contractors against invoices, and billing the client company for all of it.

## You own

`src/Waypoint.Domain/Pay/`, `src/Waypoint.Application/Pay/`,
`src/Waypoint.Infrastructure/Persistence/Configurations/Pay/`, `src/Waypoint.Infrastructure/Pay/`,
`src/Waypoint.Web/Components/Pages/Pay/`, `src/Waypoint.Web/Api/PayEndpoints.cs`,
`tests/Waypoint.UnitTests/Pay/`, `tests/Waypoint.IntegrationTests/Pay/`, `docs/journal/2*.md`.

## Routes you own

Staff: `/payroll` (runs by period and country, upcoming cut-offs), `/payroll/runs/{id}` (review: per-worker
gross-to-net, variances vs previous period, approve/reject), `/payroll/reports` (cost by country/department/month,
CSV export), `/contractor-invoices` and `/contractor-invoices/{id}` (review, approve, pay),
`/billing` and `/billing/invoices/{id}` (invoices from Waypoint to the client: funding + fees; payment status;
printable invoice), FX rates view under `/billing/fx-rates`.
Worker self-service: `/me/pay` (employees: payslips list + printable payslip detail; contractors: submit invoices,
track status and payments). API: `/api/v1/payroll-runs`, `/api/v1/payslips`, `/api/v1/contractor-invoices`,
`/api/v1/invoices`, `/api/v1/fx-rates`.

## What to build

1. **Gross-to-net engine (pure, in Domain).** For an EOR employee and a monthly period: base pay from annual salary
   (respect `CountryProfile.SalaryMonthsPerYear`, proration for mid-period start/end by working days), earnings and
   deductions from payroll inputs, employee social contributions and income tax (annualise → compute with
   `StatutoryCalculator` → de-annualise; state the simplification in the journal), employer contributions, net pay.
   Every amount rounded in the pay currency (JPY!). Deterministic and exhaustively unit-tested with worked examples
   written out in the tests.
2. **Payroll runs.** One run per organization, country and month. Lifecycle: draft → calculated → submitted for
   approval → approved → paid (plus reject back to draft with a reason, and recalculation while not approved).
   Four-eyes: the person who submits cannot approve (owners excepted — your call, justify it). Calculation pulls
   from **every registered `IPayrollInputProvider`** (time off, expenses, benefits come from another module through
   that interface — you never reference them) plus manual adjustments (bonus, deduction) entered on the run.
   On approval, inputs are marked included (`MarkIncludedAsync`) in the same transaction so nothing is paid twice.
   Payslips are immutable snapshots once approved; a correction is a new adjustment in a later run, never an edit.
   Concurrency: two people approving/recalculating at once must not corrupt a run (use the `Version` token and test it).
3. **Payslips.** Line-by-line (earnings, deductions, employer costs, net), year-to-date totals, printable page;
   a worker sees only their own; finance sees all.
4. **Contractor invoices.** Contractor submits an invoice (line items; hours × rate for hourly, fixed for monthly;
   optional attachment via `IFileStorage`); the worker's manager or finance approves or rejects with a reason; finance pays.
   Guard against duplicates (same contractor + invoice number) and against paying twice (idempotency key on the pay
   operation, enforced in the database).
5. **Payments behind a port.** `IPaymentGateway` (application port) with a deterministic simulated implementation
   in Infrastructure (configurable failure for tests). Payment records with status (pending → succeeded/failed),
   provider reference, retry of failed payments without double-paying. Explain in the journal what a real payout
   provider integration changes (webhooks, reconciliation, settlement delays).
6. **FX.** Effective-dated rate table (seeded, editable by finance), rate captured on the document at the moment of
   conversion and never recomputed afterwards. No floating point anywhere.
7. **Client billing.** When a payroll run is approved, issue the client an invoice in the organization's billing
   currency: payroll funding (gross + employer costs, converted at the captured rate), Waypoint's management fee per
   employee, and a per-contractor fee + pass-through for paid contractor invoices in the period. Sequential, gap-free
   invoice numbers per organization (and a test proving two concurrent issues cannot collide). Statuses: draft →
   issued → paid / overdue / void; record payments; credit notes instead of editing issued invoices.
8. **Reports.** Payroll cost by country/department/month in the billing currency, with CSV export
   (guard against CSV formula injection).
9. **Final pay.** React to `worker.offboarding_started` / `worker.ended` (outbox events) so a leaver's last period is
   prorated and they are not included afterwards — `Worker.IsEngagedDuring` is the eligibility rule.

## Things the other modules rely on

- You call every `IPayrollInputProvider` for the run's workers and period, and call `MarkIncludedAsync` when a run is approved.
- `/payroll/reports` exists (the Manage module's reports hub links to it) and `/me/pay` exists (worker nav links to it).

## Journal chapters you write (`docs/journal/`)

`20-pay-domain-model.md`, `21-gross-to-net-engine.md`, `22-payroll-runs-and-approval.md`,
`23-contractor-invoices-and-payments.md`, `24-fx-and-client-billing.md`, `25-money-movement-failure-modes.md`.
Suggested demo port: 5092 (`./scripts/dev.ps1 -Name pay -Port 5092 -Reset`).
## Ground rules (same for every agent)

- Read `CLAUDE.md` first, then the reference files it lists. Follow the rules there exactly; they are tested.
- You work in your own git worktree, in parallel with two other agents who own other modules. Stay inside the
  folders listed under "You own". Never rename/remove foundation members. If you must touch a file you do not
  own, keep the change additive and minimal and report it.
- Do not create EF migrations. Do not add NuGet packages unless unavoidable (report them).
- Use the seams in `src/Waypoint.Application/Abstractions/Ports.cs` to interact with other modules. You cannot
  see their code and must not assume their type names. Routes owned by other modules are fixed (see the nav in
  `src/Waypoint.Web/Components/Layout/NavMenu.razor`) — link to them by URL only.
- Production quality means: every use case authorizes, validates, is tenant-safe, is tested; every page handles
  empty/error/long-content states, works at 375 px and in dark mode; money and dates are handled exactly.
- Run the app yourself (`./scripts/dev.ps1 -Name <module> -Port <port> -Reset`) and click through your flows as
  each demo persona before you call it done. Tests passing is necessary, not sufficient.
- Add an `IDemoSeeder` for your module so the demo organization shows realistic data in every screen you built
  (use `context.Ids["worker:<email>"]` from the foundation seeder; workers are listed in
  `src/Waypoint.Infrastructure/Seeding/DatabaseInitializer.cs`).
- Add an `IDashboardContributor` so your module's key numbers and pending actions appear on `/dashboard` and `/me`.
- Write your journal chapters (template and house style in `docs/journal/README.md`). They are a primary
  deliverable, aimed at junior and mid-level engineers: design choices, rejected options and why, build order,
  failure modes, honest mistakes, agentic practice, exercises. Write them from what actually happened.
- Before handing off: `dotnet build Waypoint.slnx` (0 warnings) and `dotnet test Waypoint.slnx` (everything green,
  including the foundation and architecture tests). Then commit all your work on your worktree branch
  (write the message to a file, `git add -A`, `git commit -F <file>`; end the message with the line
  `Co-Authored-By: Claude Fable 5.2 <noreply@anthropic.com>`).

## Handoff report (your final message)

1. What you built (features, routes, API endpoints), in a short list.
2. Test counts and the exact commands you ran, with results.
3. Foundation changes: every file outside your folders that you touched, and why.
4. New packages (if any).
5. Known gaps, shortcuts and anything you are unsure about — be specific; these get fixed in integration.
6. Anything another module should know (events you raise, payroll inputs you provide, URLs you expose).