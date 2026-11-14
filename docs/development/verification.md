# Phase 1 reverification report — 2026-11-14

This report supersedes the previous restricted-session results. All results below come from actual commands and tests.

## A. Environment status

| Component | Verified version and result |
| --- | --- |
| Visual Studio Community 2022 | vswhere: 17.14.37027.9 (17.14.28); VS MSBuild executes: 17.14.40.60911 |
| .NET | SDK 9.0.312; ASP.NET/Core runtime 9.0.14; all eight projects build |
| PowerShell | Windows PowerShell 5.1.26100.9711; setup script executes |
| Docker Desktop / Engine | Desktop 4.93.0; Linux Engine/client 29.8.1; desktop-linux context |
| Compose | v5.5.1; config validation and startup succeed |
| Git | 2.54.0.windows.1 |
| NuGet | nuget.org enabled; index HTTPS 200; solution restore succeeds |
| HTTPS certificate | Trusted localhost certificate; expires 2026-12-22; real HTTPS requests validate |
| EF tooling | Local dotnet-ef 9.0.14 restored and operational |

Docker lives under LocalAppData/Programs/DockerDesktop. The restricted shell had an older PATH and denied profile access. Approved normal-environment execution resolved Docker discovery and NuGet access. No certificate validation or security check was disabled. Initialize-Development.ps1 validated and preserved the existing .env and populated the developer's normal API User Secrets store without printing credentials.

## B. Docker and PostgreSQL status

- Official postgres:17 pulled; server reports PostgreSQL 17.12 (Debian 17.12-1.pgdg13+1).
- Image digest: postgres@sha256:846a7ddaa67a4b354ae1d21087b683901aa6113a4ed626d3787cfbf6c85e3e07.
- Container securitypolicy-postgres is running and healthy.
- Host binding: 127.0.0.1:5433 to container 5432; no public PostgreSQL publication.
- Database securitypolicy_db and role securitypolicy_user confirmed by current_database()/current_user.
- Volume securitypolicy_postgres_data mounted read/write at /var/lib/postgresql/data.
- pg_isready accepts connections; EF and API readiness verify authenticated TCP connectivity.
- Migration history survived a normal Compose stop/start. The isolated test also persisted and retrieved a fictional SystemRecord after restart.
- Initial ports were free. The unrelated stopped mysql container was preserved. No volumes were deleted or existing data overwritten.
- Logs show successful initialization and clean restart. EF logged one missing-history-table query before first migration created that table; the migration succeeded and history now exists. No unresolved startup failure remains.

## C. Solution architecture

| Project | Direct project references |
| --- | --- |
| Domain | None |
| Application | Domain |
| Infrastructure | Application, Domain |
| Contracts | None |
| Api | Application, Infrastructure, Contracts |
| Web | Contracts |

All six production projects retain their existing responsibilities; both test projects remain separate. References are acyclic. API is the composition root. Infrastructure owns EF, Npgsql, configurations, migrations and scoped persistence. Application defines readiness abstraction. MVC uses the typed HttpClient and has no database/Infrastructure reference or credentials. No authentication, document management, search or RAG implementation was introduced.

## D. Build results

Solution restore succeeds. Final solution build with --no-restore: all six production and both test projects succeed, **0 warnings, 0 errors**. EF Core/design/tooling are 9.0.14; Npgsql EF provider 9.0.4 shares compatible major version 9. No missing/circular references. Earlier NU1301 restrictions are resolved through approved execution outside the sandbox.

## E. Database and EF Core results

Ran EF with Infrastructure as migration project, API as startup project and Development environment. Reviewed the source-authored InitialCreate Up/Down, designer, snapshot, entity, fluent configuration and DI. Commands database update, migrations list and migrations has-pending-model-changes succeeded. **No pending model changes**.

Applied history: 20261114000100_InitialCreate, ProductVersion 9.0.14. SQL inspection confirms public.SystemRecords and __EFMigrationsHistory. SystemRecords has Id uuid NOT NULL primary key, Name varchar(200) NOT NULL, CreatedAtUtc timestamptz NOT NULL, and CK_SystemRecords_Name_NotBlank enforcing length(btrim(Name)) > 0. No migration reset or database recreation. Migrations remain explicit, never automatic at startup.

## F. MVC and API results

| Check | Actual evidence |
| --- | --- |
| MVC | https://localhost:7001 returns 200 |
| Static files | /css/site.css returns 200 |
| API | https://localhost:7002 starts without startup exceptions |
| Liveness | /health/live returns 200 and healthy JSON |
| Readiness | /health/ready returns 200 and healthy JSON through PostgreSQL |
| Typed HttpClient | Real HTTPS homepage shows Connected and Ready |
| Development OpenAPI | /openapi/v1.json returns 200 |
| HTTPS validation | Invoke-WebRequest succeeds without trust bypass |
| Database down | Readiness 503, liveness 200, MVC Connected / Not ready |
| API down | MVC 200, Unavailable / Not checked with friendly text |
| Recovery | Database/API restarted; final readiness 200 |

Both applications and project PostgreSQL were left running. Integration tests also verify production OpenAPI absence, validation ProblemDetails, generic exception responses and MVC-to-API HTTP pipelines.

## G. Security review

Source/runtime checks confirm localhost database publication, random local credentials, API User Secrets, normal HTTPS trust, client origin/timeout validation, no unnecessary CORS, generic health JSON and ProblemDetails with trace IDs. JSON console logging is configured; EF sensitive-data logging is disabled; raw exception middleware logging is suppressed. MVC responses include CSP, nosniff, referrer policy and no-store. HSTS is configured outside Development; MVC registers automatic antiforgery validation.

Git excludes .env, .local, secrets filenames, keys, build output, backups and test artifacts. Synthetic test-only credentials are isolated fixtures, not real development credentials. No company documents were found among repository candidates. No credentials were printed.

Remaining production risks: .NET 9 ended support November 10, 2026 (https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core). Requested net9.0 was preserved; installed runtime is 9.0.14. Production requires supported runtime/dependency review, least-privilege database roles, verified database TLS and durable protected keys. The Compose role is a development initialization superuser. This is development acceptance, not production approval.

## H. Automated test results

Final command: dotnet test SecurityPolicyIntelligence.sln --logger 'trx;LogFilePrefix=phase1-verified'.

| Suite | Passed | Failed | Skipped | Total |
| --- | ---: | ---: | ---: | ---: |
| Unit | 14 | 0 | 0 | 14 |
| Integration: API/MVC/database | 11 | 0 | 0 | 11 |
| Total | **25** | **0** | **0** | **25** |

TRX evidence: each test project's ignored TestResults/phase1-verified_net9.0_20261114*.trx. First runs exposed invalid record property validation metadata and Docker restart changing the dynamically assigned host port. Fixed validation on the record parameter, cleared stale connection pools, refreshed the port after restart and rebuilt DbContext options. Final full suite passed. Added recursive TestResults exclusion.

Database tests use a randomly named disposable container, random credentials and dynamic loopback port, never development credentials/volume. They apply migrations, check drift/history, persist a fictional record, restart, retrieve it and test API readiness. Cleanup removes only the owned container, never Docker volumes. Final inspection found no remaining test container.

## I. Git status

Branch main; no stale lock or active Git process found during inspection. Approved normal-environment execution resolves prior index permission restrictions. Initial commit is prepared: 111 files staged and reviewed, no local database password or sensitive/generated file included, and staged whitespace checks pass. No commit has been created; the staged initial foundation is ready to commit. No remote is configured, no GitHub repository created and nothing pushed.

## J. Remaining issues and manual checks

No unresolved development build/runtime/test failure. Interactive Visual Studio load/F5 and responsive browser visual review were not exercised; installed IDE build tooling and real command-line HTTPS launches were verified. GitHub CI awaits an approved remote. Renew the localhost certificate before 2026-12-22. Production prerequisites above remain outside Phase 1 implementation scope.

## K. Final Phase 1 checklist

| Criterion | Result | Evidence |
| --- | --- | --- |
| Existing six-project architecture and two test projects | PASS | Reference review and eight build outputs |
| VS/.NET/PowerShell/Git operational | PASS | vswhere, VS MSBuild, dotnet info, setup, Git checks |
| Docker Engine/Compose | PASS | version/info/config/up/ps |
| Official PostgreSQL 17 healthy | PASS | Pull digest, SQL version, health and pg_isready |
| Valid local configuration; secrets protected from Git | PASS | Setup validation and ignore checks |
| Local-only database access | PASS | 127.0.0.1:5433 binding |
| Database/user and authenticated connectivity | PASS | SQL identity, EF and readiness |
| Persistent volume and restart persistence | PASS | Mount inspection, history and isolated record survive |
| Full restore/build | PASS | Eight projects, zero warnings/errors |
| Migration/schema/model consistency | PASS | History/schema inspection and no pending model changes |
| MVC/API HTTPS/static files | PASS | Real HTTPS 200 responses |
| Health endpoints and MVC typed client | PASS | Healthy JSON, Connected/Ready |
| Failure handling and recovery | PASS | Real database/API outages and integration tests |
| Security controls and Phase 1 scope | PASS | Source review, headers, safe error tests |
| Full isolated automated tests | PASS | 25 passed, zero failed/skipped |
| Git exclusions/write access/initial commit preparation | PASS | Staged-file review and final Git outcome |
| Documentation current | PASS | README/setup/architecture/security/report updated |
| Interactive Visual Studio F5 | NOT TESTED | Manual IDE interaction remains |
| Browser responsive visual review | NOT TESTED | HTTP content/assets verified only |
| GitHub CI run | NOT TESTED | No remote; publication awaits destination approval |

No mandatory foundation criterion is FAIL or BLOCKED. Supplementary manual/remote checks are explicitly NOT TESTED.

## L. Overall Phase 1 verdict

**PHASE 1 COMPLETE** for the requested local development foundation. Mandatory database, build, migration, HTTPS communication, failure handling and automated-test checks passed. Production deployment and remote publication are not authorized by this verdict.
