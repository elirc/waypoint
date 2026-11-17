# 92 — Retrospective and what to build next

> **You will learn:** how to judge whether a build went well (not whether it finished), what to keep and change
> about the agentic process, what "production quality" still lacks here, and where to take the codebase next.
> **Code:** the whole repository; `git log --oneline` tells the story in about twenty commits.

## What was built

| | |
|---|---|
| Modules | Foundation (identity, tenancy, outbox, files, audit) · People · Pay · Manage |
| Domain | 15 countries, 19 currencies, 47 database tables, 108 use-case classes |
| Interfaces | Server-rendered web app for staff and workers · versioned JSON API with API keys · signed webhooks |
| Tests | 700: 486 unit, 7 architecture fitness functions, 207 integration against real PostgreSQL (migrations applied each run); plus a 587-check UI sweep |
| Code | ~33,000 lines of C#, Razor and CSS (excluding generated migrations), ~8,700 of them tests |
| Journal | 27 chapters, ~3,500 lines |
| Agents | 3 module agents in parallel (Claude Fable), 1 independent reviewer (Claude Opus), 1 orchestrator (Fable, then Opus) |

## What went well, and why

**The foundation-first order paid for itself.** Recovered Pay code compiled against two other merged modules on
the first attempt; the only merge conflict in ~33,000 lines was two modules appending to the same stylesheet.
That is not luck. It is the direct result of four decisions from chapters 03–06: composition by convention (no
shared registration file to fight over), disjoint folder ownership, seams written before any implementer existed,
and a reference feature to copy.

**The payroll seam needed no change.** The riskiest interface in the design — three features feeding payroll,
built by two agents who never saw each other's code — worked the first time it ran for real. Designing a seam so
each side can be finished and tested alone (chapter 06) is the single most transferable idea in this journal.

**Honest reports.** Asking agents for exact commands, counts and *known gaps* produced reports that matched
reality on re-run, and whose gap lists became the integration backlog. Asking for doubts is cheap and works.

**Bugs were found by running things, not reading them.** Every significant defect in chapters 05 and 90 — the
concurrent DbContext, the payout deadlock, the out-of-order events, the hidden net-pay column — was found by
executing code under realistic conditions and then refusing to accept "flaky" as an explanation.

## What went badly, and what to change

| What happened | Cost | Change next time |
|---|---|---|
| Two worktrees were created from the wrong repository | Agents had to notice and recover by cloning | Initialise the repo **before** starting the session, and verify every worktree's base commit right after launch |
| The Pay agent was stopped by a usage limit with nothing committed | Work survived only because the worktree was kept | Brief agents to commit at each milestone, not only at the end |
| Each module invented its own FX table | Three diverging rate sources; an integration refactor | Treat any "you cannot see X, so work around it" in a brief as a missing foundation item |
| An ordering bug in the foundation passed tests for days | Hidden until more events existed | Test ordering with many events in one transaction, not three |
| The deadlock was invisible on the Pay agent's branch | One production-grade bug reached integration | Ask agents to run concurrency tests in a loop, and say so in the brief |
| Two high-severity design errors (worker-identity takeover, client self-funding) survived 690 tests | Found only by the independent review (chapter 91) | Commission the independent review earlier — after the foundation, not only at the end — and give it the business model, not just the code |

Note what is *not* on this list: "the agents wrote bad code". The code was good. Nearly every problem was in the
environment, the briefs, or the foundation — the parts the orchestrator owned. That is the normal shape of
agentic work, and the most important thing for a lead to internalise: **your leverage, and your mistakes, are in
the setup.**

## How "production quality" is it, honestly?

Solid for the parts it covers: authorization in every use case, tenant isolation enforced three ways, money in
exact decimal with currency-aware rounding, idempotent money movement, an outbox, migrations, health checks,
security headers, rate limiting, CI, a container image. Before real customers it still needs (the review's accepted risks in chapter 91 belong on this list too — notably antiforgery for cookie-authenticated API writes):

1. **Real integrations behind the existing ports** — a payout provider (with webhooks and reconciliation), an
   e-signature provider, an email provider, object storage with virus scanning. The ports exist; the adapters do not.
2. **Real country rules.** The catalogue is illustrative. A licensed tax engine or in-country payroll partners,
   effective-dated rules, and yearly updates are a product of their own.
3. **Operations.** Structured logging to a central store, metrics and alerts (outbox lag, failed payments, webhook
   failure rate), backups with restore drills, a data-protection key ring in shared storage
   (`DataProtection:KeysPath`), secrets in a vault.
4. **Identity for enterprises.** SSO (OIDC/SAML), MFA, SCIM provisioning. The cookie scheme leaves room for them.
5. **Defence in depth for tenancy.** PostgreSQL row-level security as a second wall behind the query filter
   (chapter 03's exercise).
6. **Accessibility and localisation audits** by people, beyond the automated checks in chapter 90.
7. **Data retention and privacy** — erasure requests, retention periods per country, export of a worker's data.

## What to build next (in order)

1. **Payout provider adapter** behind `IPaymentGateway`, with inbound webhooks and a daily reconciliation report.
   It turns the most-simulated flow into a real one and exercises every money-movement guard in chapter 25.
2. **Effective-dated country rules** moved from code to reviewed data, with a rule version stamped on each payslip.
3. **Row-level security** for tenant tables.
4. **SSO + MFA** for staff logins.
5. **A worker mobile view** of payslips and leave — the most-used screens by the largest group of users.

## Exercises (capstone)

- **Junior:** Pick one item from "How production-quality is it?" that you could finish in a day (for example,
  a `/health/ready` check for outbox lag). Write the brief first (chapter 06's skeleton), have an agent build it,
  verify it yourself, and add a dated entry at the end of chapter 90 describing what happened.
- **Mid-level:** Plan item 1 of "What to build next" as an orchestrator would: what goes in the foundation first,
  what the brief says, which hard parts you name, what the cross-module test is, and how you will know the adapter
  is safe to switch on for one customer before everyone. Then build it.
