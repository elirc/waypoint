# Waypoint — working agreement for humans and agents

Waypoint is a global employment platform (Employer of Record + contractor management + global payroll):
a company hires people in other countries, Waypoint employs or contracts them locally, pays them, and
bills the company. It is an original product in the same category as Velocity Global / Pebl — no third-party
names, logos, copy or artwork belong in this repository.

**Stack:** .NET 10, ASP.NET Core, Blazor (static server rendering), minimal APIs, EF Core 10 + PostgreSQL 18, xUnit.
No Node toolchain. One deployable (modular monolith).

## Commands

```powershell
dotnet build Waypoint.slnx                       # warnings are errors
dotnet test  Waypoint.slnx                       # unit + architecture + integration (needs PostgreSQL on :5446)
dotnet test tests/Waypoint.IntegrationTests --filter "FullyQualifiedName~People"   # one module
./scripts/dev.ps1                                # run the app at http://localhost:5080 with demo data
./scripts/dev.ps1 -Name people -Port 5091 -Reset # isolated database + port (use this when several agents work at once)
```

Local PostgreSQL: `localhost:5446`, user/password `postgres`/`postgres` (start: `./scripts/pg.ps1 start`).
Integration tests create and drop their own database per run, so parallel runs do not collide.
Demo logins (password `waypoint-demo-1`): `owner@acme.test`, `hr@acme.test`, `finance@acme.test`,
`emily.clarke@acme.test` (people manager + worker), `lukas.weber@acme.test` (employee), `sofia.marin@acme.test` (contractor).

## Where code goes

A feature in module `M` touches exactly these places — nothing is registered in a central file:

| Layer | Path | Contains |
|---|---|---|
| Domain | `src/Waypoint.Domain/M/` | Entities (`: TenantEntity`), enums, domain events, pure calculators. No EF, no clock, no I/O. |
| Application | `src/Waypoint.Application/M/` | Commands/DTOs (records) + one sealed use-case class per operation (`: IUseCase`). |
| Persistence | `src/Waypoint.Infrastructure/Persistence/Configurations/M/` | One `IEntityTypeConfiguration<T>` per entity. |
| Adapters | `src/Waypoint.Infrastructure/M/` | Implementations of application ports (gateways, renderers), `IModuleInstaller` if needed. |
| Pages | `src/Waypoint.Web/Components/Pages/M/` | Blazor pages (`@inherits AppPage`). |
| API | `src/Waypoint.Web/Api/MEndpoints.cs` | An `IEndpointModule` mapped under `/api/v1`. |
| Tests | `tests/Waypoint.UnitTests/M/`, `tests/Waypoint.IntegrationTests/M/` | |
| Journal | `docs/journal/` | The chapter(s) explaining the module (see `docs/journal/README.md`). |

**Read these before writing code** — they are the reference implementation every module copies:
`src/Waypoint.Application/Identity/Team.cs` (use cases), `src/Waypoint.Web/Components/Pages/Settings/TeamPage.razor` (page),
`src/Waypoint.Web/Api/Endpoints.cs` (API), `tests/Waypoint.IntegrationTests/Foundation/FoundationTests.cs` (tests),
`src/Waypoint.Application/Abstractions/Ports.cs` (every cross-module seam).

## Rules (enforced by tests where possible)

1. **Dependencies point inward.** Domain → nothing. Application → Domain (+ EF Core's `DbSet`/LINQ through `IAppDb`). Infrastructure → Application. Web → all. `tests/Waypoint.ArchitectureTests` fails the build otherwise.
2. **Tenancy is automatic and fail-closed.** Every organization-owned entity derives from `TenantEntity`. The global query filter scopes reads; `SaveChanges` blocks cross-tenant writes. Never write `Where(x => x.OrganizationId == …)` for tenant entities, never call `IgnoreQueryFilters()` (the two existing uses are token lookups and are documented). Foreign ids from another tenant must behave as **404**.
3. **Authorize in the use case.** First line: `currentUser.Require(Permissions.X)` or a self-service check (`RequireWorkerId()`, `IsSelfOrCan`). `[Authorize(Policy = …)]` on pages and nav visibility are conveniences, not the control. Every routable page must carry `[Authorize…]` or `[AllowAnonymous]`.
   People managers (`OrgRole.PeopleManager`) only see/approve for their direct reports (`Worker.ManagerWorkerId`) — enforce it in queries (files too).
   Some permissions are **platform-operated** (`Permissions.PlatformOperated`, e.g. `billing.manage`): no organization role holds them, only Waypoint operators. Anything that records the client paid us, credits our invoices or sets the rates we bill at is ours, not the customer's.
   Nobody acts on their own record where it benefits them (approve own leave/expenses, set own pay or balance): check `currentUser.WorkerId`.
4. **Validate in the use case** with `Validator` (collect all field errors, throw once). Keys are camelCase command property names. Domain invariants throw `DomainException(code, message)`.
5. **Money is `Money`** (decimal + ISO currency). Never `double`. Never add different currencies; convert explicitly with a stored FX rate. Round with `.Rounded()` (JPY has 0 decimals — test with it). Persist as a `Money` property (complex type → `x_amount`, `x_currency`). Do not use `Money?`; model "no amount" another way.
6. **Time is an input.** Inject `TimeProvider`; domain methods take `now`/`today` parameters. `DateTimeOffset` values must be UTC (`clock.GetUtcNow()`); calendar concepts use `DateOnly`. No `DateTime.Now/UtcNow` anywhere in Domain (tested).
7. **State machines live on the entity.** Status changes go through named methods that guard the transition and raise a domain event (`Raise(new X(...))`, `EventType` = `noun.verb_past`). Events land in the outbox in the same transaction and are delivered at-least-once to `IOutboxSubscriber`s — handlers must be idempotent.
8. **One `SaveChangesAsync` per use case**; audit (`IAuditLog.Record`) and notifications (`INotifier`) join the same unit of work. Anything external (email, HTTP) happens after commit or from an outbox subscriber.
9. **Modules talk through seams**, never by referencing each other's namespaces: `IPayrollInputProvider`, `IDashboardContributor`, `IOutboxSubscriber` (by event-type string), `IDemoSeeder`, `INotifier`, `IFileStorage`. Reading the foundation's `Worker`, `Organization`, `Membership` is always fine.
10. **Lists are paged and ordered** (`PageRequest` → `ToPagedAsync`, order with a unique tiebreaker). No unbounded `ToListAsync()` on tables that grow.
11. **Idempotency for money movement.** Anything that pays, charges or issues must be safe to retry (unique key / status check inside the transaction).
12. **Files** go through `IFileStorage.SaveAsync(..., ownerWorkerId, requiredPermission)` and are served only by `/files/{id}`.
13. **Tests are part of the feature.** Unit-test domain rules and calculators (edge cases: zero-decimal currency, period boundaries, illegal transitions). Integration-test each use case's happy path, its permission check, tenant isolation, and at least one real page form post per page. A feature without tests is not done.

## UI conventions (Blazor static SSR)

- Pages inherit `AppPage`: load in `OnInitializedAsync` via `LoadAsync`, mutate via named forms + `SubmitAsync`, then `RedirectWithFlash` (Post/Redirect/Get). `OnInitializedAsync` also runs before a POST handler.
- Form model: `[SupplyParameterFromForm(FormName = "x")] private XInput Input { get; set; } = null!;` + `Input ??= new();`. Inputs are plain HTML: `<input name="Input.Email" value="@Input.Email" />`. Always include `<AntiforgeryToken />`. Every `@formname` on a page must be unique (row actions: `$"approve-{id}"`, or use `<ActionForm>`).
- Use the kit in `Components/Ui` (`PageHeader`, `Card`, `Field`, `FormErrors`, `Badge`, `EmptyState`, `Stat`, `Pager`, `ActionForm`, `CountryOptions`, `CurrencyOptions`) and classes in `wwwroot/app.css` (`table`, `table-wrap`, `grid-2/3`, `stats`, `tabs`, `dl`, `toolbar`, `btn*`, `badge*`, `alert*`, `num`). Format with `Fmt.*`. Add CSS only for something genuinely new, in a clearly-commented block at the end of `app.css`.
- Tables: wrap in `.table-wrap`; numeric cells get `.num`; every page must work at 375 px wide and in dark mode (tokens only, no hard-coded colours).
- Accessibility: one `<h1>` (from `PageHeader`), labels tied to inputs (`Field For=`), buttons are `<button>`, status is text + colour (never colour alone).
- **No inline `<script>`/event-handler attributes** (the CSP is `script-src 'self'`). Interactivity = server round-trips. `@rendermode InteractiveServer` is allowed only for a self-contained widget that calls pure domain code (never a use case or the DbContext: a circuit's scope outlives requests and has no HttpContext).
- Empty states, error states and long text must be handled — design the unhappy path, not just the demo.

## Known traps

- **One DbContext per request, one query at a time.** Only the page component calls use cases, and it awaits them one after another (no `Task.WhenAll`). Child components and layouts receive data through parameters. Two components awaiting queries at the same time share the request's DbContext and fail intermittently with "Connection is not open" / "A second operation was started". (The layout's notification badge uses its own DI scope for exactly this reason.)
- EF Core silently skips get-only auto-properties. Persisted properties need a `private set`; computed ones need `builder.Ignore(...)`.
- Every entity needs an `IEntityTypeConfiguration` with an explicit snake_case plural `ToTable("…")`; that is how it joins the model (architecture test checks).
- Enums are stored as strings automatically. Renaming an enum member is a data migration.
- **Every model change needs a migration.** `$env:ASPNETCORE_ENVIRONMENT="Development"; dotnet dotnet-ef migrations add <Name> --project src/Waypoint.Infrastructure --startup-project src/Waypoint.Web --output-dir Persistence/Migrations`. Integration tests apply migrations (not `EnsureCreated`), and CI fails on `has-pending-model-changes`. (During the parallel build no migrations existed; the integrator generated `InitialSchema` once all three modules had merged.)
- `xUnit` creates a new test-class instance per test; shared state lives in `WaypointFactory`. Put `[Collection("app")]` on integration test classes and create a fresh org per test (`factory.CreateOrgAsync()`).
- Blazor redirects carry absolute `Location` headers: assert with `response.RedirectPath()`.
- PowerShell 5.1: no `&&`; write commit messages to a file and use `git commit -F`.

## Working in parallel (agents)

Each agent owns the folders named in its brief (`docs/briefs/`). Do not add migrations from a parallel branch; leave model changes for the integrator. Do not edit files outside them. If a foundation
file truly must change, make the smallest additive change and list it under "Foundation changes" in your handoff —
never rename or remove an existing member. Do not add NuGet packages without listing them in the handoff.
Verify with `dotnet build Waypoint.slnx` and `dotnet test Waypoint.slnx` (all three test projects) before handing off,
and report the exact commands and pass counts.
