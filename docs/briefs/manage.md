# Brief — Manage module (time off, expenses, benefits, integrations, reporting, operations)

You are building the day-to-day management layer of Waypoint and its platform features: everything that happens
between hiring someone and paying them, plus the plumbing customers integrate with.

## You own

`src/Waypoint.Domain/{TimeOff,Expenses,Benefits,Integrations}/`, `src/Waypoint.Application/{TimeOff,Expenses,Benefits,Integrations,Reporting,Admin}/`,
`src/Waypoint.Infrastructure/Persistence/Configurations/Manage/`, `src/Waypoint.Infrastructure/Manage/`,
`src/Waypoint.Web/Components/Pages/Manage/`, `src/Waypoint.Web/Api/ManageEndpoints.cs`,
`tests/Waypoint.UnitTests/Manage/`, `tests/Waypoint.IntegrationTests/Manage/`, `docs/journal/3*.md`.

## Routes you own

Staff: `/time-off` (requests to approve, team calendar, balances), `/time-off/policies`, `/expenses` and
`/expenses/{id}` (review with receipts), `/benefits` (plans by country, enrollments), `/reports` (hub: headcount,
time off, expenses; link to `/payroll/reports` which another module owns), `/settings/webhooks` (subscriptions,
delivery log, redeliver), `/settings/audit-log` (searchable audit trail), `/admin` (platform operations console —
platform admins only: organizations overview, outbox health/dead letters with retry).
Worker self-service: `/me/time-off` (balances, request, cancel), `/me/expenses` (submit with receipt upload, track),
`/me/benefits` (available plans, enroll, opt out).
API: `/api/v1/time-off`, `/api/v1/expenses`, `/api/v1/benefits`, `/api/v1/webhooks`, `/api/v1/audit-log`.

## What to build

1. **Time off.** Leave types (annual, sick, unpaid, parental…) and policies per organization with country-aware
   defaults (`CountryProfile.StatutoryAnnualLeaveDays` is the legal floor a policy cannot go below). Balances:
   annual entitlement prorated by start date, accrual or upfront grant (pick one, justify, make the other an
   exercise), carry-over cap, a ledger of balance movements rather than a mutable number. Requests in working days
   (weekends and the country's public holidays excluded — model a small holiday calendar), half-days, overlap
   detection, cannot exceed balance for paid types. Approval by the worker's manager or HR (people managers: direct
   reports only), reject with reason, cancel before it starts. Team calendar view.
   Create balances when a worker becomes active — subscribe to the `worker.activated` outbox event (handlers must be idempotent).
   **Payroll seam:** implement `IPayrollInputProvider` so approved *unpaid* leave days in a period reach payroll as
   `UnpaidLeaveDays`, and are marked included exactly once.
2. **Expenses.** Worker submits a claim (category, date, amount in any supported currency, description, receipt
   file via `IFileStorage` with the worker as owner and `expenses.approve` as required permission). Policy limits
   per category (configurable; over-limit needs a justification). Approval by manager or finance; rejection with
   reason; resubmission. Approved claims are reimbursed through payroll — implement `IPayrollInputProvider`
   returning `Reimbursement` inputs in the worker's pay currency (you need a conversion rate: accept it on approval
   and store it on the claim — you cannot see the Pay module's FX table) and mark them included exactly once.
   Duplicate detection (same worker, date, amount, category) as a warning to the approver.
3. **Benefits.** Plans per country (health, pension top-up, wellness stipend…) with employer cost and employee
   contribution; eligibility by worker type/country; enrollment windows; worker enrolls / opts out; HR manages.
   Employee contributions flow to payroll as `Deduction` inputs through `IPayrollInputProvider` for each month enrolled.
4. **Webhooks.** Subscriptions (URL, event-type filters, signing secret shown once), deliveries driven by the outbox
   (implement `IOutboxSubscriber`: enqueue a delivery row per matching subscription inside the outbox transaction, then
   a background sender does the HTTP call — do not make HTTP calls inside the subscriber's transaction).
   HMAC-SHA256 signature header with timestamp (replay protection), retries with backoff, delivery log, manual
   redeliver, automatic disable after sustained failure. **SSRF protection is mandatory**: https only (allow http
   for localhost in Development), resolve and reject private/link-local/loopback addresses, no redirects, short
   timeout, response size cap.
5. **Audit log viewer.** Filter by actor, action, entity, date range; paged; CSV export (formula-injection safe).
   Read-only by design; explain append-only in the journal.
6. **Reports hub.** Headcount by country/type/status over time, time-off usage, expense totals by category/month,
   each with CSV export.
7. **Operations console (`/admin`).** Platform admins only (`Policies.PlatformAdmin`): organizations with headcount,
   outbox backlog and dead letters with a retry action. This crosses tenants on purpose — it is the one place where
   reading across organizations is legitimate; do it through explicit, narrowly-scoped, audited queries and explain
   the risk in the journal.

## Things the other modules rely on

- Your `IPayrollInputProvider` implementations are the only way leave, expenses and benefits reach payroll. Semantics:
  `GetInputsAsync` returns not-yet-included items that fall in the period for the given workers;
  `MarkIncludedAsync` is called inside payroll's transaction when a run is approved and must make those items
  never be returned again. Test these with a fake caller.

## Journal chapters you write (`docs/journal/`)

`30-time-off-ledger-and-policies.md`, `31-expenses-and-reimbursement.md`, `32-benefits.md`,
`33-payroll-seam.md` (how three features feed payroll without knowing it exists), `34-webhooks-and-ssrf.md`,
`35-audit-reporting-and-operations.md`.
Suggested demo port: 5093 (`./scripts/dev.ps1 -Name manage -Port 5093 -Reset`).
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