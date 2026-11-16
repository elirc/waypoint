# Brief — People module (hire → contract → onboard → comply → offboard)

You are building the workforce lifecycle of Waypoint: how a client company goes from "we want to hire Aiko in
Japan" to an active, compliant, contracted worker — and, eventually, a clean exit.

## You own

`src/Waypoint.Domain/People/`, `src/Waypoint.Application/People/`,
`src/Waypoint.Infrastructure/Persistence/Configurations/People/`, `src/Waypoint.Infrastructure/People/`,
`src/Waypoint.Web/Components/Pages/People/`, `src/Waypoint.Web/Api/PeopleEndpoints.cs`,
`tests/Waypoint.UnitTests/People/`, `tests/Waypoint.IntegrationTests/People/`, `docs/journal/1*.md`.

You are also the steward of `src/Waypoint.Domain/Workforce/Worker.cs`: you may ADD members (fields such as
personal details, methods), never rename or remove what exists — the Pay and Manage agents are coding against it right now.

## Routes you own

Staff: `/people` (directory with search, filters by status/type/country, paging), `/people/{id}` (profile with tabs:
overview, contract, documents, compensation history, timeline), `/hire` (guided hire flow for EOR employee and
contractor), `/tools/cost-calculator` (employment cost quote), `/onboarding` (pipeline of people being onboarded
and what each is waiting on), `/contracts` and `/contracts/{id}`, `/compliance` (missing/expiring documents across
the workforce), `/countries` and `/countries/{code}` (country guides from `CountryCatalog`).
Worker self-service: `/me/profile` (own details, contract — view and sign —, documents upload, onboarding tasks).
API: `/api/v1/workers`, `/api/v1/contracts`, `/api/v1/quotes`, `/api/v1/countries`.

## What to build

1. **Directory and profile.** List/search/filter workers; view and edit a worker; reporting line (manager);
   people managers see only their direct reports.
2. **Cost calculator and quotes.** Given country + annual gross salary: employer contributions line by line, total
   employment cost, Waypoint's management fee, monthly and annual totals, in local currency and the client's
   billing currency (state the FX assumption clearly). Use `StatutoryCalculator`. A quote can be saved and later
   turned into a hire. Public marketing-style calculators are out of scope; this is for signed-in staff.
3. **Hire flow.** Step-by-step creation of an EOR employee or a contractor (role, country, compensation, start date,
   manager, contract terms such as probation, notice period and paid-leave days validated against the country's
   statutory minimums/maximums). Server-rendered steps with a draft that survives navigation; the user can resume.
4. **Contracts.** Generate an employment agreement / contractor agreement from the hire data (versioned document
   body rendered from a template, printable). Lifecycle: draft → sent for signature → signed by worker →
   countersigned/active; amendments (e.g. compensation or title change) create a new version that must be signed
   again; termination. E-signature here means typed-name + timestamp + IP + content hash, stored immutably —
   explain in the journal what a real integration would add.
5. **Onboarding.** Starting onboarding invites the worker to the portal (use the foundation `InviteMember` use case
   with `OrgRole.Worker`), creates a checklist from the country's `RequiredDocuments` plus standard tasks
   (personal details, bank details, sign contract). The worker completes tasks in `/me/profile`; HR reviews
   uploaded documents (approve / reject with reason). When everything required is complete and the start date is
   set, HR activates the worker (`Worker.Activate`). Bank details are sensitive: store only what is needed, mask
   in the UI, restrict who can read them, and never write them to audit data or logs.
6. **Compliance.** Document requirements per country, expiry dates (work authorization, IDs), a compliance view
   with missing / expiring-soon / expired, and notifications before expiry (a background job or an outbox-driven
   check — your design, make it testable with `TimeProvider`).
7. **Compensation changes.** Effective-dated compensation history for a worker (who changed it, when, from/to),
   driven through `Worker.ChangeCompensation`, with an amendment to the contract where applicable.
8. **Offboarding.** Start offboarding with end date and reason validated against the notice period; a checklist
   (final pay handled by the Pay module through the `worker.offboarding_started` / `worker.ended` events, asset
   return, access revocation); cancel offboarding; a scheduled process that ends workers whose end date has passed
   (`Worker.End`). Resignation vs termination vs contract end are different reasons with different rules.

## Things the other modules rely on

- The domain events raised by `Worker` (`worker.created/onboarding_started/activated/offboarding_started/ended/compensation_changed`). Keep raising them through the entity methods.
- `Worker.Status`, `StartDate`, `EndDate`, `Compensation`, `PayBasis`, `CountryCode`, `ManagerWorkerId`, `UserId` staying accurate.

## Journal chapters you write (`docs/journal/`)

`10-people-domain-model.md`, `11-cost-calculator-and-quotes.md`, `12-hire-flow-and-contracts.md`,
`13-onboarding-and-documents.md`, `14-compliance-and-offboarding.md` (add or merge chapters if the material calls for it).
Suggested demo port: 5091 (`./scripts/dev.ps1 -Name people -Port 5091 -Reset`).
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