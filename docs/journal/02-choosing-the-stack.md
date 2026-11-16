# 02 — Choosing the stack

> **You will learn:** how to choose technology by listing constraints first, why "boring" is a feature,
> and how to notice when a default is quietly wrong for your situation.
> **Code:** `Directory.Packages.props`, `Directory.Build.props`, the four projects under `src/`.

## The problem

The only fixed constraint was **C# and .NET**. Everything else — how the UI is rendered, which
database, which libraries — was open. Open choices are where projects lose weeks, so each one was
decided against a written list of what this particular project needs:

1. **Correctness with money and law.** Decimal arithmetic, real transactions, real constraints.
2. **Many forms and tables, little animation.** It is a back-office product.
3. **Built largely by agents working in parallel.** Fewer moving parts means fewer ways to collide.
4. **One person should be able to run all of it** with one command, on one machine.
5. **Readable by a junior.** A learner must be able to follow a request from the browser to the database.

## Options we considered

### User interface

| Option | When it is right | Why not here |
|---|---|---|
| React/Angular SPA + JSON API | Rich client interactivity, separate front-end team | Two toolchains, two build systems, every rule written twice (validation, permissions). Constraint 3 and 5 both suffer. |
| Razor Pages / MVC | Server-rendered forms; very mature | A fine choice. Lost narrowly: Blazor components give reusable UI pieces (`Card`, `Field`, `Badge`) with less ceremony than tag helpers and partials. |
| Blazor WebAssembly | Offline-capable or very interactive apps | Ships the runtime to the browser, needs a JSON API for everything, slower first load. |
| Blazor Server (interactive everywhere) | Internal tools with live updates | Every user holds a websocket and server memory; a dropped connection freezes the page; scoped services live as long as the connection, which makes database contexts dangerous. |
| **Blazor static server rendering** (chosen) | Form-and-table applications | Each request renders HTML on the server and finishes. Plain HTTP: easy to test, cache, secure and reason about. |

The chosen mode is worth one more sentence because it is the least familiar: with static SSR a Blazor
page behaves like a classic web page. A GET renders it. A form POST runs a handler and redirects. No
websocket, no client state. We keep the *component model* and give up interactivity we did not need.
A small interactive island is still possible (`@rendermode InteractiveServer`) for a widget that
earns it; `CLAUDE.md` restricts those to pure calculations for the reason in the table above.

**What this choice costs:** no instant feedback without a round trip; multi-step flows need
server-side drafts; you must understand the POST lifecycle (chapter 05). We judged that a fair price.

### Database

- **SQLite.** Zero setup. Rejected: weak decimal and date-time support (it would compare money as
  text or floating point), no row locking, none of the features the design leans on.
- **SQL Server.** The traditional .NET partner and a perfectly good choice. Not chosen because
  PostgreSQL was already available locally and offers the two specific features below for free.
- **PostgreSQL** (chosen). `numeric` for exact money, `FOR UPDATE SKIP LOCKED` for the outbox queue
  (chapter 05), partial indexes, `jsonb`, and the `xmin` system column as a ready-made optimistic
  concurrency token.

### Data access

- **Dapper / hand-written SQL.** Fastest and most explicit. Rejected for the write side: we would
  hand-maintain mapping for ~60 tables, and lose change tracking, which is what makes "one
  SaveChanges per use case = one transaction" work.
- **EF Core** (chosen), with raw SQL where the ORM cannot express something (exactly one place so far:
  the outbox's locking read).

### Libraries we deliberately did not add

Each of these is a good library. Each was left out because the plain version was small enough to own:

| Common choice | What we did instead | Reason |
|---|---|---|
| MediatR | A use case is a class with a method; pages and endpoints inject it directly | One less layer of indirection for a learner to trace; no pipeline magic. |
| FluentValidation | A 60-line `Validator` (collects field errors, throws once) | Validation rules sit in the use case next to the code they protect. |
| AutoMapper | LINQ `Select` into record DTOs | Mapping is visible, and projections run in SQL. |
| ASP.NET Core Identity (the full stack) | Its password hasher only, plus ~200 lines of our own | Identity's schema assumes one tenant and its UI assumptions fight a multi-organization model. We kept the one part that is genuinely hard to get right: PBKDF2 password hashing. |
| Tailwind / Bootstrap / a component vendor | One hand-written stylesheet driven by CSS variables | No Node toolchain, no build step, dark mode for free. Constraint 3: nothing to install concurrently. |
| An external identity provider | Local accounts | A real deployment would add SSO (OIDC) for enterprise customers; it slots in beside the cookie scheme. |

The honest counter-argument: every hand-rolled piece is something we now maintain. The rule used was
*replace a library only when our version is under ~200 lines and has tests*. Password hashing failed
that test, so we did not write it.

### Tests

- **In-memory database or SQLite for speed.** Rejected. They behave differently from PostgreSQL
  exactly where it matters (decimals, constraints, locking), so tests would pass on code that fails
  in production.
- **Testcontainers.** The usual answer; needs Docker, which was not reliable on the build machine.
- **A real local PostgreSQL, one throwaway database per test run** (chosen). Tests never clean up
  between cases: each test creates its own organization, and tenant isolation — the thing we most
  need to be true — is what keeps tests from seeing each other's data. The test suite therefore
  exercises the isolation mechanism on every single run.

## What we built and in what order

1. Four projects (`Domain`, `Application`, `Infrastructure`, `Web`) and three test projects.
2. `Directory.Build.props`: nullable reference types on, **warnings are errors**.
3. `Directory.Packages.props`: every package version in one file.

Warnings-as-errors matters more with agents than with people. An agent will happily leave fifty
warnings behind; a failed build it will fix.

## How it can go wrong

- **"Latest" is not "compatible".** See the next section.
- **A second toolchain appears.** The moment someone adds an npm package, every agent needs Node,
  installs run concurrently, and the build has two failure modes. Guard: it is written in `CLAUDE.md`
  ("No Node toolchain") and nothing in the repository needs it.
- **A convenient package brings a framework.** Guard: packages are pinned centrally; an agent that adds
  one must say so in its handoff, so it is reviewed.

## What actually went wrong

**The first package install failed, and the failure was the internet being ahead of the machine.**
`dotnet add package Microsoft.EntityFrameworkCore` fetched version 11.0.0 — the newest — which
requires the .NET 11 SDK. The machine has .NET 10. NuGet's default is "latest", not "latest that
works for you".

The fix was to ask the package feed which 10.0.x versions exist and pin them all in
`Directory.Packages.props`, with a comment saying why. The lesson is general: **your tools' defaults
assume a present that may not be yours.** An agent's training has the same problem in the other
direction — it may believe an older version is current. Either way the remedy is identical: look the
version up, pin it, and write down the reason so the next person does not "helpfully" upgrade it.

## Working with an agent on this

Stack decisions belong to the orchestrator. An agent asked "what stack should I use?" answers with
the most common stack in its training data, which is an average of everyone else's constraints. Give
it yours instead:

> "Constraints: one deployable, server-rendered UI, no JavaScript build step, PostgreSQL, everything
> testable over plain HTTP. Propose the smallest .NET stack that satisfies these and name one thing
> each choice makes harder."

The last clause is the valuable one. A recommendation without a cost is an advertisement.

## Exercises

- **Junior:** Open `Directory.Packages.props`. For each package, find where it is used and write one
  sentence on what would have to be written by hand if it were removed.
- **Mid-level:** A customer demands live-updating payroll approval (two approvers see each other's
  actions without refreshing). Design the smallest change: which single component becomes
  interactive, what it is allowed to call, how it learns about changes, and what you would test.
  Explain why making the whole page interactive is the wrong answer.
