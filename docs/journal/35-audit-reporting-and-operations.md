# 35 — Audit log, reports and the operations console

> **You will learn:** what makes an audit log trustworthy (append-only, same transaction); how a CSV file can
> attack the person who opens it; how to build reports that let the database do the counting; and how to read
> across tenants on purpose without weakening tenant isolation.
> **Code:** `src/Waypoint.Application/Reporting/`, `src/Waypoint.Application/Admin/OperationsConsole.cs`,
> `src/Waypoint.Web/Components/Pages/Manage/{AuditLogPage,ReportsPage,AdminConsolePage}.razor`,
> `tests/Waypoint.IntegrationTests/Manage/AuditReportsAdminTests.cs`.

## The problem

Three audiences want to look *across* the data rather than at one record.

- An **auditor** asks: who approved this expense, and when? Show me everything that happened to this worker.
- A **finance or HR lead** asks: how many people do we employ in each country, how much leave was taken, what
  did we reimburse?
- A **Waypoint operator** asks: is the platform healthy — is any event stuck?

A worked example of the first. Finance approves Lukas's 499 USD conference ticket at a rate of 0.9259. The audit
log gains one row: *Farid Haddad · expense_claim.approved · ExpenseClaim · "Approved Lukas Weber's training
expense of 499.00 USD…; reimbursing 462.02 EUR"*, with the rate in its JSON detail. Six months later the row
is still there, exactly as written.

## Options we considered

**Can audit entries ever change?**

- *Editable by admins* ("to fix typos"). Rejected. An audit trail its subjects can rewrite proves nothing.
- **Append-only (chosen).** `AuditEntry` has no method that changes it, there is no use case and no endpoint that
  updates or deletes one, and a test asserts `DELETE` and `POST` on `/api/v1/audit-log` are not routes. Entries
  are written by `IAuditLog.Record` in the *same transaction* as the change, so an action and its record commit
  or roll back together. (A production system would add database-level protection too: a role without
  `UPDATE`/`DELETE` on the table. That is beyond what EnsureCreated can express and is left as a note.)

**CSV export**

- *Write values straight out.* Dangerous. A cell that begins with `=`, `+`, `-` or `@` is run as a **formula** by
  Excel and Google Sheets. An attacker names themselves `=HYPERLINK("https://evil.example","Click")`, an admin
  exports the audit log, opens it, and clicks. This is *CSV injection*.
- *Strip those characters.* Changes the data.
- **Prefix such cells with an apostrophe (chosen)**, which tells a spreadsheet "this is text". Numbers go
  through `CsvWriter.Number` and are exempt — a negative amount legitimately starts with `-`.

**Where reports are computed**

- *Load rows, sum in C#.* Fine for a demo with ten workers; an unbounded read on a table that grows.
- *A reporting database or materialized views.* The right answer at scale; more than this product needs today.
- **`GROUP BY` in the transactional database (chosen).** Every report is an aggregate query, and its CSV twin
  calls the same method, so the screen and the file cannot disagree.

**Adding currencies together.** The expense report lists totals per *original* currency and never a grand total.
A total would need an exchange rate per claim; inventing one would make the report wrong with great confidence.

**The cross-tenant console.** Tenant isolation is automatic: every query is filtered to the caller's organization
and `IgnoreQueryFilters()` is banned. The operations console must count workers in *every* organization.

- *Switch the filter off for this one use case.* It would work. It also creates the first precedent, and the next
  "only this once" is harder to refuse.
- *A raw SQL `GROUP BY organization_id`.* One fast query, entirely outside the safety net.
- **Pin the tenant to one organization at a time (chosen).**

  ```csharp
  foreach (var organization in organizations.Items)
  {
      using var pin = tenant.Use(organization.Id);          // the normal filter, pointed at one tenant
      var active = await db.Set<Worker>().CountAsync(w => w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding, ct);
      …
  }
  ```

  Two small queries per organization on a page of 25. Slower than one clever query; there is no code path that
  could return another tenant's rows by mistake.

## What we built and in what order

1. `CsvWriter` and its tests — small, pure, and needed by four exports.
2. The audit search: actor (contains), action (prefix, so `leave_request` finds all four leave actions), entity
   type and id, date range. The page uses a plain `GET` form, so a filtered view is a URL that can be shared
   and paged. The export is capped at the newest 5,000 rows and says so.
3. Reports: headcount on each of the last twelve month-ends by country and type, leave days by type and month
   (from the per-day rows of chapter 33, so a request crossing a month end is split correctly), expenses by
   month, category and currency.
4. The console: organizations with member and worker counts, outbox health, dead letters with **Retry**.

*Dead letter* needs defining: the outbox retries a failing event eight times and then stops. The message stays in
the table, undelivered, so nothing is silently lost — but nothing will retry it either until a person does.

Risk controls on the console, stated plainly because this is the most dangerous page in the product:

- only platform administrators, checked in the use case (not only by the page attribute);
- counts and operational metadata only — no names, pay, or documents;
- a view is audited (at most once per 15 minutes per operator), in the operator's organization;
- a retry is audited **in the affected customer's own audit trail**, so their admins can see that Waypoint staff
  intervened.

## How it can go wrong

| Failure | Guard | Test |
|---|---|---|
| Formula in an exported cell | apostrophe prefix, then RFC 4180 quoting | `Csv_export_applies_the_filters_and_neutralises_spreadsheet_formulas` |
| `%` in a search box acting as a wildcard | parameterised `Contains`/`StartsWith` | `Audit_log_is_searchable…` (`actor=%25` finds nothing) |
| Another tenant's entries in a search or report | tenant filter | same test; `Reports_need_the_reports_permission_and_never_include_another_organization` |
| Organization owner opens `/admin` | platform-admin policy and use-case check | `Console_is_for_platform_admins_only_even_if_the_user_is_an_organization_owner` |
| Retrying a healthy message | `OutboxMessage.Requeue` only accepts dead letters | domain guard |
| Export of a huge log | hard cap, `Waypoint-Export-Truncated` header | `SearchAuditLog.ExportLimit` |

## What actually went wrong while building it

- **`80.2500` in a CSV.** Totals come back from a `numeric(19,4)` column with four decimals, so the first version
  of the export would have written `80.2500` for 80.25 EUR and `1.0` for one day of leave. It was noticed while
  writing the report test's expected line, before the test ever ran. Totals are now rounded to the currency's
  decimals and `CsvWriter.Number` drops trailing zeros.
- **An awkward month-end expression.** The first version of "the last day of each of the last twelve months, but
  today for the current month" was a single unreadable line with a pattern-matching trick. It was replaced by two
  plain `Select` calls. Nothing was broken; nobody could have reviewed it.
- **The retry needed a foundation change.** `OutboxMessage` had no way to reset its attempts — its setters are
  private, as they should be. Rather than updating columns behind the entity's back, one method was added to the
  foundation entity: `Requeue(now)`, which refuses anything that is not a dead letter. It is the only foundation
  type this module changed, and it is listed in the handoff.
- **Not built:** a viewer for *who looked at what* (read auditing) beyond the console; scheduled report emails;
  pruning or archiving of old audit rows.

## Working with an agent on this

The brief said of the console: "This crosses tenants on purpose — … do it through explicit, narrowly-scoped,
audited queries and explain the risk in the journal." Naming the risk in the brief is what kept the agent from
reaching for the fastest query. An instruction such as "show headcount per organization" alone would have
produced a cross-tenant `GROUP BY`.

A prompt worth reusing:

> "This page reads across tenants. Show me every query it runs, which filter applies to each, what personal data
> each returns, and where the access is recorded."

## Exercises

- **Junior:** add an "Entity id" text box to the audit filter form. Done when pasting a worker's id shows that
  worker's history and a malformed id shows an empty result, not an error page.
- **Mid-level:** make the export a background job that emails a link for logs over 5,000 rows. Watch for: the
  file must go through `IFileStorage` with `audit.read` as its permission, the job must run with the tenant
  pinned, and the link must not outlive the requester's access.
