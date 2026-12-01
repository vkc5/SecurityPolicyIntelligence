# Windows developer setup

## Tooling

Visual Studio 2022 **17.12+** (ASP.NET and web development workload), .NET SDK **9.0.312** (or newer 9.0.3xx patch),
Docker Desktop (WSL 2 / Linux engine), Git. .NET 9 is out of support since 2026-11-10; it is retained for this
environment and must be upgraded before production.

Verify `dotnet --list-sdks`, `docker version`, `docker compose version`. Docker Desktop installs per user and adds
itself to the **user** PATH: restart Visual Studio/terminals after installing it, otherwise `docker` is not found by
processes started earlier (the cause of the previously skipped PostgreSQL test — the tests now also look in the
Docker Desktop install folder).

## Configure

From the checkout root, in your own PowerShell window:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-Development.ps1
dotnet dev-certs https --trust
docker compose up -d --wait
dotnet restore --configfile NuGet.Config
dotnet tool restore --configfile NuGet.Config
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet ef migrations has-pending-model-changes --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet build --no-restore
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Bootstrap-Administrator.ps1 -Email you@company.example
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Configure-Gmail.ps1 -GmailAddress you@gmail.com
```

`Initialize-Development.ps1`:
- creates `.env` with a random 48-byte password only if `.env` is absent **and** the PostgreSQL volume does not yet
  exist; if the volume exists it stops (a new password would not match) and tells you to use
  `-RestoreEnvFromUserSecrets`, which rebuilds `.env` from the API connection string;
- supports `POSTGRES_APP_DB` (application database, default `POSTGRES_DB`) and creates it inside the running
  container when missing (never drops anything);
- writes `ConnectionStrings:Database` to API User Secrets without printing it.

**This machine (2026-11-29):** `.env` was missing while the volume existed, and the API User Secrets connection string
was repointed to `securitypolicy_app_db`. Run `Initialize-Development.ps1 -RestoreEnvFromUserSecrets` once so
`docker compose` commands work again; it writes `POSTGRES_APP_DB=securitypolicy_app_db`. A copy of the previous
secrets file is at `%APPDATA%\Microsoft\UserSecrets\securitypolicy-api-development\secrets.json.bak-before-phase2`
(it contains secrets; delete it when no longer needed).

User Secrets and `.env` are plaintext development storage. MVC needs only `Api:BaseUrl` and timeouts; never copy
database or SMTP secrets into the Web project.

## Debug with Visual Studio

Solution Properties → Common Properties → Startup Project → Multiple startup projects: SecurityPolicy.Api and
SecurityPolicy.Web = Start (profile `https`). Start PostgreSQL first. MVC https://localhost:7001, API
https://localhost:7002. The bootstrap script builds the API: stop debugging before running it (or use `-SkipBuild`).

## Tests

Unit tests and in-memory HTTP tests need no database. `Category=Database` tests (Phase 1 persistence test and all
Phase 2 API/MVC flows) start one disposable PostgreSQL container, create a fresh database per test and remove the
container afterwards. Set `SPI_REQUIRE_DOCKER=true` to make an unavailable Docker engine fail instead of skip.
A run that prints no test results is not a pass.

## Manual acceptance checklist

See [phase-2-verification.md §M](phase-2-verification.md) and, for document processing, [phase-3-verification.md §M](phase-3-verification.md).
