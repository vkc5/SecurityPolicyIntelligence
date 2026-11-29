# First administrator setup

There are no default accounts or passwords. Create the first administrator once with the bootstrap command.

## Command to run

PostgreSQL running and migrations applied (see README). From the repository root, in **your own** PowerShell window:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Bootstrap-Administrator.ps1 -Email you@company.example -FirstName Your -LastName Name
```

You are prompted twice for the password (hidden). Policy: at least 12 characters with uppercase, lowercase, a number,
a symbol and at least 4 different characters. Stop the API in Visual Studio first (the script builds it), or add
`-SkipBuild`. Check the configuration without creating anything:

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Bootstrap-Administrator.ps1 -CheckOnly
```

Then sign in at <https://localhost:7001/Account/Login>. Afterwards open **My profile** and send yourself a verification
email once Gmail is configured.

## What the script does

1. Verifies the repository, `src\SecurityPolicy.Api\SecurityPolicy.Api.csproj` and its `UserSecretsId`
   (`securitypolicy-api-development`); confirms `ConnectionStrings:Database` exists in the API User Secrets.
2. Removes leftover `Bootstrap:Email` / `Bootstrap:Password` keys from the earlier implementation (only those keys).
3. Builds the API and runs `dotnet SecurityPolicy.Api.dll bootstrap-admin --check-only` with
   `ASPNETCORE_ENVIRONMENT=Development` and `DOTNET_ENVIRONMENT=Development` set **for that child process only**. The
   command prints the environment, content root, UserSecretsId, whether the User Secrets source is registered and the
   file found, whether the connection string is present, database reachability and pending migrations.
4. Prompts for the password, checks the policy locally, then runs
   `bootstrap-admin --email … --first-name … --last-name … --password-stdin` and writes the password to its standard
   input as UTF-8. The password is never a command-line argument, never stored in User Secrets or on disk, and never
   printed or logged.
5. The command creates the account (active, Administrator role, email not yet verified) in a transaction, writes the
   audit record `auth.administrator.bootstrapped`, then **verifies** with a fresh database context that an active
   administrator with that email exists.

### Safety rules

- Re-running with the same email changes nothing ("NO CHANGE") and **never resets the password**.
- If any administrator already exists, a different email is rejected (invite further administrators in the app).
- An existing non-administrator account is never promoted.
- Unapplied migrations or an unreachable database stop the command before a password is requested.

Exit codes: 0 created/already present, 2 invalid input, 3 configuration or database not ready, 4 rejected by the
rules, 5 created but not verified.

## The earlier failure and how it is prevented

The previous implementation saved `Bootstrap:Email`/`Bootstrap:Password` to User Secrets but the API did not read
them. User Secrets are only added to configuration when the host environment is **Development**; a command started
without `ASPNETCORE_ENVIRONMENT`/`DOTNET_ENVIRONMENT` runs as Production and silently ignores them. Now:
- credentials are not stored in configuration at all (stdin instead);
- the script sets the environment explicitly for the child process and verifies the project and UserSecretsId;
- the command reports `User Secrets source: NOT registered (environment is not Development)` and exits with an
  explanation if the connection string is missing;
- the PowerShell 5.1 stdin BOM problem is handled (BOM-less console input encoding for the child, and the API strips a
  leading BOM).

Verified on 2026-11-29: real Development configuration (`-CheckOnly`), the Production failure mode (exit 3 with the
explanation above), and the full script against a disposable PostgreSQL container — create, idempotent re-run with a
different password, second-administrator rejection and weak-password rejection. Automated tests in
`tests/SecurityPolicy.IntegrationTests/Phase2/BootstrapTests.cs` cover the same paths.

## Non-interactive use

`-Password (Read-Host -AsSecureString)` accepts a SecureString (never plain text). For containers/servers, run
`SecurityPolicy.Api bootstrap-admin --email … --password-stdin` with `ConnectionStrings__Database` supplied by the
environment, or provide `Bootstrap:Email`/`Bootstrap:Password` through a secret manager for a one-off run and remove
them immediately.
