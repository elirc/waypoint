# 06 — Agentic engineering: briefs, ownership, worktrees, verification

> **You will learn:** how to split work between AI agents so they do not collide, what goes in a brief,
> why each agent got its own copy of the repository, and how to verify work you did not watch being done.
> **Code:** `CLAUDE.md`, `docs/briefs/people.md`, `docs/briefs/pay.md`, `docs/briefs/manage.md`.

## The problem

An agent is a fast, knowledgeable engineer with three unusual properties:

1. **It starts with no knowledge of your project.** Everything it knows is what it reads.
2. **You cannot watch it work, and it cannot ask you questions** (in a parallel run). It will make
   every decision you left open — plausibly, and not necessarily the way you would.
3. **It reports success in the same confident tone whether or not it succeeded.**

Running three of them at once adds a fourth: they share a machine. None of this is a reason not to
use them. It is a list of things the *process* has to supply.

## The process, and what each part is for

### 1. Write the contracts before the code

Before any agent started, the orchestrator wrote every file two agents might both need: the shared
entities, the ports between modules (`Ports.cs`), the base page, the UI kit, the test harness. An
agent can then depend on `IPayrollInputProvider` without waiting for — or guessing at — the agent
implementing it.

The check for "is my contract good enough?": could each side be finished and tested if the other
side never existed? If the answer is no, the seam is not designed yet.

### 2. Give each agent files nobody else touches

Each brief opens with a **"You own"** list of folders. Agents add files inside their folders and
never edit shared ones. This only works because of the convention-based composition from chapter 03:
there is no `Program.cs` line to add, no central DbContext to extend, no route table to edit.

The exception is stated as explicitly as the rule: the `Worker` entity has a steward (the People
agent) who may **add** to it and may not rename or remove anything.

### 3. One working agreement, read first

`CLAUDE.md` is loaded automatically by the agent tooling at the start of every session, which makes
it the right place for what *every* agent must know: commands, the folder map, the rules, the UI
conventions, and the **known traps** — each one a mistake already made once (chapter 05), written
down so it is not made three more times. A good test for an entry: would a strong engineer who had
never seen this repository get it wrong without being told? If not, leave it out — long agreements
get skimmed.

### 4. A brief per agent

The three briefs share a skeleton:

| Section | Purpose |
|---|---|
| One-paragraph mission | What part of the business this is, in plain language |
| **You own** | The folders. Everything else is read-only. |
| **Routes you own** | The URLs. Other modules link to them by URL only. |
| **What to build** | Numbered features, each with the *hard part named* |
| **Things the other modules rely on** | The promises this module must keep |
| **Journal chapters you write** | Documentation is a deliverable, not an afterthought |
| Ground rules | Same for everyone: quality bar, how to verify, how to commit |
| **Handoff report** | The exact shape of the final message |

Three things in there do most of the work.

**Name the hard part.** Compare two ways of asking for the same feature:

> *"Build contractor invoice payments."*

> *"Finance pays approved contractor invoices. Guard against duplicates (same contractor + invoice
> number) and against paying twice (idempotency key on the pay operation, enforced in the database)."*

The first gets a button that sets `Status = Paid`. The second gets the feature. An agent does not
know which of the hundred possible concerns you care about; a brief's job is to say which ones are
not optional. If you cannot name the hard part of a feature, you are not ready to delegate it.

**Describe the goal, leave the design.** The briefs say *what must be true* ("nothing is paid twice",
"a policy cannot go below the statutory minimum") and mostly leave *how* open ("accrual or upfront
grant — pick one, justify, make the other an exercise"). Over-specifying wastes the agent's judgement
and makes the orchestrator the bottleneck; under-specifying produces something plausible and wrong.

**Fix the shape of the answer.** The handoff report has numbered sections, including
*"Foundation changes: every file outside your folders that you touched, and why"* and *"Known gaps,
shortcuts and anything you are unsure about"*. Asking for doubts explicitly is the only reliable way
to get them; an unprompted report lists achievements.

### 5. A separate worktree per agent

A git **worktree** is a second checkout of the same repository in another folder, on its own branch.
Each agent ran in one.

Why not three agents in one folder? Because `dotnet build` writes to shared `bin/` and `obj/`
directories. Three concurrent builds lock each other's files and fail at random — and an agent that
sees a failed build tries to *fix* it, usually by changing code that was fine. Notes from earlier
multi-agent projects by this orchestrator were blunt about it: most of the lost time went to agents
fighting over a shared workspace, not to engineering.

Separate worktrees give each agent its own build output and its own branch. The shared resources
that remain were handled one by one:

| Shared resource | Collision | Handled by |
|---|---|---|
| Build output | File locks, corrupt builds | Worktree per agent |
| Git index | Interleaved commits | Branch per worktree |
| Test database | One suite deleting another's data | Each test run creates and drops its own database |
| Dev database | Three different schemas in one database | `./scripts/dev.ps1 -Name <module>` → a database per agent |
| HTTP port | "Port in use", or a health check answered by the wrong server | A port per agent in each brief |
| Migrations | Conflicting model snapshots | Nobody generates them until integration |

The cost is paid at the end: three branches to merge. Disjoint ownership is what keeps that cheap.

### 6. Verification you did not delegate

The rule: **an agent's report is a claim, not a result.** After the agents finish, the orchestrator
re-runs every gate itself on the merged code — build, the full test suite (more than once), the
application in a browser as each role. Chapter 90 records what the reports said and what the re-run
found; chapter 91 records what an independent review found that neither the agents nor the tests did.

Two specific habits:

- **Check the exit code of the command, not of the pipeline.** `dotnet test | Select-String Failed`
  succeeds when the *filter* succeeds. A build can fail and the line still exit zero.
- **Run suspicious suites repeatedly.** One green run of a timing-dependent test proves little
  (chapter 05, item 9).

## Options we considered

| Alternative | When it is right | Why not here |
|---|---|---|
| One agent, one long session | Small projects; exploratory work | Slow, and quality drops as a single context fills with forty features |
| Agents sharing one folder with file-ownership rules | Tiny, quick tasks with no build step | Build-output collisions; ownership rules get broken under pressure |
| Many small agents (one per feature) | Truly independent features | Each boundary needs a contract; integration cost grows faster than speed |
| A scripted pipeline (plan → build → review as code) | Repeated, uniform work — e.g. applying one change to fifty services | Three large, different modules need judgement more than uniformity |
| Agents that message each other while working | Tightly coupled work | Coupling should be removed by design (seams), not serviced by chatter |

And the option to remember: **do not use an agent at all.** A change you can describe in a sentence
and verify at a glance is faster to make than to brief. Delegation has a fixed cost — writing the
brief, waiting, verifying — and it pays only when the work is large or parallel.

## How it can go wrong

| Failure | What it looks like | Guard |
|---|---|---|
| Convention drift | Three modules, three styles | Reference slice + `CLAUDE.md` + architecture tests |
| Silent scope cut | "Done" — minus the hard 20% | Hard parts named in the brief; "known gaps" section; orchestrator re-verification |
| Invented interface | Agent assumes another module's type names | "You cannot see their code and must not assume their type names" + seams |
| Collateral edits | An agent "fixes" a shared file | Ownership list; worktree isolation makes it visible as a merge conflict |
| False green | Report says tests pass | Re-run by the orchestrator, with exit codes |
| Plausible nonsense in docs | A journal chapter describing bugs that never happened | The template demands real events; reviewed against the code and history |

## What actually went wrong

Recorded at the time of writing, while the agents were still running — the outcomes are in
chapters 90 and 91, deliberately kept separate so this chapter stays an honest account of the plan
rather than a tidied-up story.

What had already gone wrong by this point was all in the orchestrator's own work (chapter 05). That
is typical and worth knowing: **the agents amplify the foundation.** A defect there is not one bug,
it is one bug per module built on it.

## Working with an agent on this

A brief you can reuse, shrunk to its skeleton:

```markdown
# Brief — <feature>
You are adding <one sentence: who gets to do what>.

## You own
<files/folders>. Everything else is read-only; if you must change it, keep the change additive and report it.

## What must be true when you are done
1. <behaviour, phrased as an outcome, with the hard case named>
2. …

## Read first
<the two or three files that show how things are done here>

## Verify
<exact commands>. Report the commands you ran and the numbers you saw.

## Report back
1. What you built. 2. Test results. 3. Files touched outside your area. 4. What you are unsure about.
```

If writing section two is hard, the task is not understood well enough to hand over. That difficulty
is information; it is the brief doing its job before any code exists.

## Exercises

- **Junior:** Pick a small feature Waypoint lacks — for example, letting a user edit their display
  name on `/account`. Write the brief using the skeleton above *before* prompting an agent. Run it.
  Then list every question the agent had to guess the answer to, and rewrite the brief so the next
  run would not have to guess.
- **Mid-level:** Take the Pay brief (`docs/briefs/pay.md`) and split it for **two** agents working in
  parallel. Decide the ownership boundary, the contract between them, and what has to be written
  first by you. Then argue whether the split is worth it — what you gain in time and what you add in
  integration risk.
- **Mid-level:** The verification step is manual. Design an automated gate an agent must pass before
  its work is accepted (commands, thresholds, what counts as a flaky result). What can a gate *not*
  check, and who checks that?
