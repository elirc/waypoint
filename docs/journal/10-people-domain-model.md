# 10 — The People domain model

*Entry dated 15–16 November 2026. Written by the People agent.*

> **You will learn:** how to split one big business area ("everything about a worker") into small entities that each own one decision; why some facts are stored and others are derived from a date; how one function can enforce "a manager sees only their direct reports" for a whole module; and what to check before you write the first line in a shared repository.
> **Code:** `src/Waypoint.Domain/People/`, `src/Waypoint.Domain/Workforce/Worker.cs` (the additions at the bottom), `src/Waypoint.Application/People/Directory.cs`, `src/Waypoint.Infrastructure/Persistence/Configurations/People/PeopleConfigurations.cs`.

## The problem

Acme Robotics wants to hire Aiko Tanaka in Japan. Acme has no Japanese company, so Waypoint's Japanese entity becomes her legal employer. This arrangement is called **Employer of Record (EOR)**: Waypoint employs, Acme directs the work, Waypoint bills Acme.

Between "we want Aiko" and "Aiko has left" a lot happens. Somebody prices the hire. Somebody fills in her role and salary. An agreement is written, sent, signed by her, signed by the company. She uploads a passport and a work permit. Her pay changes on 1 January. Two years later she resigns with 30 days of notice.

The foundation gave us one entity for all of this: `Worker`, with a status that moves `Draft → Onboarding → Active → Offboarding → Ended`. Two other agents (Pay and Manage) were coding against `Worker` at the same moment, so its existing members were frozen. The question for this chapter is: **where does everything else go?**

## Options we considered

### One fat `Worker` or many small entities?

**Option A — put it all on `Worker`.** Contract status, checklist flags, bank account, document columns. One table, no joins. This is the right choice for a prototype with one developer. We rejected it for three reasons. `Worker` is shared with two other modules, and every column we add is a column they must ignore. A worker has *many* contract versions, documents and pay changes, and "many" does not fit in columns. And a single row with forty columns has one concurrency token: two people editing unrelated things would collide.

**Option B — a second big aggregate, `Employment`, holding lists of versions, documents and changes.** An *aggregate* is a group of objects that is loaded and saved together so its rules stay consistent. This is the textbook answer and it is right when the rules span the lists ("total leave across all contracts"). Ours do not. Loading every document to tick one checklist item is waste, and EF Core would need navigation collections that the foundation style avoids.

**Option C — small entities that point at the worker by id (chosen).** Eleven of them, each owning one decision:

| Entity | The one thing it decides |
|---|---|
| `Quote` | What a hire was priced at, frozen at save time |
| `HireDraft` | Which wizard step the user reached and what they typed |
| `Contract` | Whether the agreement is draft, out for signature, in force or terminated |
| `ContractVersion` | The exact text of one version (immutable) |
| `ContractSignature` | Who signed which text, when and from where (immutable) |
| `ChecklistItem` | Whether one onboarding or offboarding task is done |
| `DocumentRequirement` | Whether the worker has a valid document of one type |
| `WorkerDocument` | One uploaded file and its review decision |
| `BankDetails` | Where the worker is paid (encrypted) |
| `CompensationChange` | One entry of pay history, possibly scheduled |
| `OffboardingCase` | One attempt to end the engagement |

The cost of option C is that consistency *between* entities is the use case's job: "amend the contract when the job title changes" is code in `UpdateWorker`, not a database constraint. We accept that and test it.

### Stored status or derived status?

A document requirement can be Missing, In review, Rejected, Valid, Expiring soon, Expired or Waived. The first design stored that as an enum column. Then the obvious question arrived: who flips Valid to Expired at midnight? A job would have to rewrite rows every night, and between midnight and the job the stored value would be a lie.

So `DocumentRequirement` stores **facts** (which document is approved, until when, what is in review) and computes the **status** from the facts and a date:

```csharp
public ComplianceStatus Evaluate(DateOnly today)
{
    if (IsWaived) { return ComplianceStatus.Waived; }

    var hasApproved = ApprovedDocumentId is not null;
    var expired = hasApproved && ExpiresOn is { } expires && expires < today;
    if (hasApproved && !expired)
    {
        // A still-valid document wins over whatever is happening to its replacement.
        return ExpiresOn is { } date && date <= today.AddDays(ExpiryWarningDays)
            ? ComplianceStatus.ExpiringSoon : ComplianceStatus.Valid;
    }

    return Review switch
    {
        RequirementReview.PendingReview => ComplianceStatus.PendingReview,
        RequirementReview.Rejected => ComplianceStatus.Rejected,
        _ => expired ? ComplianceStatus.Expired : ComplianceStatus.Missing,
    };
}
```

`today` is a parameter. The domain never reads the clock (rule 6, and an architecture test enforces it). That one habit is what lets a unit test ask "what is the status 61 days before expiry?" without waiting 61 days.

Rejected alternative: store the status *and* recompute nightly. It is the right choice when the status must be indexed for very large tables. We can index the facts instead (`expires_on`), which chapter 14 uses.

### Where does "a manager sees only their direct reports" live?

A **people manager** is a staff role that may read workers, but only those whose `ManagerWorkerId` is the manager's own worker id.

- *In each page* — rejected. The API would not be protected, and the rule would be written a dozen times.
- *In a database view or row-level security* — the strongest option, and right for a system with many applications on one database. Rejected here because the tenant filter already uses EF's one global filter per entity, and the rule depends on the caller's role, which the database does not know.
- *In one function that every People query starts from (chosen):*

```csharp
public static IQueryable<Worker> VisibleWorkers(IAppDb db, ICurrentUser user)
{
    var workers = db.Set<Worker>().AsQueryable();
    if (user.Role != OrgRole.PeopleManager) { return workers; }

    // A people manager without a worker record manages nobody: Guid.Empty matches no ManagerWorkerId.
    var self = user.WorkerId ?? Guid.Empty;
    return workers.Where(w => w.ManagerWorkerId == self);
}
```

A worker outside that set answers **404, not 403**. "Forbidden" would confirm that the id exists; "not found" tells a curious manager nothing.

## What we built and in what order

1. **Read before writing.** `CLAUDE.md`, the brief, the reference slice (`Team.cs`), the country catalogue, the test support. About a fifth of the whole session went here. It paid for itself: the first full build of 40 new files had two compiler errors.
2. **Additions to `Worker`** — six nullable personal-detail properties and `UpdatePersonalDetails(…, DateOnly today)`. Nothing renamed, nothing removed. `HasPersonalDetails()` is a *method* on purpose: EF Core maps properties, never methods, so there is no risk of it trying to create a column.
3. **All eleven entities and the pure policies** (`ContractTermsPolicy`, `OffboardingPolicy`, `EmploymentCostCalculator`, `BankAccountRules`). No database yet. Pure code first means the rules can be unit-tested before a single page exists.
4. **EF configurations**, then the existing 77 foundation tests again. They still passed, which proved the new tables, partial indexes and JSON columns could be created by PostgreSQL before any use case depended on them.
5. **Use cases, adapters, API, pages** (chapters 11–14), then tests, then the demo seeder walked through as each persona.

The unique indexes deserve a look, because they are part of the model, not decoration:

```csharp
builder.HasIndex(c => c.WorkerId).IsUnique();                               // contracts: one agreement per worker
builder.HasIndex(s => new { s.ContractVersionId, s.Role }).IsUnique();      // one signature per party per version
builder.HasIndex(c => c.WorkerId, "ux_compensation_changes_one_scheduled")
       .IsUnique().HasFilter("status = 'Scheduled'");                       // one pending pay change per worker
```

A use case checks "is there already a scheduled change?" before inserting. Two requests can both pass that check at the same instant. The index is what makes the second one fail. The check gives a friendly message; the index gives correctness.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| A manager reads a colleague's profile, pay or documents by guessing an id | Every query starts from `VisibleWorkers`; unknown → 404 | `DirectoryTests.People_manager_sees_only_direct_reports_everywhere` |
| Another tenant's id | Global tenant filter (foundation) | `DirectoryTests.Another_organizations_worker_is_a_404_on_every_route` |
| A manager is made to report to their own report | `UpdateWorker` walks up the chain (max 25 levels) | `DirectoryTests.Editing_a_worker_saves_audits_and_validates` |
| `%` typed in the search box matches everyone | `Contains()` is parameterised and escaped by EF | `DirectoryTests.Directory_lists_searches_and_filters_workers` |
| A caller asks for a million rows | `PageRequest` clamps to 100 | `DirectoryTests.Api_list_is_paged_and_stably_ordered` |
| Status column and reality drift apart | There is no status column; `Evaluate(today)` | `DocumentRequirementTests.Expiry_boundaries` |

## What actually went wrong while building it

**The workspace was the wrong repository.** The task said "you are in your own git worktree of that repository". The first `git ls-files` showed a TypeScript help-desk project. The worktree had been cut from a different repository that happens to live in the user's home folder. Waypoint was in another directory entirely, and the tooling (correctly) refused to let an isolated agent run git there. The way out was to clone Waypoint *into* the worktree folder and work on a `people` branch of that clone, so the result can still be fetched as a normal branch. Ten minutes lost, and a note at the top of the handoff. Had I started by trusting the sentence instead of running one command, I would have discovered it much later.

**A property that would have confused EF.** `Contract` first had `public ContractTerms Terms => new(…)`. `ContractTerms` is a record, and EF Core discovers reference-typed properties as possible relationships. I changed it to a method, `GetTerms()`, before the first build. To be honest about the evidence: I did not run the property version to see whether EF would have failed. I removed the question instead of answering it.

**Two nullable warnings.** `QuoteMath` validates that the country exists, throws if not, then uses it. The compiler cannot see through `ThrowIfInvalid()`, and warnings are errors here, so two builds failed on `country` being "possibly null". The fix is a `!` with the validation directly above it.

**Personal-detail columns have no length limit in the database.** `WorkerConfiguration` is a foundation file. The new string properties are validated in the domain (`Guard.NotBlank(…, 500)`) but map to unbounded `text`. That is listed as a gap for integration rather than fixed by editing a file I do not own.

## Working with an agent on this

The brief listed owned folders and one stewardship rule: "you may ADD members to `Worker`, never rename or remove". That single sentence is what made three parallel agents safe. It needed no further explanation.

What the agent had to work out alone: that "checklist" and "compliance" in the brief are the same rows seen at two moments (chapter 13), and that the brief's premise about the worktree was false.

How the result was verified: 94 unit tests on the pure rules, 56 integration tests through real HTTP, and a walk through the running app as HR, owner, finance, a people manager, an employee and a contractor.

A prompt worth reusing:

> Before you read the brief, prove where you are: print the repository root, the current branch, the last three commits and the top-level file list. If any of them contradict what you were told, stop designing and say so first.

## Exercises

- **Junior:** `ListManagerOptions` returns at most 500 candidates. Add a `search` parameter (name contains) so a large organization can find a manager, and a test with 3 workers where the search matches 1. Done when the hire wizard's manager field still lists everyone for a small organization.
- **Mid-level:** People managers currently see direct reports only. Product now wants *indirect* reports too (the whole tree under the manager). Change `VisibleWorkers` without loading the whole table. Watch out for: cycles (there is a guard on write, but old data may have one), depth limits, and the fact that one `Where` clause no longer expresses the rule — consider a recursive query or a maintained "reports-to path" column, and say which you would not choose and why.
