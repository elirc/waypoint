# 00 — How to read this journal

> **You will learn:** who this journal is for, how the project was actually built, and how to use the
> chapters to get better at engineering rather than just reading about it.

## Who this is for

You are a junior or mid-level software engineer. You can write a CRUD endpoint. You have probably used
an AI assistant to autocomplete a function. What you have not done yet is *lead* the construction of a
whole product — deciding what to build first, what to leave out, where the hard parts are, and how to
get several AI agents to build most of it without ending up with a pile of code nobody understands.

That is the skill this journal teaches. The product is **Waypoint**, a global employment platform:
a company uses it to hire people in countries where it has no legal entity, pay them correctly, and
manage them. The software is real and runs; the journal explains every important decision in it.

## How the project was built

One engineer acted as the **orchestrator** — in this build, an AI model (Claude) playing the role a
tech lead plays. The orchestrator:

1. decided the scope, the stack and the architecture (chapters 01–03);
2. wrote the **foundation** by hand: the shared types, tenancy, authentication, the UI shell, the test
   harness and one complete reference feature (chapters 04–05);
3. wrote a **working agreement** (`CLAUDE.md`) and one **brief** per module (`docs/briefs/`);
4. started **three agents in parallel**, each in its own copy of the repository, each owning one
   module (chapter 06);
5. merged their work, generated the database migrations, tested the cross-module flows, reviewed the
   result and fixed what the review found (chapters 90–92).

The three module agents wrote their own chapters (10–39) about the code they built. You will notice
the voice changes slightly between chapters. That is deliberate: it is what a real team's engineering
log looks like.

## What "agentic engineering" means here

It does **not** mean "ask the AI to build an app and hope". It means treating agents as capable
colleagues who have no memory of your project and no way to ask you a question mid-task. Everything
that follows from that — writing contracts before code, giving each agent files nobody else touches,
turning rules into tests, never accepting "done" without re-running the checks — is ordinary
engineering discipline. The agents make the discipline pay off faster, and they punish its absence
faster too.

A useful mental model, which chapter 06 develops:

| A human team needs | An agent team needs the same thing, as |
|---|---|
| Onboarding | `CLAUDE.md` — conventions, commands, traps |
| A ticket | A brief — goal, scope, what you own, what done means |
| Code review | Executable rules (architecture tests) + an independent review pass |
| A definition of done | Commands to run and numbers to report |
| Not stepping on each other | Disjoint folders and separate worktrees |

## How each chapter is laid out

Module chapters follow one template (it is in `docs/journal/README.md`): the problem, the options
considered, what was built and in what order, how it can go wrong, what actually went wrong, how the
agent was directed, and exercises. The two sections people skip and should not:

- **Options we considered.** A decision you cannot argue against is a decision you do not understand.
  Every significant choice lists at least two alternatives and the reason they lost *here*. Often the
  rejected option is the right one in a different situation, and the chapter says which.
- **What actually went wrong.** These are real. For example, the foundation shipped with a bug that
  made one test fail intermittently (twice in its first seven runs); chapter 05 walks through how it was found and why the
  first instinct ("flaky test, re-run it") would have shipped a production defect.

## How to use the exercises

Each chapter ends with a **junior** exercise (a contained change with a clear finish line) and a
**mid-level** exercise (a design problem with trade-offs). Do them with an agent, the way the project
was built:

1. Write a brief for the change *before* you prompt anything. Three parts: what should be true when
   it is finished, which files may change, how you will verify it.
2. Let the agent work. Do not steer every line.
3. Verify it yourself: run the tests, run the app, try to break it.
4. Compare what you got with what you asked for. The gap is feedback on your brief, not on the agent.

## Running the code while you read

```powershell
./scripts/pg.ps1 start      # local PostgreSQL on port 5446
./scripts/dev.ps1           # http://localhost:5080 with demo data
dotnet test Waypoint.slnx   # every rule in this journal that can be tested, is
```

Sign in as `owner@acme.test` (password `waypoint-demo-1`). Other personas are listed in `CLAUDE.md`;
switching between them is the quickest way to see the permission model at work.

## A short glossary

- **EOR (Employer of Record):** a company that legally employs a worker on behalf of another company.
- **Tenant:** one customer organization. All of a tenant's data must be invisible to every other tenant.
- **Use case:** one business operation ("approve a payroll run"), implemented as one class.
- **Seam / port:** an interface that lets two parts of the system cooperate without knowing each other.
- **Gross-to-net:** the calculation from a salary to the money that lands in a bank account.
- **Idempotent:** safe to do twice — the second attempt changes nothing.
- **Outbox:** a table of events written in the same transaction as the data change, delivered afterwards.
- **Four-eyes:** a rule that the person who prepares something cannot be the one who approves it.
- **Fitness function:** an automated test of an architectural rule (for example "the domain layer has no database code").
- **Worktree:** a second checkout of the same git repository in another folder, on its own branch.
