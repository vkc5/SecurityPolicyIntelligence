# AI-Powered Security Policy Intelligence and Knowledge Management System

VirtuThinko W.L.L. · University internship programming project

A centralized platform intended to help authorized employees find reliable cybersecurity policies, procedures, guidelines and templates. Later phases will introduce permission-aware retrieval and AI answers with verifiable citations and explicit insufficient-evidence responses.

## Current scope and verification status

Phase 1 source foundation: separate MVC and API hosts, six Clean Architecture projects, PostgreSQL Compose configuration, EF Core persistence probe and initial migration, health checks, safe error handling, typed HTTP client, tests and CI configuration.

**Phase 1 local development acceptance passed on 2026-11-14.** All eight projects build with zero warnings/errors; 25 tests pass with no failures/skips. PostgreSQL 17.12 runs healthy in Docker with persistent storage, InitialCreate is applied with no model drift, and MVC/API HTTPS communication and failure recovery pass. See the [verification report](docs/development/verification.md) for evidence and supplementary manual checks.

Authentication, document management, search, RAG and AI integrations are **not implemented**.

## Platform support limitation

The requested target is .NET 9. It reached end of support on **November 10, 2026**. An upgrade to a supported LTS release and a dependency/security review are required before production deployment. The repository intentionally retains net9.0 for the internship requirement.

Sources: [Microsoft .NET lifecycle](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core), [Microsoft end-of-support notice](https://devblogs.microsoft.com/dotnet/dotnet-8-9-end-of-support/).

## Technology stack

| Area | Foundation |
| --- | --- |
| Language / framework | C# / .NET 9 / ASP.NET Core 9 |
| IDE | Visual Studio 2022 17.12+ |
| UI | MVC, Razor, locally served Bootstrap 5, HTML/CSS |
| API | Controller support, ProblemDetails, development OpenAPI JSON |
| Database | Official PostgreSQL 17 Docker image |
| Persistence | EF Core 9.0.14; Npgsql EF provider 9.0.4 |
| HTTP | HttpClientFactory typed client; HTTPS; 5-second default timeout |
| Logging | Built-in structured JSON console logs and request trace IDs |
| Testing | xUnit; WebApplicationFactory; disposable PostgreSQL Docker test |
| Version control | Git; private GitHub destination requires owner approval |

The EF Core provider and EF packages share major version 9. Review current advisories and patch versions before deployment; this is an unsupported runtime baseline, not a production release.

## Architecture and structure

Browser → MVC → typed HttpClient → API → Application abstractions → Infrastructure → PostgreSQL.

MVC has no EF Core, Infrastructure or database reference. Contracts are independent DTOs. Domain has no project dependencies. API is the backend composition root.

```text
SecurityPolicyIntelligence.sln
global.json / Directory.Build.props / NuGet.Config / .editorconfig
docker-compose.yml / .env.example / .gitignore
.config/dotnet-tools.json
.github/workflows/ci.yml
scripts/Initialize-Development.ps1
src/
  SecurityPolicy.Web/           Controllers, ApiClients, ViewModels, Views, wwwroot
  SecurityPolicy.Api/           Extensions (health), Middleware, Program.cs
  SecurityPolicy.Application/   Abstractions, DependencyInjection.cs
  SecurityPolicy.Domain/        Entities/SystemRecord.cs
  SecurityPolicy.Infrastructure/
    Persistence/               DbContext, Configurations, Migrations
    Services/                  DatabaseReadiness
    DependencyInjection.cs
  SecurityPolicy.Contracts/     Responses/HealthResponse.cs
tests/
  SecurityPolicy.UnitTests/
  SecurityPolicy.IntegrationTests/
docs/
  architecture/architecture.md
  development/setup.md
  development/verification.md
  security/security-design.md
```

Planned folders without source files are omitted. No empty placeholder business classes or business tables are included.

## Prerequisites and installation

On Windows, install:

1. Visual Studio 2022 17.12 or later with the **ASP.NET and web development** workload. The inspected installation is 17.14.28.
2. [.NET 9 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/9.0), SDK 9.0.312 or a newer patch in the 9.0.3xx feature band, matching global.json. Do not silently retarget the projects.
3. [Docker Desktop](https://docs.docker.com/desktop/setup/install/windows-install/) with its required virtualization/WSL 2 prerequisites. Start Desktop and use Linux containers.
4. [Git for Windows](https://git-scm.com/downloads/win).
5. Optional [GitHub CLI](https://cli.github.com/) for the approved private remote.

Verify from PowerShell:

```powershell
dotnet --info
dotnet --list-sdks
git --version
docker version
docker compose version
docker ps -a
gh --version
gh auth status
netstat -ano -p tcp
```

Check ports 7001, 7002 and 5433 before starting. No listeners were found on 5432, 5433, 7001 or 7002 during inspection. If there is a conflict, update the relevant launch profile, MVC development API URL, or .env port and regenerate User Secrets.

## Local configuration and secrets

Run from the repository root in your own PowerShell session:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts/Initialize-Development.ps1
dotnet dev-certs https --trust
dotnet dev-certs https --check --trust
```

The script creates .env **only if absent**, using a cryptographically random 48-byte password; it reads an existing file without rotating credentials. It writes ConnectionStrings:Database to API User Secrets using standard input, so the password is not a command-line argument. It never prints the connection string. It does not change the machine execution policy.

The reverification session populated the normal developer User Secrets store. Run the setup script on each new account or checkout. User Secrets are development-only plaintext storage; protect your Windows account and repository directory.

| Setting | Location | Purpose |
| --- | --- | --- |
| POSTGRES_DB | local .env | securitypolicy_db |
| POSTGRES_USER | local .env | securitypolicy_user |
| POSTGRES_PASSWORD | local .env | unique generated password |
| POSTGRES_PORT | local .env | 5433 by default |
| ConnectionStrings:Database | API User Secrets | backend database connection only |
| Api:BaseUrl | Web appsettings.Development.json | https://localhost:7002 |
| Api:TimeoutSeconds | Web appsettings.json | 5 seconds; validated range 1–30 |
| AllowedHosts | both hosts | localhost;127.0.0.1 for local use |

No connection string is committed. MVC receives no database credentials. ASP.NET does not automatically load Compose .env files. Production should supply API ConnectionStrings__Database, Web Api__BaseUrl and AllowedHosts through the hosting environment/secret manager. Use production certificates, verified database TLS, a least-privilege database account and approved network restrictions. The Compose user is a **local development** role, not a production role.

## PostgreSQL and migrations

```powershell
docker compose config --quiet
docker compose up -d --wait
docker compose ps
docker compose exec -T postgres sh -c 'pg_isready -U "$POSTGRES_USER" -d "$POSTGRES_DB"'
dotnet restore --configfile NuGet.Config
dotnet tool restore --configfile NuGet.Config
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet ef migrations list --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet ef migrations has-pending-model-changes --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
docker compose exec -T postgres sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -c "\dt"'
```

Expected tables after successful migration: **SystemRecords** and **__EFMigrationsHistory**. InitialCreate is source-authored with its designer and snapshot; it was applied and tooling confirmed no model drift on 2026-11-14. No migration runs automatically at application startup.

SystemRecord is a temporary probe with UUID Id, required trimmed Name (max 200, database nonblank constraint) and UTC CreatedAtUtc. It is not a document entity. Replace/remove it through a reviewed migration when the real business schema is introduced.

To add a future migration, use the same Infrastructure project and API startup-project flags with `dotnet ef migrations add <Name> --output-dir Persistence/Migrations`. Review generated SQL before applying changes.

## Running in Visual Studio 2022

Open **SecurityPolicyIntelligence.sln**. Right-click the solution → **Properties** → **Common Properties → Startup Project** → **Multiple startup projects**. Set **SecurityPolicy.Api** and **SecurityPolicy.Web** to **Start**; all class libraries and test projects to **None**. Choose the **https** profile for each host. Save the local Visual Studio settings; they are user-specific and ignored.

Start Docker/PostgreSQL first, apply the migration, then press F5.

Alternatively, run in two terminals:

```powershell
dotnet run --project src/SecurityPolicy.Api --launch-profile https
dotnet run --project src/SecurityPolicy.Web --launch-profile https
```

| Endpoint | Purpose |
| --- | --- |
| https://localhost:7001 | MVC status homepage |
| https://localhost:7002/health/live | API process availability; 200 healthy |
| https://localhost:7002/health/ready | PostgreSQL connectivity; 200 or 503 |
| https://localhost:7002/openapi/v1.json | Development OpenAPI document |

There are no business API routes yet; future controllers should use /api/v1/. OpenAPI JSON is sufficient for this phase; no Swagger UI dependency is added. Health endpoints are mapped by ASP.NET health-check middleware. Readiness verifies connectivity, not migration/schema currency; apply migrations explicitly. The browser never performs the status API request: MVC does.

## Automated checks

```powershell
dotnet restore --configfile NuGet.Config
dotnet build --no-restore
dotnet test --no-restore --logger trx
# Only unit + HTTP pipeline integration tests, without Docker:
dotnet test --no-restore --filter "Category!=Database"
# Only the isolated PostgreSQL test:
dotnet test tests/SecurityPolicy.IntegrationTests --no-restore --filter "Category=Database"
dotnet format whitespace --verify-no-changes --no-restore
git diff --check
```

Unit tests cover entity constraints/UTC and typed HTTP behavior/configuration. HTTP integration tests cover liveness/readiness, validation, safe ProblemDetails, development-only OpenAPI, real MVC→API TestServer communication and friendly failure rendering.

The database test uses a random, loopback-only disposable PostgreSQL 17 container, generated credentials and a dynamic port. It checks model drift, applies migration, checks history, saves/reads a probe after restart, and verifies the API against the real database. It removes **only its own** container; it never uses the development connection string. Docker-unavailable discovery produces an explicit skip. When Docker exists but image pull/start fails, the test fails. NuGet restore failure prevents all xUnit execution, including skip reporting.

CI has build, HTTP/unit tests and a separate isolated PostgreSQL test on Ubuntu 24.04 with the pinned SDK. The workflow is source configuration; it has not run on GitHub. No deployment or credentials are configured.

## Docker management and persistence check

```powershell
docker compose ps
docker compose logs --tail 50 postgres
docker compose stop
docker compose start
docker compose restart postgres
docker compose exec -T postgres sh -c 'psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -c "\dt"'
```

The named volume retains data across restarts and normal container recreation. Verify the migration-history row and probe data before and after restart once Docker is available. Never remove volumes for routine troubleshooting. Changing POSTGRES_PASSWORD in .env does not rotate the password inside an initialized PostgreSQL volume; coordinate an explicit credential change.

## Troubleshooting

- **NU1301 / forbidden socket:** enable permitted HTTPS access to api.nuget.org and the NuGet package CDN in the terminal environment, then rerun restore. Do not switch providers or disable TLS validation.
- **NuGet.Config access denied:** use the repository config. A restricted session may additionally need process-local APPDATA/NUGET_PACKAGES paths under ignored .local; do not change your normal user profile globally.
- **Docker command missing:** install Docker Desktop, reopen the terminal and check PATH. **Engine unavailable:** start Desktop, wait for the Linux engine, run docker version.
- **Missing database configuration:** rerun Initialize-Development.ps1 in your own Windows account. API intentionally fails early with a safe configuration message.
- **Untrusted HTTPS:** run dotnet dev-certs https --trust and approve the Windows trust prompt. Never disable HttpClient certificate validation.
- **API unavailable on homepage:** start the API and check its HTTPS certificate/BaseUrl. **Not ready:** check PostgreSQL container health, port and API User Secrets.
- **Port conflict:** inspect listeners; choose a free port and update configuration consistently. Do not stop unrelated processes.
- **Git dubious ownership in a sandbox:** use a command-scoped safe.directory for this exact trusted checkout. Do not globally trust every directory.
- **Ephemeral data protection warning in a sandbox:** the restricted profile cannot persist keys. Configure durable encrypted keys before introducing authenticated sessions; do not use ephemeral keys in production.
- **OpenAPI 404 in production:** expected. Documentation is development-only.
- **PowerShell scripts disabled:** the documented process-specific RemoteSigned invocation works for locally created scripts without weakening machine policy. Follow organization policy if it prohibits this.

## Security and roadmap

HTTPS launch profiles, production HSTS, validation, safe API exceptions, minimal health JSON, no permissive CORS, request traces and CSP/security headers are configured. Secrets and build output are Git-ignored. There are no real company documents in this repository. Only fictional or properly sanitized development documents are permitted without explicit mentor approval.

Next phase: settle the real database schema and ASP.NET Core Identity, roles, cookie/BFF and API authentication, backend document authorization, categories/metadata and private document storage. Follow with controlled extraction/indexing, permission-filtered search, grounded RAG/citations, insufficient-evidence behavior and evaluations. Do not expose future business endpoints before authentication and authorization are in place.

Read [architecture](docs/architecture/architecture.md), [Windows setup](docs/development/setup.md) and [security design](docs/security/security-design.md).

## Private GitHub repository

Local main is ready for the initial foundation commit after verified build/test/database checks. No remote is configured or pushed. Inspect and commit locally before configuring an explicitly approved remote:

```powershell
git status --short --ignored
git add .
git diff --cached --stat
git diff --cached --check
git diff --cached
git commit -m "chore: initialize .NET 9 clean architecture foundation"
```

Ensure .env, User Secrets, private documents and build outputs are absent from the staged files. Before any remote operation, confirm **owner/account or organization**, **SecurityPolicyIntelligence**, **private visibility**, and **company permission for that destination**.

Once confirmed and GitHub CLI is installed/authenticated, run (replace OWNER only with the approved destination):

```powershell
gh auth login
gh auth status
gh repo create OWNER/SecurityPolicyIntelligence --private --source . --remote origin
git remote -v
git push -u origin main
```

For an existing approved repository, inspect its history first; add the remote only if appropriate. Do not force-push or overwrite remote history.
