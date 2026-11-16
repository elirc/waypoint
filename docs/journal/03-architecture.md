# 03 — Architecture: a modular monolith with executable rules

> **You will learn:** why this is one deployable and not ten services, what a "seam" is and how to
> design one, how multi-tenancy is enforced so that forgetting it is impossible, and how to turn
> architecture from a diagram into tests.
> **Code:** `src/` (four projects), `src/Waypoint.Application/Abstractions/Ports.cs`,
> `src/Waypoint.Infrastructure/Persistence/AppDbContext.cs`, `tests/Waypoint.ArchitectureTests/`.

## The problem

Three agents were going to write most of this system at the same time, without being able to talk to
each other. Afterwards a junior engineer has to be able to read it. Both needs point the same way:
the structure must make it **obvious where a piece of code goes** and **hard to put it anywhere else**.

## The shape

```
            ┌──────────────────────── Waypoint.Web ────────────────────────┐
            │  Blazor pages   ·   /api/v1 endpoints   ·   auth, middleware  │
            └───────────────┬───────────────────────────────┬──────────────┘
                            │ calls                         │ wires up
            ┌───────────────▼──────────────┐   ┌────────────▼──────────────┐
            │     Waypoint.Application     │◄──│  Waypoint.Infrastructure  │
            │  use cases · DTOs · ports    │   │  EF Core · outbox · files │
            └───────────────┬──────────────┘   └───────────────────────────┘
                            │ uses
            ┌───────────────▼──────────────┐
            │       Waypoint.Domain        │   entities · value objects ·
            │   (no dependencies at all)   │   state machines · calculators
            └──────────────────────────────┘
```

Arrows are compile-time dependencies. **They only point inward.** The domain does not know a database
exists. The application layer does not know it is running in a web server. That is what lets you
test payroll maths in a millisecond, and what lets an agent change a page without being able to
break a tax calculation.

Inside each project, code is grouped by **module** (a folder per business area), not by technical
kind. `Domain/Pay/`, `Application/Pay/`, `Pages/Pay/`. The table in `CLAUDE.md` ("Where code goes")
is the whole map.

## Options we considered

### One deployable or several

- **Microservices** (a payroll service, a people service…). Right when separate teams need to deploy
  independently, or parts need very different scaling. Rejected: approving a payroll run must mark
  expenses as reimbursed *in the same transaction*. Across services that is a distributed transaction
  — sagas, compensation, eventual consistency — to solve a problem a single database solves by default.
  You should be able to name the specific pressure that justifies that cost. We could not.
- **A plain layered monolith** (all entities in one folder, all services in another). Simple, and it
  rots: within months everything references everything.
- **Modular monolith** (chosen). One process, one database, one transaction when you need it — but
  modules may only cooperate through declared interfaces. If one module ever does need to become a
  service, its seams are already drawn.

### How many projects

- **One project per module per layer** (a dozen or more). Gives compiler-enforced module boundaries.
  Rejected for now: slow builds, and twelve project files are twelve more places for three parallel
  agents to conflict.
- **Four projects, module boundaries by folder and convention** (chosen). The layer rule is enforced
  by the compiler and by tests. The module rule ("Pay does not reference Manage") is enforced by the
  way the work was organised — the agents literally could not see each other's code — and is a
  good candidate for one more architecture test (it is this chapter's mid-level exercise).

### Repositories, or the DbContext directly

- **Repository interfaces per aggregate** (`IWorkerRepository`…). The textbook answer: the
  application layer stays ignorant of EF Core. In practice every new query needs a new method on an
  interface and its implementation, and reads end up loading whole aggregates to show three columns.
- **`IAppDb`: the application layer sees `DbSet<T>` and LINQ** (chosen). Use cases write queries
  directly and project straight into DTOs. The cost is real and should be said plainly: the
  application layer depends on EF Core's abstractions, and unit-testing a use case needs a database
  (so our use-case tests are integration tests, which is where we wanted them anyway).

  The line we hold instead: the **domain** has no EF, no SQL, no clock. Business rules are testable
  without anything.

### Exceptions or result objects

- **`Result<T>` return values.** Explicit, no hidden control flow. In C# without a `?` operator it
  means an `if (result.IsFailure) return …` after every call, and agents (and people) forget one.
- **Typed exceptions for expected failures** (chosen): `ValidationException`, `NotFoundException`,
  `ForbiddenException`, `ConflictException`, `DomainException`. One place maps them to HTTP status
  codes for the API (`AppExceptionHandler`), one place maps them to on-page messages (`AppPage.SubmitAsync`).
  A use case reads as a straight line: check permission, validate, load, act, save.

### Where country rules live

- **Database tables edited through an admin screen.** Needed eventually (effective dating, non-engineers
  updating rates). Rejected for version one: a wrong tax rate is a production incident, and a screen
  that edits rates needs review, approval and history before it is safe.
- **Code** (`CountryCatalog`, chosen). A rate change is a pull request with a diff, a reviewer and a
  test. The catalogue is data-shaped, so moving it to tables later is mechanical.

## The seams

A seam is an interface owned by the foundation that lets modules cooperate without referencing each
other. All of them are in one file, `Ports.cs`, which every agent was told to read first.

| Seam | Problem it solves | Who implements | Who calls |
|---|---|---|---|
| `IPayrollInputProvider` | Leave, expenses and benefits change pay, but payroll must not know they exist | Manage (three times) | Pay |
| `IOutboxSubscriber` | "When a worker becomes active, create their leave balance" without People knowing about leave | Any module, by event-type string | The outbox dispatcher |
| `IDashboardContributor` | One dashboard, numbers from every module | Every module | The dashboard use case |
| `IDemoSeeder` | Demo data for all modules, in dependency order | Every module | Startup |
| `INotifier`, `IAuditLog`, `IFileStorage`, `IEmailSender` | Cross-cutting services | Foundation | Everyone |

The design test for a seam: **can the caller be written, tested and shipped before any implementer
exists?** For payroll the answer is yes — the Pay agent tested against fake providers, the Manage
agent tested its providers against a fake payroll, and the two met for the first time at integration
(chapter 90 records how that went).

Events deserve a note. `IOutboxSubscriber` matches on a **string** (`"worker.activated"`), not a C#
type. That looks sloppy and is deliberate: a string contract is what an external webhook consumer
gets too, and it means a subscriber needs no reference to the publisher's module.

## Composition by convention

Nothing is registered in a central file. This is the single most important decision for parallel work.

- A class that implements `IUseCase` (or any `IScoped` interface) is registered in dependency
  injection automatically (`DependencyInjection.AddConventionServices`).
- A class that implements `IEntityTypeConfiguration<T>` joins the database model automatically.
- A class that implements `IEndpointModule` has its routes mapped under `/api/v1` automatically.
- A `.razor` file with `@page` is a route.

So adding a feature means **adding files, never editing shared ones**. Three agents can each add a
hundred files and produce zero merge conflicts. The price is "magic": you cannot find the
registration by searching for it. The mitigation is that there are exactly four conventions, they
are listed here and in `CLAUDE.md`, and an architecture test fails if an entity is not mapped.

## Multi-tenancy: making the wrong thing impossible

Every customer's data lives in the same tables, distinguished by `OrganizationId`. One missing
`WHERE` clause would show one company another company's salaries. "Remember to filter" is not a
control. Three mechanisms, each independent of the others:

1. **A global query filter.** Every entity deriving from `TenantEntity` is automatically filtered by
   the current organization, applied in `AppDbContext.OnModelCreating` by reflection over the model.
   A use case writes `db.Set<Worker>().Where(w => w.Status == Active)` and cannot see another tenant.
2. **Fail closed.** If there is no current organization (a background job that forgot to set one),
   the filter compares against `NULL` and returns **nothing** — not everything.
3. **A write guard.** `SaveChanges` rejects any tenant entity whose `OrganizationId` differs from the
   current one. Even code that somehow obtained a foreign entity cannot save a change to it.

And a consequence for behaviour: asking for another tenant's record by id returns **404, not 403**.
"Forbidden" would confirm the record exists.

| Rejected alternative | When it is right | Why not here |
|---|---|---|
| A database per tenant | Few, large, regulated customers | Operationally heavy: migrations × N, connection pools × N |
| A schema per tenant | Middle ground | Same migration multiplication; awkward in EF Core |
| PostgreSQL row-level security | Strongest: the *database* enforces it, even against raw SQL | A serious option and a good next step (exercise below). It needs a per-connection tenant setting and careful pooling; we judged filter + guard + tests enough for a first version and wanted the mechanism visible in C# for learners. |

## Executable rules

A rule that lives only in a document is followed until the first deadline. So the important ones are
tests (`tests/Waypoint.ArchitectureTests/ArchitectureTests.cs`):

- the domain depends on nothing; the application layer does not reference infrastructure or ASP.NET;
- every use case is a sealed class in the application layer;
- **every routable page declares who may see it** (`[Authorize]` or `[AllowAnonymous]`) — a page with
  neither fails the build;
- every entity is mapped; every tenant entity has the query filter; tables are snake_case;
- no file in the domain reads the system clock.

These were written *before* the agents started. An agent that breaks one gets a red test with a
message naming the offending type, and fixes it without anyone having to notice in review.

## How it can go wrong

| Failure | Guard | Proof |
|---|---|---|
| A query leaks across tenants | Global filter | `TenantIsolationTests.One_organization_never_sees…` |
| Background code runs with no tenant | Fail-closed filter | `Without_a_tenant_tenant_scoped_queries_return_nothing` |
| Code saves into another tenant | Write guard | `Writing_a_row_for_another_organization_is_blocked` |
| A new page ships without authorization | Architecture test | `Every_routable_page_declares_who_may_see_it` |
| A new entity is silently not persisted | Architecture test | `Every_entity_is_mapped…` |
| Two users edit the same row | `xmin` concurrency token | `Stale_writes_are_rejected_by_the_concurrency_token` |

## What actually went wrong

Chapter 05 has the full list for the foundation. One item belongs here because it is architectural:
**the Blazor layout and the page inside it both ran database queries, at the same time, on the same
DbContext.** A DbContext is not thread-safe, and the failure showed up as one test failing intermittently. The rule that came out of it — *only the page calls use cases, one at a time; everything
else receives data as parameters* — is now in `CLAUDE.md`. Architecture is not only boxes and arrows;
it is also "who is allowed to touch the database, and when".

## Working with an agent on this

The architecture *is* the instruction set for the agents. Two practices made it stick:

- **Show, do not describe.** Besides rules, the foundation contains one complete feature (team
  management: use cases, page, API, tests) marked "REFERENCE SLICE — copy this shape". Agents imitate
  code far more reliably than they follow prose.
- **Make violations loud.** "Please keep the domain free of EF Core" is a hope. An architecture test
  is a fact.

A prompt worth reusing when you inherit a codebase:

> "Read the architecture tests and CLAUDE.md. List every rule that is stated in prose but not
> enforced by a test, and for each propose the smallest test that would enforce it."

## Exercises

- **Junior:** Add an architecture test asserting that every class implementing `IEndpointModule` has
  a name ending in `Endpoints`. Make it fail first (rename one), then make it pass.
- **Mid-level:** Enforce the module rule. Write a test that fails if any type in a `*.Pay` namespace
  depends on a type in a `*.TimeOff`, `*.Expenses` or `*.Benefits` namespace, and vice versa.
  Then decide what to do about the foundation namespaces everyone may use, and write that list down
  as part of the test.
- **Mid-level (harder):** Add PostgreSQL row-level security as a second line of defence. You will need
  a policy per tenant table, a way to set the tenant on each connection, and an answer for connection
  pooling. Which existing test tells you it works? What new test proves it works *even for raw SQL*?
