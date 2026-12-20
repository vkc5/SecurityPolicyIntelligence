# AI-Powered Security Policy Intelligence and Knowledge Management System

VirtuThinko W.L.L. · University internship programming project

A centralized platform for VirtuThinko's security policies, procedures, guidelines and internal knowledge documents.
Phase 3 turns uploaded PDF/DOCX versions into normalized, citation-ready chunks. Phase 4 answers employees' questions
with a local AI model, using only documents they may read, with verifiable citations.

## Status

| Phase | Scope | State |
| --- | --- | --- |
| 1 | Solution foundation, PostgreSQL, health checks, MVC↔API, CI | Complete (2026-11-14) |
| 2 | Identity and sessions, administrator bootstrap, Gmail SMTP, invitations, password reset, email verification, roles and user management, documents (categories, private storage, versions, permissions, downloads, archival), dashboards, audit logging, VirtuThinko design system | Implemented and verified 2026-11-29 — see [Phase 2 verification](docs/development/phase-2-verification.md) |
| 3 | Document processing: durable PostgreSQL job queue and background worker, PDF (PdfPig) and DOCX (Open XML SDK) extraction, normalization, structure-aware chunking with citation metadata, version-aware generations, retry/recovery/backfill, administrator processing pages | Implemented and verified 2026-11-29 — see [Phase 3 verification](docs/development/phase-3-verification.md); refined 2026-12-01 (pipeline 2.0: PDF titles/levels, page furniture, right-to-left text, Word numbering, table headers, footnotes, section-aware chunking, multi-section citations) — see [Phase 3 refinement](docs/development/phase-3-refinement.md); pipeline 2.1 — see [production readiness](docs/development/phase-3-production-readiness.md), [benchmark](docs/development/document-processing-benchmark.md) |
| 4 | Local AI (Ollama: BGE-M3 embeddings, gemma4:e4b generation), pgvector, durable embedding indexing, hybrid retrieval (semantic + full-text + exact identifiers), grounded structured answers with server-validated citations, conversations, AI Assistant and AI administration pages, retrieval evaluation | Implemented 2026-12-01, awaiting owner acceptance — see [Phase 4 handover](docs/development/phase-4-handover.md), [evaluation](docs/development/phase-4-retrieval-evaluation.md), [verification](docs/development/phase-4-verification.md). Live-database migration is an owner step |
| 4 final | Publication identifiers (metadata, search, retrieval, validation), local OCR for scanned PDF pages (Tesseract in a separate worker process), attribution of external publications, pipeline `spi-pipeline-3.0` | Implemented 2026-12-03, rehearsed on a disposable database copy; migration, reprocessing and acceptance are owner steps — see [Phase 4 final handover](docs/development/phase-4-final-handover.md) |
| 5 | Security hardening (request limits, rate limits, headers, local malware-scanning integration — scanner not deployed), optional TOTP MFA, version comparison with optional AI summary, advanced search, notifications, bookmarks, employee and administrator dashboards, administrator AI evaluation and analytics | Implemented 2026-12-04, migration rehearsed (not applied); **not accepted** — see [Phase 5 handover](docs/development/phase-5-handover.md). 5.4, 5.6, 5.13–5.15 deferred |
| 6 | System testing and evaluation: CI failure fixed (evaluation worker start-up), CI workflow updated, full regression, real-model evaluation (retrieval, answers, citations, conversations), security verification, performance and bounded concurrency, fault injection, browser checks; 6 defects fixed | Completed 2026-12-13, **not accepted**; GitHub Actions not yet verified on GitHub (owner push) — see [Phase 6 handover](docs/development/phase-6-handover.md) and [owner acceptance guide](docs/development/phase-6-owner-acceptance-guide.md) |
| Hybrid AI | Administrator-selectable Local / Hybrid mode: DeepSeek (`deepseek-flash`) generates answers from authorized passages while embeddings, retrieval, authorization and citation checks stay local; spending limit, usage dashboard, connection tests, provider labels, per-run evaluation provider with cost confirmation | Implemented 2026-12-20, **not accepted**; migration applied to the development database (backup verified); minimal real DeepSeek smoke test passed (fictional data, 0.002 USD) — see [Hybrid AI handover](docs/development/hybrid-ai-integration-handover.md) |

Real Gmail authentication and delivery are **unverified** until you configure your App Password and confirm a test
email in your inbox.

## Platform support limitation

The project targets **.NET 9**, which reached end of support on **November 10, 2026**. net9.0 is kept deliberately for
the existing Visual Studio 2022 environment and the internship requirement. Migrating to a supported LTS release and
reviewing dependencies is a **production prerequisite**. Sources: [.NET support policy](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core).

## Technology

C# / ASP.NET Core 9 MVC (Razor) and Web API · PostgreSQL 17 (Docker Compose) · EF Core 9.0.14 + Npgsql 9.0.4 ·
ASP.NET Core Identity 9.0.14 · MailKit 4.18.2 (Gmail SMTP, STARTTLS) · PdfPig 0.1.16 (Apache-2.0) · DocumentFormat.OpenXml 3.5.1 (MIT) · xUnit, WebApplicationFactory, disposable
PostgreSQL containers · plain CSS design system (no front-end build). Bootstrap files from Phase 1 remain in
`wwwroot/lib` but are no longer referenced.

## Architecture

```text
Browser ──HTTPS cookie──▶ SecurityPolicy.Web (MVC, Razor, typed API client, server-side session tickets)
                              │ HTTPS + Authorization: Bearer <server-held session token>
                              ▼
                         SecurityPolicy.Api (controllers, session authentication, policies, rate limits, OpenAPI)
                              ▼
            SecurityPolicy.Application (use cases, access policy, email templates, abstractions)
                              ▼
            SecurityPolicy.Infrastructure (EF Core/Identity, PostgreSQL, MailKit, private file storage, audit store)
                              ▼
                         PostgreSQL 17           private document storage (outside wwwroot)
```

| Project | References | Responsibility |
| --- | --- | --- |
| Domain | Microsoft.Extensions.Identity.Stores | Entities and rules: users/roles/sessions, documents, versions, permissions, audit |
| Contracts | — | Request/response DTOs shared by API and MVC |
| Application | Domain, Contracts | Services (auth, accounts, users, documents, categories, dashboard, audit), access policy, email templates, abstractions |
| Infrastructure | Application, Domain, Contracts | DbContext + configurations + migrations, Identity stores, SMTP, diagnostics, storage, email queue |
| Api | Application, Infrastructure, Contracts | Composition root, HTTP endpoints, authentication/authorization, bootstrap and config-check commands |
| Web | Contracts | MVC controllers, views, view models, typed client; **no database access** |

Details: [authentication flow](docs/architecture/authentication-flow.md) · [authorization model](docs/architecture/authorization-model.md) ·
[document processing](docs/architecture/document-processing-pipeline.md) · [job queue](docs/architecture/processing-job-queue.md) · [chunking](docs/architecture/document-chunking.md) ·
[database schema](docs/database/schema.md) · [design system](docs/design/design-system.md) · [architecture](docs/architecture/architecture.md) ·
[security design](docs/security/security-design.md).

## Setup (Windows)

Prerequisites: Visual Studio 2022 17.12+ (ASP.NET workload), .NET SDK 9.0.312 (global.json), Docker Desktop (Linux
containers), Git. Full guide: [docs/development/setup.md](docs/development/setup.md).

```powershell
# 1. Local configuration (.env + API User Secrets). Never prints credentials.
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-Development.ps1
#    If .env is missing but the PostgreSQL volume already exists (the case on the 2026-11-29 machine), restore it
#    from the existing API connection string instead of generating a mismatched password:
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-Development.ps1 -RestoreEnvFromUserSecrets
dotnet dev-certs https --trust

# 2. PostgreSQL and schema
docker compose up -d --wait            # or: docker start securitypolicy-postgres
dotnet restore --configfile NuGet.Config
dotnet tool restore --configfile NuGet.Config
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api

# 3. First administrator (prompts for the password) — see docs/development/administrator-setup.md
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Bootstrap-Administrator.ps1 -Email you@company.example

# 4. Local AI runtime (Ollama in Docker, GPU if available; no API keys) — see docs/development/ai-configuration.md
#    Optional Hybrid AI: set the DeepSeek key in User Secrets yourself — see docs/development/hybrid-ai-integration-handover.md
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-LocalAi.ps1

# 5. Gmail SMTP (prompts for the App Password) — see docs/development/email-configuration.md
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Configure-Gmail.ps1 -GmailAddress you@gmail.com
```

Run both hosts from Visual Studio (Multiple startup projects: SecurityPolicy.Api and SecurityPolicy.Web, profile
`https`) or two terminals:

```powershell
dotnet run --project src/SecurityPolicy.Api --launch-profile https
dotnet run --project src/SecurityPolicy.Web --launch-profile https
```

| URL | Purpose |
| --- | --- |
| https://localhost:7001 | MVC: landing/status, sign-in, application |
| https://localhost:7002/health/live · /health/ready | API liveness / PostgreSQL readiness |
| https://localhost:7002/openapi/v1.json | OpenAPI document (Development only) |

## Configuration

| Setting | Where | Notes |
| --- | --- | --- |
| `ConnectionStrings:Database` | API User Secrets / env | Application database (`securitypolicy_app_db` on this machine) |
| `App:PublicBaseUrl` | API appsettings.Development.json | MVC HTTPS origin used in emailed links (`https://localhost:7001`); required |
| `Email:*` | API User Secrets / env | Gmail SMTP; optional — missing settings disable sending only |
| `Sessions:AbsoluteLifetimeHours` / `IdleTimeoutMinutes` | API appsettings | 8 / 30 |
| `AccountTokens:InvitationLifetimeHours` / `DefaultLifetimeHours` | API appsettings | 72 / 2 (reset, verification) |
| `Documents:MaxUploadBytes` | API appsettings | 10 MiB |
| `DocumentProcessing:*` | API appsettings | Worker on/off, polling, concurrency, attempts, leases, extraction limits, chunk sizes — see [configuration](docs/development/document-processing-configuration.md) |
| `DocumentStorage:RootPath` | API config | Private storage; default `%LOCALAPPDATA%\SecurityPolicyIntelligence\documents` |
| `DataProtection:KeysPath` | API / Web config | Default `%LOCALAPPDATA%\SecurityPolicyIntelligence\keys\{api,web}`, DPAPI-protected |
| `RateLimiting:*` | API / Web appsettings | Authentication endpoint limits |
| `Api:BaseUrl`, `Api:TimeoutSeconds`, `Api:LongOperationTimeoutSeconds` | Web appsettings | `https://localhost:7002`, 5 s, 90 s |

Secrets, `.env`, uploaded documents and keys are outside the repository or Git-ignored. Configuration examples contain
placeholders only. Check what the API loads (no values printed):
`$env:ASPNETCORE_ENVIRONMENT='Development'; dotnet src\SecurityPolicy.Api\bin\Debug\net9.0\SecurityPolicy.Api.dll check-config`.

## API

All business routes are under `/api/v1`, require a session unless noted, return ProblemDetails with a `code` on errors,
and are listed in the OpenAPI document.

| Area | Routes |
| --- | --- |
| Auth (anonymous where noted) | `POST auth/login`*, `POST auth/logout`, `GET auth/session`, `GET auth/password-policy`*, `POST auth/forgot-password`*, `POST auth/reset-password`*, `POST auth/invitations/validate`*, `POST auth/invitations/accept`*, `POST auth/confirm-email`* |
| Profile | `GET/PUT profile`, `POST profile/change-password`, `POST profile/email-verification` |
| Users (admin) | `GET users`, `GET users/lookup`, `GET/PUT users/{id}`, `POST users`, `PUT users/{id}/role`, `POST users/{id}/activate`, `/deactivate`, `/invitation`, `/password-reset`; `GET roles` |
| Categories | `GET categories` (filtered), admin: `GET/PUT categories/{id}`, `POST categories` |
| Documents | `GET documents`, `GET documents/{id}`, `GET documents/{id}/versions`, `GET documents/{id}/availability`, `GET documents/{id}/content`, `GET documents/{id}/versions/{versionId}/content`; admin: `POST documents` (multipart), `PUT documents/{id}`, `POST documents/{id}/versions`, `/archive`, `/restore`, `GET/POST documents/{id}/permissions`, `DELETE documents/{id}/permissions/{permissionId}` |
| Dashboards | `GET dashboard/administrator` (admin), `GET dashboard/employee` |
| Processing (admin) | `GET processing/summary`, `GET processing/versions` (search, status, fileType, categoryId, scope, sort, paging), `GET processing/versions/{versionId}`, `/history`, `/preview`, `/blocks`, `/chunks` (`?generation=`), `GET processing/documents/{documentId}`, `GET processing/jobs/{jobId}`, `POST processing/versions/{versionId}/schedule`, `/retry`, `/reprocess`, `POST processing/jobs/{jobId}/cancel`, `GET/POST processing/backfill` |
| Audit (admin) | `GET audit-logs`, `GET audit-logs/actions` |
| Email diagnostics (admin, Development) | `GET/POST email-diagnostics` |
| Phase 5 | `POST auth/login/mfa`*, `profile/mfa/*`, `POST users/{id}/mfa/reset` (admin), `notifications/*`, `bookmarks`, `PUT/DELETE documents/{id}/bookmark`, `GET documents/{id}/compare`, `POST documents/{id}/compare/summary`, `GET search`, `admin/evaluation/*` (admin) — see [Phase 5 features](docs/development/phase-5-features.md). `POST auth/login` returns 202 with a challenge when MFA is on. Requests are limited to 1 MiB except uploads and dataset creation |

## Tests

```powershell
dotnet build --no-restore
dotnet test --no-build                                  # everything (Docker needed for Category=Database)
dotnet test --no-build --filter "Category!=Database"    # unit + in-memory HTTP tests, no Docker
$env:SPI_REQUIRE_DOCKER = 'true'                        # fail instead of skip when Docker is unavailable
dotnet test tests/SecurityPolicy.IntegrationTests --no-build --filter "Category=Database"
```

Database tests start one disposable `pgvector/pgvector:pg17-trixie` container (random name, password and loopback port), create a fresh
database per test, never use the development database, send no real email (capturing fake sender) and remove only
their own container (including its anonymous volume). If Docker is not on the test host's PATH (e.g. a per-user Docker Desktop install with an IDE
started earlier), the CLI is resolved from the Docker Desktop install folder.

## Known limitations and production requirements

See [Phase 2 verification §P](docs/development/phase-2-verification.md), [Phase 3 verification §P](docs/development/phase-3-verification.md) and [AI security](docs/security/ai-security.md). Phase 4: small local models can still answer wrongly (evaluation 93.8 % pass), prompt-injection defences reduce but do not eliminate risk, HNSW recall above 50,000 vectors is unmeasured with real embeddings, no browser verification yet. Phase 3: OCR is detection only;
PDF headings/reading order are heuristic; document parsers run in-process (isolate them in production); token counts
are estimates. In short: supported .NET LTS upgrade;
malware scanning is **not active** (a local ClamAV integration exists but is disabled until the owner approves deploying a scanner — required before accepting real uploads); single-instance in-memory MVC
session store and email queue; email addresses are immutable; localhost email links; MFA is optional (not enforced); Gmail delivery not yet
verified; visual/browser review not yet performed; production secret management, TLS, least-privilege database roles,
backups and monitoring. Only fictional or sanitized documents may be used in development.
