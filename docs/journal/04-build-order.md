# 04 — Build order: why the foundation came first

> **You will learn:** how to sequence a large build, which things must exist before work can be
> parallelised, and how to order the work *inside* a single feature.
> **Code:** the first commit (`git show --stat 8002353`) is the foundation described here.

## The problem

There were roughly forty features to build and three agents available to build them at once. The
tempting plan is to start all three immediately on the three biggest features. It is also the plan
that fails, because the first thing each agent does is invent the things they all need — a money
type, a way to know the current user, a base entity, a page layout — and they invent three different
versions.

Sequencing answers one question repeatedly: **what has to be true before this next piece of work can
be done without guessing?**

## The order that was used

```
1  Walking skeleton        solution builds, one page renders, one test runs
2  Kernel types            Entity, Money, DomainException, the country catalogue
3  Tenancy + identity      organizations, users, memberships, permissions, sessions
4  Cross-cutting plumbing  outbox, audit, notifications, files, error handling
5  UI shell + kit          layout, navigation, form/table/badge components, stylesheet
6  One reference feature   team management, end to end, with tests
7  Test harness            real-database factory, form-posting helpers, per-test organizations
8  Rules as tests          architecture fitness functions
9  Working agreement       CLAUDE.md + one brief per module
   ─────────────────────── everything above: one author, sequential ───────────────────────
10 People │ Pay │ Manage   three agents, in parallel, in separate worktrees
   ─────────────────────── everything below: one author, sequential ───────────────────────
11 Integration             merge, generate migrations once, wire cross-module flows
12 Verification            full test suite, browser sweep of every page as every role
13 Review + fixes          independent review, defect table, fixes, retrospective
```

### Why each foundation step is where it is

**1. Walking skeleton first.** Before any design, prove the toolchain: the solution builds, a Blazor
page renders, a test project runs. This is where the .NET 10 / .NET 11 package mismatch surfaced
(chapter 02) — in minute five, not hour five.

**2. Kernel types before anything that uses them.** `Money` is used by every module. If it changes
after forty files depend on it, forty files change. So the types with the most dependents are built
first and built carefully — `Money` got its zero-decimal-currency behaviour and its tests before any
feature existed.

**3. Tenancy and identity before any feature.** Every feature is "a user of an organization does
something to that organization's data". Bolting tenancy on later means revisiting every query. Built
first, it is automatic: later code gets it without asking.

**4–5. Plumbing and UI shell before features**, for the same reason: every feature needs to audit,
notify, show a form and report an error. Decide once.

**6. One real feature before the briefs.** This is the step most often skipped. Until one feature
has gone all the way through — domain rule, use case, validation, permission, audit, page with a
form, API endpoint, integration test — the conventions are theory. Building team management found
real problems (how does a Blazor form post work with antiforgery tokens? where do field errors go?
what does a failed permission check look like in the API?) and their answers became the conventions.
The agents then had a working example to copy instead of a description to interpret.

**7–8. Test harness and fitness tests before the agents.** An agent's only reliable signal of "am I
doing this right?" is a test. The harness (`WaypointFactory`) and the architecture tests had to exist
first so that signal was available from the agent's first build.

**9. The working agreement last**, because it is written *from* the foundation: it documents what was
actually built, including the traps actually hit.

### What was deliberately left for later

| Postponed | Until | Why |
|---|---|---|
| EF Core migrations | Integration | Three agents each generating migrations against a changing model produce conflicting snapshots. Tests use `EnsureCreated`; the integrator generates one clean initial migration. |
| Browser-driven end-to-end tests | Verification | They test pages that do not exist yet, and are slow to iterate on. HTTP-level integration tests cover each module while it is being built. |
| Deployment files (Dockerfile, CI) | During the parallel phase | Independent of every module; the orchestrator wrote them while the agents were working. |
| Performance tuning | After review | Measure first. The design avoids the known traps (paging everywhere, projections instead of loading aggregates). |

Postponing is a decision, so it is written down. An unrecorded postponement is a forgotten feature.

## How the modules were cut

Three agents, so three modules. The cut follows **data ownership**, with seams where results meet
(chapter 01 explains the two mistakes that led to this rule):

| Module | Owns | Depends on (foundation only) | Feeds others through |
|---|---|---|---|
| **People** | Contracts, onboarding, documents, quotes, offboarding; steward of `Worker` | `Worker`, `CountryCatalog`, invitations | Worker lifecycle events |
| **Pay** | Payroll runs, payslips, contractor invoices, payments, FX, client invoices | `Worker`, `StatutoryCalculator` | — (it consumes) |
| **Manage** | Leave, expenses, benefits, webhooks, audit viewer, reports, ops console | `Worker`, outbox, audit entries | `IPayrollInputProvider` |

Two properties make this cut work:

- **No module needs another module's tables.** Everything shared (`Worker`, `Organization`) is in the
  foundation and already built.
- **The modules are roughly equal in size.** Unequal cuts mean one agent finishes early and the
  critical path is the longest module anyway.

`Worker` is the one shared entity all three care about. It was given a *steward*: the People agent may
add members to it; nobody may rename or remove one. That rule, written into the brief, is what
allowed Pay and Manage to code against `Worker` while People was extending it.

## The order inside a feature

Every module brief implies the same inner sequence, and it is worth internalising because it applies
to any feature you will ever build:

1. **Domain rule first** — the entity, its states, its invariants, pure calculations. Unit-test them.
   No database, no UI. If you cannot state the rule in a test, you do not understand the feature yet.
2. **Use case** — permission, validation, load, call the domain, audit, save.
3. **Persistence** — the entity configuration; an integration test through a real database.
4. **API endpoint** — a thin wrapper over the use case.
5. **Page** — also a thin wrapper over the *same* use case.
6. **Seed data and dashboard contribution** — so the feature is visible in the demo.
7. **Journal chapter** — while the reasoning is fresh.

The direction is inside-out: from the rule nobody can argue with (a payslip's net must equal gross
minus deductions) outward to the things that change often (layout, wording). Building outside-in —
page first — feels faster and produces a UI that dictates a data model.

## Options we considered

- **Start all agents at once and let conventions emerge.** Rejected for the reason in "The problem".
  Earlier projects on this machine tried variations of it; the cost showed up as integration work.
- **One agent builds everything sequentially.** No coordination problem at all, and much slower; also
  one context has to hold the whole system, which is exactly where long agent sessions degrade.
- **More, smaller agents (one per feature).** More parallelism on paper. Each additional boundary is
  another seam to design and another merge. Three coarse modules with rich seams beat ten fine ones.
- **Vertical slices across all modules first ("thin end-to-end, then thicken").** A very good strategy
  for a human team discovering requirements. With requirements already fixed and seams pre-designed,
  thick-per-module was cheaper. If the seams had been uncertain, this would have been the choice:
  one thin hire→pay→bill path through all three modules before anything else.

## How it can go wrong

- **The foundation is wrong.** Every module inherits the mistake. Guard: the foundation has more tests
  per line than anything else, and the reference feature exercises every part of it.
- **The foundation is too big.** The orchestrator becomes the bottleneck. Guard: it contains only what
  two or more modules need. (Time off is not foundation; `Worker` is.)
- **A needed seam is missing.** An agent discovers mid-build that it needs something from another
  module. Guard: the brief tells agents what to do — make the smallest additive change, report it.
  Chapter 90 lists the ones that occurred.

## What actually went wrong

The foundation took noticeably longer than "a bit of setup" suggests, and it found nine real defects
in *itself* before any agent started (chapter 05 lists them). That is the argument for the order:
those nine would otherwise have been found by three agents, three times each, in three different ways.

## Working with an agent on this

Sequencing is an orchestrator's job, but an agent is a good critic of a plan:

> "Here is my build order. For each step, name something a later step needs that this order does not
> provide yet. Then name the step most likely to invalidate earlier work if it goes badly."

Whatever it names for the second question should move earlier.

## Exercises

- **Junior:** Take the inner sequence (domain → use case → persistence → API → page) and trace one
  existing operation through it: `ChangeMemberRole`. Name the file for each step and the test that
  covers it.
- **Mid-level:** A fourth module is requested: **equipment** (the client ships a laptop to each new
  hire and recovers it at offboarding). Decide what it owns, which foundation types it reads, which
  events it subscribes to, and whether it needs a new seam. Write its brief in the style of
  `docs/briefs/`. Could it have been built in parallel with the other three from day one? What would
  have had to be in the foundation?
