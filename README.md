# Waypoint

A global employment platform: hire people in countries where you have no legal entity, pay them
correctly in their own currency, and manage them — Employer of Record, contractor management and
global payroll in one application.

Waypoint is an original product in the same category as commercial EOR platforms. It was built as a
production-quality reference implementation in **C# / .NET 10** and as a teaching project: the
[engineering journal](docs/journal/README.md) explains every significant decision for junior and
mid-level engineers, including how the work was divided between AI agents.

> Country tax and contribution rates in this repository are **illustrative approximations**, not legal
> or tax advice. Payments, e-signatures and email are simulated behind interfaces (see the journal, chapter 01).

## What it does

| Area | Capabilities |
|---|---|
| **People** | Worker directory, employment cost calculator and quotes, guided hiring for employees and contractors, contract generation and signing, onboarding checklists and document review, compliance tracking, compensation history, offboarding |
| **Pay** | Gross-to-net payroll engine for 15 countries, payroll runs with four-eyes approval, payslips, contractor invoicing and payments, FX rates, client billing with sequential invoices, payroll cost reports |
| **Manage** | Time-off policies, ledger-based balances and approvals, expense claims with receipts, benefits enrollment, signed webhooks, audit log, reports, platform operations console |
| **Platform** | Multi-tenant isolation, role-based permissions, session and API-key authentication, transactional outbox, JSON API (`/api/v1`, OpenAPI at `/openapi/v1.json`) |

## Run it

Prerequisites: .NET SDK 10 and PostgreSQL 16+ (the scripts assume a local cluster on port 5446; set
`ConnectionStrings__Default` to use another).

```powershell
./scripts/pg.ps1 start     # start the local PostgreSQL cluster (Windows helper)
./scripts/dev.ps1          # migrate, seed demo data, serve http://localhost:5080
```

Sign in with any demo account (password `waypoint-demo-1`):

| Account | Role |
|---|---|
| `owner@acme.test` | Owner — everything |
| `hr@acme.test` | HR manager — hiring, onboarding, time off |
| `finance@acme.test` | Finance manager — payroll, invoices, billing |
| `emily.clarke@acme.test` | People manager who is also an employee |
| `lukas.weber@acme.test` | Employee (Germany) |
| `sofia.marin@acme.test` | Contractor (Spain) |
| `ops@waypoint.test` | Waypoint operations — records client payments, issues credit notes, sets billing FX rates; operations console |

## Test it

```powershell
dotnet build Waypoint.slnx    # warnings are errors
dotnet test Waypoint.slnx     # unit, architecture and integration tests (integration needs PostgreSQL)
```

Integration tests boot the real application against a throwaway database created for the run.
Point them at another server with `WAYPOINT_TEST_PG` (an Npgsql connection string without `Database`).

## Deploy it

```bash
docker compose up --build     # PostgreSQL + one-off migrate/seed job + web app on http://localhost:8080
```

Configuration is environment variables (`Section__Key`). The ones that matter in production:

| Setting | Purpose |
|---|---|
| `ConnectionStrings__Default` | PostgreSQL connection string |
| `App__BaseUrl` | Public origin, used in emails and webhook payloads |
| `Email__SmtpHost`, `Email__SmtpPort`, `Email__SmtpUser`, `Email__SmtpPassword`, `Email__From` | Outgoing mail (logged instead when unset) |
| `Storage__RootPath` | Where uploaded files are stored (mount a volume) |
| `DataProtection__KeysPath` | Shared folder for cookie-encryption keys; required for more than one instance or sign-ins that survive restarts |
| `Database__MigrateOnStartup` | Leave `false` in production; run `dotnet Waypoint.Web.dll migrate` as a release step |

Run behind a TLS-terminating reverse proxy that sets `X-Forwarded-For` / `X-Forwarded-Proto`.
Health probes: `/health/live` and `/health/ready`. Session cookies are `Secure` outside Development.
See the journal, chapter 92, for the production checklist.

## Repository map

```
src/Waypoint.Domain          entities, value objects, state machines, calculators (no dependencies)
src/Waypoint.Application     use cases, DTOs, ports between modules
src/Waypoint.Infrastructure  EF Core + PostgreSQL, outbox, file storage, adapters
src/Waypoint.Web             Blazor pages, JSON API, authentication, middleware
tests/                       unit · architecture fitness functions · integration
docs/journal                 the engineering journal — start at README.md
docs/briefs                  the briefs the three module agents were given
CLAUDE.md                    working agreement: conventions, commands, known traps
```