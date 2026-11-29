# Phase 2 verification report — 2026-11-29

Every result below comes from commands and tests actually run on 2026-11-29 on the development machine
(Windows 11, Windows PowerShell 5.1, Docker Desktop engine 29.8.1, .NET SDK 9.0.312, ASP.NET Core runtime 9.0.14).
Baseline commit: `318dc31`. All changes are uncommitted in the working tree of `main`.

## A. Initial assessment

- **Architecture (verified):** six production projects (Domain, Contracts, Application, Infrastructure, Api, Web) and
  two test projects; acyclic references; API is the composition root; MVC talks to the API through a typed
  `HttpClient` and has no database access. Phase 1 contained no authentication or business features.
- **Baseline:** restore and build succeeded (0 warnings, 0 errors); 25/25 tests passed in this shell, including the
  PostgreSQL test; API and MVC started over HTTPS on 7002/7001; `/health/live` and `/health/ready` returned 200;
  the homepage showed "Connected"/"Ready"; `InitialCreate` applied with no pending model changes.
- **Issues found:**
  1. `.env` was **missing** while the Compose container and volume existed (the container kept running from the
     initialized volume). The original `Initialize-Development.ps1` would have generated a new password that does not
     match the volume.
  2. The development database `securitypolicy_db` still contained the **removed earlier Phase 2 schema**
     (`AspNetUsers`, `Categories`, `Documents`, `DocumentVersions`, `DocumentPermissions`, `AuditLogs` …; 1 user,
     2 roles, 23 audit rows) and an orphaned history row `20261114124900_Phase2IdentityAndDocuments` with no source.
     A new migration would have collided with those tables.
  3. API User Secrets contained leftover `Email:*` keys (including `Email:UseStartTls`) and no `Bootstrap:*` keys.
- **Skipped PostgreSQL test investigation:** the test is skipped when `docker info` cannot run. Docker Desktop is a
  per-user install (`%LOCALAPPDATA%\Programs\DockerDesktop\resources\bin`) present only on the **user** PATH; test
  hosts with a machine-only or stale PATH (an IDE opened before the install, restricted shells) cannot start `docker`.
  Fix (test weakened in no way): the tests resolve the CLI from PATH and the Docker Desktop install folders, report
  the precise reason when skipping, and `SPI_REQUIRE_DOCKER=true` turns "unavailable" into a failure (now used in CI).
  The Phase 1 PostgreSQL test ran and passed in every run of this session.

Resolution of issue 2 (non-destructive): a new empty database **`securitypolicy_app_db`** was created in the same
container and only the `Database=` component of the API User Secrets connection string was changed (backup:
`secrets.json.bak-before-phase2` in the User Secrets folder). `securitypolicy_db`, its data and its migration history
were not modified, no volume was deleted and no migration history was edited.

## B. Design reference analysis

See [design-system.md](../design/design-system.md). Website CSS (downloaded with curl): primary `hsl(350 100% 38%)` =
**#C00020**, `--radius .75rem`, pill buttons, Inter/Inter Tight, charcoal/slate neutrals. Performance Portal: explicit
`#C00020` brand with `#8a0017` gradient, charcoal sidebar `#0f1115→#1a1d24`, rounded cards, Badge/StatCard/PageHeader
patterns, split-screen login. CV Portal: same red family, gray neutrals, official logo SVGs. The earlier "red accent /
charcoal sidebar" summary was confirmed; both portals' Tailwind `--primary` is actually blue but unused by their
components. Reference repositories were read only (their working trees show no changes). Not inspected: rendered
appearance of the website (no browser tools) — only its HTML/CSS source.

## C. Architecture

Backend-for-Frontend: API-owned ASP.NET Core Identity; opaque server-side API sessions (random 256-bit token, SHA-256
stored) validated per request against expiry, idle time, revocation, status, lockout and security stamp; MVC cookie
`__Host-spi.session` referencing a server-side ticket that holds the token. Details:
[authentication-flow.md](../architecture/authentication-flow.md), [authorization-model.md](../architecture/authorization-model.md).

## D. Database

Migration `20261129075410_Phase2SecurityFoundation` (additive; `InitialCreate` unchanged). Applied to
`securitypolicy_app_db`: history = `InitialCreate`, `Phase2SecurityFoundation`; roles `Administrator`, `Employee`
seeded; 15 tables present; `dotnet ef migrations has-pending-model-changes` → "No changes". Legacy `securitypolicy_db`
re-checked after the work: 23 audit rows, 1 user, 2 history rows (unchanged). Schema: [schema.md](../database/schema.md).
The isolated test databases additionally verify migrations, constraints and foreign keys on every Database test.

## E. Administrator bootstrap

- `scripts\Bootstrap-Administrator.ps1 -CheckOnly` on the real Development configuration: Environment Development,
  UserSecretsId verified, User Secrets source registered and file found, connection present, database
  `securitypolicy_app_db` reachable, no pending migrations, nothing created.
- Previous failure reproduced: the command without `ASPNETCORE_ENVIRONMENT` runs as Production, reports
  "User Secrets source: NOT registered" and exits 3 with an explanation.
- Full script against a **disposable PostgreSQL container** (environment-variable connection string): run 1 CREATED
  and VERIFIED; run 2 with a different password "NO CHANGE … password was not modified"; run 3 (second email)
  rejected; run 4 (weak password) rejected locally. Database: exactly one active Administrator (email unverified) and
  one `auth.administrator.bootstrapped` audit row. Container removed.
- Automated: `BootstrapTests` (idempotency without password reset, second-admin and promotion refusal, weak password,
  CLI stdin path with CREATED/VERIFIED and no password in output, password-argument refusal, Development vs
  Production User Secrets registration, unmigrated database).
- Your real administrator was **not** created. Command: see §M.

## F. Authentication

Login (generic failures, lockout, inactive accounts), logout revocation, absolute/idle expiry, password change
(revokes all sessions, issues a fresh one), invitation acceptance (single use, tamper/replace/expiry rejection,
email confirmed), password reset (no enumeration, revokes sessions, replay rejected, expiry), email verification,
forged identity headers ignored, rate limiting — all covered by passing integration tests and the runtime checks in §M.

## G. Gmail SMTP

- Implemented: MailKit 4.18.2 (patched for GHSA-9j88-vvj5-vhgr), STARTTLS on 587 with certificate validation,
  classified failures, sanitized logging, honest outcome reporting, resend, queued notifications, branded HTML +
  plain-text templates, administrator diagnostics (config → DNS → TCP → STARTTLS → auth → optional test email).
- Verified without Gmail: missing/invalid configuration, DNS failure (`.invalid`), TCP failure (closed port), server
  without STARTTLS refused **before credentials are sent**, timeout; diagnostics page reports the configuration step
  and skips the rest; invitation with email unconfigured shows "NOT sent".
- `Configure-Gmail.ps1` verified with fictional values against the real store (backup → run → restore,
  byte-identical hash): App Password normalized (spaces removed), connection string preserved, obsolete key removed,
  `check-config` reported COMPLETE (the API reads the written keys); a non-App-Password value was refused.
- **Real Gmail authentication and delivery: NOT VERIFIED** (no credentials provided; no email was sent). The existing
  leftover Gmail keys in User Secrets were not used (`Email:Enabled` is absent, so sending is disabled).

## H–J. User management, documents, frontend

Implemented as specified; see the authorization model and design system. Pages: Login, Forgot/Reset Password,
Accept Invitation, Confirm Email, Access Denied, Error/Status/Service-unavailable, landing; Dashboard (administrator
and employee), My Profile, Change Password, Document Library, Document Details; Admin: Users (list/search/filter/sort/
page), Invite, User Details (activate, deactivate, resend invitation, send reset), Edit User (names, role), Document
Management, Upload, Document Details/Version history/Upload version/Archive/Restore, Edit Document, Permissions,
Categories (+ edit), Audit Logs, Email Diagnostics.

Responsive behaviour is implemented with CSS breakpoints (icon-rail sidebar < 1024 px, stacked grids, scrollable
tables) but was **not visually verified** — no browser automation was available in this session.

## K. Security

See [security-design.md](../security/security-design.md) for controls, remaining risks and production requirements.
Malware scanning is **not** implemented.

## L. Automated tests

Final command: `$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build` (TRX: `TestResults/phase2-final_*.trx`).

| Suite | Passed | Failed | Skipped | Total |
| --- | ---: | ---: | ---: | ---: |
| Unit (14 Phase 1 + 46 Phase 2) | 60 | 0 | 0 | 60 |
| Integration (11 Phase 1 + 63 Phase 2) | 74 | 0 | 0 | 74 |
| **Total** | **134** | **0** | **0** | **134** |

Build: 0 warnings, 0 errors. `dotnet format whitespace --verify-no-changes`: clean. Phase 1 tests are unchanged
except the shared `ApiFactory` fixture, which now supplies the new required `App:PublicBaseUrl` and isolated temp
folders (no assertion changed), and the Docker resolution in `DatabaseTests.cs` infrastructure.

Defects found and fixed by the tests during the session: EF Core circular insert for a new document and its first
version (now two saves in one transaction); `.pdf` file names losing their extension in the sanitizer; validation
summary emitting an inline style blocked by CSP; PowerShell 5.1 stdin BOM breaking `dotnet user-secrets`; script
variable name collisions with SecureString parameters; `File.Replace` null argument.

## M. Runtime verification (real hosts, isolated data)

Both hosts were started with their `https` launch profiles (MVC https://localhost:7001, API https://localhost:7002);
the API used a disposable PostgreSQL container and temporary storage, with a fictional administrator created through
the CLI bootstrap path. **47/47 checks passed:** migrations; CLI bootstrap; `/health/live`; `/health/ready`; OpenAPI
lists Phase 2 routes; anonymous and forged-header API calls → 401; landing shows Connected/Ready; CSP/nosniff/frame
headers; 7 static assets 200; anonymous dashboard → sign-in redirect; wrong password → generic message; sign-in without
antiforgery → 400; sign-in ignores an external return URL; `__Host-` Secure HttpOnly cookie; 11 authenticated pages
render without inline styles/scripts; category creation; PDF upload through the MVC form; details show v1; download
returns identical bytes; file stored as a random `.bin` outside wwwroot and not served statically (404); invitation
with email unconfigured reported honestly; audit log shows login/upload/invitation and never the password; email
diagnostics fail at configuration without contacting Gmail; unknown document → designed 404; sign-out ends the
session and revokes the API session in the database; no error-level log entries; logs never contain the password.
All processes started by the run were stopped and the container removed; PostgreSQL (Compose) kept running.

### Manual steps for you

1. Restore `.env` (once): `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-Development.ps1 -RestoreEnvFromUserSecrets`
2. Create your administrator: `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Bootstrap-Administrator.ps1 -Email <your address> -FirstName <first> -LastName <last>`
3. Configure Gmail: `powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Configure-Gmail.ps1 -GmailAddress <gmail address>` (App Password prompt).
4. Start both hosts (Visual Studio multiple startup, or the two `dotnet run` commands in README).
5. Sign in at https://localhost:7001 → Administration → Email diagnostics → run checks → tick "send test email" →
   confirm the message arrives in your inbox. Then My Profile → send verification email → open the link.
6. Invite a test employee with an address you control → open the invitation on this machine → set a password →
   sign in as the employee → confirm no Administration menu and `/Admin/Users` shows Access denied.
7. Upload fictional PDF/DOCX files with each classification; grant/revoke View/Download; confirm what the employee
   sees, downloads and counts; archive and restore.
8. Visual review at desktop (≥ 1280 px), tablet (≈ 800 px) and mobile (≈ 390 px) widths with the browser dev tools:
   sidebar drawer, tables scroll, dialogs, focus outlines, no console CSP errors.

## N. File changes

Added: Domain `Identity/`, `Documents/`, `Audit/`; Contracts `Auth/`, `Users/`, `Documents/`, `Administration/`,
`Common/`; Application `Abstractions/Abstractions.cs`, `Common/`, `Auth/`, `Users/`, `Documents/`, `Email/`, `Audit/`;
Infrastructure `Email/SmtpEmail.cs`, `Services/InfrastructureServices.cs`, `Persistence/Configurations/{Identity,Document}Configurations.cs`,
migration `20261129075410_Phase2SecurityFoundation` (+ Designer); Api `Bootstrap/`, `Controllers/`, `Security/`,
`Extensions/ResultExtensions.cs`; Web `ApiClients/{ApiPlumbing,PortalApiClient}.cs`, `Security/WebSecurity.cs`,
`Controllers/{AccountController,WorkspaceControllers}.cs`, `Areas/Admin/**`, `ViewModels/*`, `Views/{Account,Dashboard,Documents,Profile}/*`,
shared partials/views, `Views/UiHelpers.cs`, `wwwroot/js/site.js`, `wwwroot/images/{icons.svg,brand/*}`; scripts
`Bootstrap-Administrator.ps1`, `Configure-Gmail.ps1`, `lib/DevelopmentSecrets.ps1`; tests `Phase2/*`,
`Phase2UnitTests.cs`; docs listed in README.
Modified: project files, both `Program.cs`, API appsettings, Infrastructure/Application DI, `ApplicationDbContext`,
model snapshot, Web layout/home/error/imports/CSS/ApiOptions/HomeController, `Initialize-Development.ps1`,
`.env.example`, CI workflow, README and existing docs, `ApiFactory.cs`, `DatabaseTests.cs`, unit test project.
Removed: none. Configuration outside the repository: API User Secrets `ConnectionStrings:Database` now targets
`securitypolicy_app_db`; database `securitypolicy_app_db` created and migrated.

## O. Git

Branch `main`; no branches created, nothing staged, no commits, no pushes, no pulls, no remote changes.

## P. Remaining issues and limitations

- Real Gmail authentication and inbox delivery unverified (needs your App Password and a test email).
- No browser/visual verification (no browser tools in the session); responsive layout untested visually.
- Interactive Visual Studio F5 not exercised (command-line launches with the same profiles were).
- Malware scanning not implemented (production requirement).
- MVC ticket store and email queue are in-memory (single instance; tickets lost on MVC restart; queued notifications
  lost on API restart).
- Email addresses are immutable; no MFA; emailed links point to `https://localhost:7001` in development.
- `.env` must be restored on this machine; legacy `securitypolicy_db` content left for your decision; delete
  `secrets.json.bak-before-phase2` when no longer needed.
- .NET 9 is out of support; localhost development certificate expires 2026-12-22.
- The Inter/Inter Tight web fonts are referenced but not self-hosted (system font fallback).

## Q. Verdict

**PHASE 2 PARTIALLY COMPLETE** — all functionality is implemented and verified by 134 passing automated tests and 47
runtime checks, but real Gmail SMTP authentication/delivery and browser-based visual verification remain unverified,
and the first administrator awaits your input.

## Post-acceptance fixes (2026-11-29, after the owner's first manual test)

| Feedback | Cause / change | Verification |
| --- | --- | --- |
| Password-reset and email-verification links did not work (Gmail delivery itself confirmed by the owner) | The MVC link handler moves `userId`/`token` into TempData and redirects to a clean URL. The cookie TempData serializer returns GUID-shaped strings as `System.Guid`, so `TempData["link.userId"] as string` was always `null` and every reset, verification and invitation link showed "invalid or incomplete". `AccountController.TryReadLink` now accepts both `Guid` and `string`. | Reproduced with headless Chrome and curl before the fix; new `WebFlowTests` follow the emailed reset and verification links through MVC end to end. |
| Request URLs (which carry link tokens) were logged by the Web host in Development | `Microsoft.AspNetCore.Hosting.Diagnostics` set to `Warning` in `SecurityPolicy.Web/appsettings.Development.json`. | Config review. |
| Remove the "CAREERS" line from the logo | Removed from all three logo variants; wordmark re-centred. | Rendered in headless Chrome. |
| Remove the menu (hamburger) button | Sidebar is a permanent icon rail below 1024 px with flyout labels; off-canvas drawer, backdrop and toggle script removed. | Screenshots at 1440 px and 820 px. |
| More interactive, modern feel | Motion layer (design-system.md section 6): button lift/press/ripple/sweep, staggered page entrance, animated menus, dialogs, alerts, stat cards and count-up; all disabled under `prefers-reduced-motion`. | Settled end state rendered in headless Chrome; hover/press motion still needs a manual look. |

Tests after these changes: 60 unit + 76 integration, 0 failed, 0 skipped.
