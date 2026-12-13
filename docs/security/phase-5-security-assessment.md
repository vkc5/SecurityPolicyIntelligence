# Phase 5 security assessment and risk register (milestones 5.2 and 5.3)

Assessment date 2026-12-04. Method: code review of every controller, service, policy and view (including all Phase 5
code), configuration review, automated tests (unit, integration, authorization), dependency vulnerability scan and a
secrets scan. **No penetration test, dynamic scanner (DAST) or external review was performed.** This is not a
production-readiness statement.

## 1. Control review

| Area | Controls in place (Phases 1–4) | Phase 5 change | Evidence |
| --- | --- | --- | --- |
| Authentication | Identity, 12+ character passwords, lockout 5 attempts / 15 min, opaque server-side sessions (idle 30 min, absolute 8 h, security-stamp validation), revocation on password change/reset | **Optional TOTP MFA** (5.12): second step issues no session; single-use challenges (5 min, ≤ 5 attempts, bound to the security stamp); replay protection (last accepted time step stored); recovery codes (10, single use, SHA-256 hashes); authenticator key encrypted with ASP.NET Core Data Protection; disable/regenerate need password + current code; administrator reset needs the administrator's password, never reveals secrets, ends the user's sessions; other sessions revoked when MFA is turned on or off | `MfaTests` (7), `Phase5WebTests`, `MfaUnitTests` (RFC 6238 vectors) |
| Authorization / IDOR | Deny by default, `Administrator` policy + service re-checks, `DocumentAccessPolicy` on every read, 404 for unreadable | Every Phase 5 read path uses the policy: bookmarks (add + list), notifications (re-authorized on list and open), comparison (Download level), search (filters + content scope inside SQL), dashboards, evaluation (administrator only) | `FeatureTests`, `EvaluationTests`, `Phase5WebTests` |
| XSS | Razor encoding, no `Html.Raw` on untrusted text, strict CSP without inline script/style | New views follow the same rules; search highlights and diff segments are rendered as encoded text inside fixed `<mark>`/`<ins>`/`<del>` tags; QR code is a server-generated PNG `data:` image (CSP `img-src data:` already allowed) | View review; `Phase5WebTests` (CSP header) |
| CSRF | Global `AutoValidateAntiforgeryToken` in MVC; API uses bearer sessions from the server-side host only | All new MVC POST forms carry the token (global filter) | `Phase5WebTests` (MFA form posts with token) |
| SQL injection | EF Core LINQ and parameterized Npgsql | No string-built SQL added in production code | Code review |
| Open redirects | `SafeRedirect.Resolve` + `LocalRedirect` for return URLs | The MFA step keeps the return URL in encrypted TempData and resolves it with the same `SafeRedirect` + `LocalRedirect` after the second factor | Code review |
| Overposting / mass assignment | Request DTOs / view models only | Same for all new endpoints | Code review |
| Path traversal | Random storage identifiers, no client paths | Unchanged | Phase 2 tests |
| Request sizes | Kestrel limit = upload limit (50 MiB in Development) for every endpoint | **F1 fixed**: 1 MiB default per request; uploads keep the upload limit, evaluation dataset creation 4 MiB (`[LargeRequestBody]`); enforced also when the server does not provide a size feature (declared length → 413; counting stream) | `FeatureTests.OrdinaryRequestBodiesAreLimitedButUploadsKeepTheirLimit` |
| Security headers | CSP, HSTS, `X-Content-Type-Options`, `Referrer-Policy`, `X-Frame-Options`/`frame-ancestors`, `Permissions-Policy` | **F6**: `Cross-Origin-Opener-Policy: same-origin`, `Cross-Origin-Resource-Policy: same-origin` (MVC) | `Phase5WebTests` |
| Uploads | Signature/structure validation, size limits, macro/encryption checks, no DTD, checksum, random names | **Malware scanning integration** (local ClamAV adapter, fail-closed, audited) — **disabled until the owner approves deploying a scanner** | `MalwareScanningFailClosedTests`, `MalwareScanningFailOpenTests`; see `malware-scanning.md` |
| Rate limiting | Login, password reset, account tokens, assistant | **F4/F5**: MFA 10 per 5 min per IP; search 30/min per user; document operations (upload, new version, reprocess, retry, backfill, indexing batch/retry) 20/min per user; evaluation dataset/run creation 10 per 10 min per user; change summaries use the assistant limiter | Configuration review; limits raised to 1000 in tests |
| Secrets | User Secrets in development; never logged | No new secrets; MFA keys protected with Data Protection; recovery codes hashed | Secrets scan (below) |
| Logging and audit | No passwords, tokens, document text, questions or answers in logs/audit | 20 new audit actions (MFA, scanning, comparison, change summary, evaluation, analytics export, notification preferences); metadata only — verified that no authenticator key or recovery code appears in audit records or stored tokens | `MfaTests.RecoveryCodesWorkOnceAndAreNeverStoredOrAuditedInClear` |
| Spreadsheet exports | — | CSV formula-injection protection (quoted fields, apostrophe prefix for `= + - @ \t \r` and full-width variants) | `EvaluationUnitTests`, `EvaluationTests` |
| Privacy of conversations | Conversations visible to their owner only | Analytics are aggregates only; no administrator access to private conversations was added | `EvaluationTests.AnalyticsContainAggregatesButNoConversationContent` |

## 2. Findings from milestone 5.1 and their status

| # | Finding | Severity | Status |
| --- | --- | --- | --- |
| F1 | Every API endpoint accepted bodies up to the upload limit | Medium | **Fixed** (1 MiB default, explicit exceptions) |
| F2 | No second authentication factor | High | **Fixed as optional** (TOTP). Not enforced organization-wide — owner decision required |
| F3 | Uploads not malware-scanned | High | **Integration implemented, scanner not deployed** — still open until the owner approves and deploys ClamAV |
| F4 | Expensive administrator operations not rate-limited | Low | **Fixed** (per-user limiter) |
| F5 | New endpoints need limits | Medium | **Fixed** |
| F6 | COOP/CORP headers absent | Low | **Fixed** (MVC host) |
| F7 | Invitation validation reveals "already used" for a known user id | Low | Accepted (unchanged, documented) |
| F8 | Inactive account with correct password gets a distinct message | Low | Accepted (unchanged, documented) |
| F9 | MFA secrets would be stored in plain text by the default Identity token store | Medium | **Fixed**: stored as Identity user tokens under provider `[SPI.Mfa]`; key encrypted with Data Protection; recovery codes as SHA-256 hashes |
| F10 | TOTP codes valid for ±1 step; Identity does not prevent replay | Medium | **Fixed**: the last accepted time step is stored; a code for that step or an earlier one is refused (concurrency-checked) |
| F11 | Test infrastructure left one anonymous Docker volume per test run (fictional data) | Low (hygiene) | **Fixed** (`docker rm -f -v` for the test's own container). Existing dangling volumes were **not** deleted (owner decision) |
| F12 | Evaluation/analytics CSV responses from the API lacked `Cache-Control: no-store` | Low | **Fixed** |

## 3. Dependency and secrets checks (2026-12-04)

* `dotnet list package --vulnerable --include-transitive`: **no vulnerable packages** in any of the 11 projects
  (NuGet advisory data available at the time of the scan; this is not a guarantee for the future).
* New dependency: **QRCoder 1.9.0** (MIT) in the Web project, used only to render the setup QR code locally.
* Secrets scan of configuration files and all new files: no passwords, keys or tokens found.
* .NET 9 is still the target (owner decision; .NET 10 upgrade deferred, 5.13). .NET 9 support status is a known
  limitation.

## 4. Risk register

Likelihood/impact: L = low, M = medium, H = high. "Owner action" means the decision or work cannot be completed by
the development work alone.

| ID | Risk | L | I | Mitigation in place | Residual / owner action |
| --- | --- | --- | --- | --- | --- |
| RK01 | Malicious upload exploits a parser (PdfPig/Open XML) in the API process | M | H | Signature/structure validation, limits, uploads by administrators only, OCR out of process | Approve and deploy ClamAV; isolate parsers in production |
| RK02 | Account takeover through a stolen password | M | H | Lockout, strong passwords, session revocation, optional MFA | Decide whether MFA becomes mandatory (at least for administrators) |
| RK03 | Lost authenticator device locks a user out | M | L | Recovery codes; administrator reset with audit and notification | Define the identity-verification procedure for resets |
| RK04 | Administrator abuses MFA reset to take over an account | L | H | Admin password required, audit record, notification to the user, user's sessions ended | Review `auth.mfa.reset_by_administrator` audit entries regularly |
| RK05 | Information leak through new features (search, notifications, bookmarks, comparison, dashboards) | L | H | Single access policy, scope inside SQL, re-authorization at display, 404 for unreadable, tests per feature | Manual acceptance (section 5 of the acceptance guide) |
| RK06 | Prompt injection in documents manipulates answers or change summaries | M | M | Evidence as data, server labels, validators drop unreferenced statements, encoded rendering | Model-dependent; small local models can still be misled (see `ai-security.md`) |
| RK07 | Evaluation datasets leak sensitive questions | L | M | Administrator only; guidance to use fictional/approved content; no export of conversations | Organizational rule for dataset content |
| RK08 | Analytics allow inference about individuals in a small organization | M | L | Aggregates only, no identities; warning on the page | Share figures with care |
| RK09 | CSV export opened in a spreadsheet executes formulas | L | M | Formula neutralization, quoted fields | — |
| RK10 | Denial of service through expensive endpoints | M | M | Rate limits, body limits, bounded evaluation queue (3) and sequential runs, search candidate limits | Reverse proxy limits in production |
| RK11 | Notification e-mail reveals document information | L | M | Fixed e-mail texts without titles or content; queued, failures do not affect operations | — |
| RK12 | Out-of-support framework (.NET 9) | M | M | Patch level current at time of writing | Plan the .NET 10 upgrade (5.13, deferred) |
| RK13 | In-memory MVC ticket store / e-mail queue lost on restart | H | L | Users sign in again; e-mails may be lost | Persistent stores for production |
| RK14 | Database without TLS, least-privilege roles, backups and monitoring | M | H | Loopback-only ports in development | Production hardening (5.14 deferred) |
| RK15 | Evaluation answers retained in the database | M | L | Administrator only; replaced when a cited document is permanently deleted | Define retention; no deletion UI yet |

## 5. Not covered / requires further work

Penetration testing; DAST; a deployed malware scanner; mandatory MFA; WebAuthn/passkeys; centralized log monitoring
and alerting; backup/restore verification; database TLS and least-privilege roles; production reverse-proxy
configuration. See the Phase 5 handover for the backlog.
