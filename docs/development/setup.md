# Windows developer setup

## Obtain the approved checkout

After the company has approved the private GitHub destination, clone it into your preferred directory and open PowerShell there. Never clone or push company material to an unapproved account.

## Tooling

Install Visual Studio 2022 **17.12 or later**, ASP.NET and web development workload, .NET SDK **9.0.312** (or newer 9.0.3xx patch), Docker Desktop (WSL 2/Linux engine) and Git. GitHub CLI is optional. See the official installer links in README.

Verify dotnet --list-sdks, docker version, docker compose version and git --version. Start Docker Desktop and wait for the engine. Review existing containers/listeners before using ports 5433, 7001, 7002. Do not remove existing resources to resolve a conflict.

.NET 9 reached end of support November 10, 2026. It is retained for the specified academic target; upgrade to a supported LTS before production.

## Configure

From the checkout root:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts/Initialize-Development.ps1
dotnet dev-certs https --trust
dotnet dev-certs https --check --trust
docker compose config --quiet
docker compose up -d --wait
docker compose ps
dotnet restore --configfile NuGet.Config
dotnet tool restore --configfile NuGet.Config
$env:ASPNETCORE_ENVIRONMENT = 'Development'
dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet ef migrations has-pending-model-changes --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet build --no-restore
dotnet test --no-restore --logger trx
```

Initialize-Development creates a strong .env password without overwriting an existing .env and sets API User Secrets without printing credentials. The reverification session populated the normal developer User Secrets store. Run this script for each new account/checkout. Do not set APPDATA globally.

If .env already exists, ensure its database name/user are identifiers, its password is at least 32 Base64 characters, and its host port is free. Changing credentials after the volume initializes requires a coordinated PostgreSQL role change. The script preserves the file but updates the API secret to match it.

The checked-in initial migration was applied and verified on 2026-11-14. Do not skip model-drift verification. Expected post-migration tables: SystemRecords and __EFMigrationsHistory.

User Secrets are not encrypted credential vaults. Deployment uses environment/hosting secret management. MVC needs only Api__BaseUrl and timeout; never copy PostgreSQL secrets into Web.

## Debug with Visual Studio

Open SecurityPolicyIntelligence.sln. Solution Properties → Common Properties → Startup Project → Multiple startup projects. Set API and Web to Start, other projects None. Choose each host's https launch profile. Start PostgreSQL first; F5 then starts the two hosts.

MVC: https://localhost:7001. API: https://localhost:7002. Development documentation: /openapi/v1.json. Liveness /health/live is independent of PostgreSQL; /health/ready checks its connection.

There are no business endpoints or sign-in screens. The homepage is the foundation status view. A healthy database does not itself prove the migration is current; verify migration history explicitly.

## Test isolation

Unit tests need restored NuGet packages. HTTP integration tests use in-process TestServer hosts and fake only the readiness abstraction; MVC-to-API tests send actual HTTP pipeline requests between the two hosts. These tests need no database.

The Category=Database test creates a randomly named PostgreSQL container with a dynamically assigned localhost port, no development connection string and no development volume. It applies the migration, checks model drift/history, persists a fictional record, restarts PostgreSQL, reads it back and verifies API readiness. Only its owned container is removed. Docker-unavailable discovery reports a skip; image/start failures otherwise fail the test.

A runner with blocked NuGet access cannot execute xUnit at all. A command returning no test output is not proof tests passed.

## Troubleshooting and acceptance

Use README's troubleshooting table. Do not disable TLS verification, expose the database publicly, remove volumes or retarget to another .NET major to hide errors.

Before accepting Phase 1:
- Restore/build the whole solution and run both test projects, including Docker tests.
- Confirm PostgreSQL health, migration history, SystemRecords and persistence across restart.
- Run both HTTPS hosts and verify the homepage displays Connected and Ready.
- Check API-down and database-down behavior without touching unrelated containers.
- Confirm production hides OpenAPI and exception details.
- Confirm .env, secrets, build output and private documents are ignored.
- Inspect staged files and commit before any approved private push.

See verification.md for the actual results from the implementation session.
