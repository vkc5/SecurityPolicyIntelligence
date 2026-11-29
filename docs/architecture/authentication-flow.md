# Authentication flow and session lifecycle

## Design: Backend-for-Frontend with server-side API sessions

```mermaid
sequenceDiagram
    participant B as Browser
    participant W as MVC (SecurityPolicy.Web)
    participant A as API (SecurityPolicy.Api)
    participant D as PostgreSQL
    B->>W: POST /Account/Login (form + antiforgery token)
    W->>A: POST /api/v1/auth/login {email, password}
    A->>D: Identity: find user, lockout, password hash check
    A->>D: INSERT UserSessions (SHA-256(token), security stamp, expiry)
    A-->>W: 200 {sessionToken, expiresAtUtc, user}
    W->>W: Store ticket (claims + sessionToken) in server memory (ITicketStore)
    W-->>B: Set-Cookie __Host-spi.session = encrypted reference only
    B->>W: GET /Documents (cookie)
    W->>A: GET /api/v1/documents  Authorization: Bearer <sessionToken>
    A->>D: Validate session hash, expiry, idle time, account status, security stamp, roles
    A-->>W: 200 (authorized, permission-filtered data)
```

| Concern | Mechanism |
| --- | --- |
| Identity store | ASP.NET Core Identity (`ApplicationUser : IdentityUser<Guid>`, `ApplicationRole`) persisted by the **API** in PostgreSQL. MVC has no database access. |
| API authentication | Custom `SessionToken` authentication handler. Opaque 256-bit random token from the OS CSPRNG, sent as `Authorization: Bearer`. Only its SHA-256 digest is stored (`UserSessions.TokenHash`, unique). No custom cryptography: standard RNG + SHA-256 + Identity. |
| Per-request validation | Session exists, not revoked, before absolute expiry (8 h) and idle timeout (30 min); user is `Active`, not locked out, and its Identity **security stamp equals the stamp captured at sign-in**. Roles are re-read from the database on every request. |
| Browser session | MVC cookie authentication. Cookie `__Host-spi.session`: `Secure`, `HttpOnly`, `SameSite=Lax`, path `/`, non-persistent, 30-minute sliding expiry. The ticket — including the API token — lives in `MemoryTicketStore` on the MVC server; the cookie carries only an encrypted random reference. Tokens never reach browser script, `localStorage` or `sessionStorage`. |
| Trust boundary | The API never trusts MVC for identity. It ignores identity headers (`X-User-Id`, roles…) and authorizes every call from the bearer session. MVC role checks only choose which pages and links to render. |
| CSRF | Global `AutoValidateAntiforgeryToken` for all unsafe MVC requests (`__Host-spi.af`, `SameSite=Strict`). The API uses bearer tokens (not cookies), so it is not CSRF-exposed. |
| Return URLs | `SafeRedirect.Resolve` accepts only `Url.IsLocalUrl` paths (rejects absolute, protocol-relative `//`, `/\` and `javascript:` values) and falls back to `/Dashboard`. |
| HTTPS | Both hosts run HTTPS only (launch profiles 7001/7002), HSTS outside Development, normal certificate validation for MVC→API calls. |
| Data protection | Keys persisted per host under `%LOCALAPPDATA%\SecurityPolicyIntelligence\keys\{api,web}` (configurable `DataProtection:KeysPath`) and DPAPI-protected on Windows, so cookies, antiforgery and emailed Identity tokens survive restarts. |
| Brute force | Identity lockout after 5 failures for 15 minutes; API rate limits (login 10/min, password reset 5/15 min, account tokens 20/15 min per client IP) and an MVC limit on authentication forms (20/min). The client IP reaches the API through `X-Forwarded-For`, trusted only from configured proxies (loopback by default). |
| Enumeration | Unknown account, wrong password and lockout return the same 401 message; a dummy hash verification equalises timing. Forgot-password always returns 202 and sends email from a background queue so response time does not reveal account existence. |

## Session lifecycle

| Event | Effect |
| --- | --- |
| Sign-in | New `UserSessions` row; `LastLoginAtUtc` updated; audit `auth.login.succeeded`. |
| Each API request | `LastSeenAtUtc` refreshed at most once per minute (idle timeout). |
| Every ≥ 60 s of MVC activity | MVC re-validates its ticket with `GET /api/v1/auth/session`; a 401 signs the browser out, a success refreshes name/roles in the cookie principal. |
| Any API 401 during a page request | `ApiFailureFilter` signs the browser out and redirects to sign-in with "Your session has ended". |
| Sign-out | `POST /Account/Logout` → API revokes the session row → MVC deletes the ticket and cookie. |
| Password change | Identity rotates the security stamp; the API revokes **all** sessions and returns one fresh token, which MVC adopts. Other browsers are signed out. A notification email is queued. |
| Password reset | Stamp rotated, all sessions revoked, lockout cleared, notification queued. |
| Role change | Stamp rotated and all of the user's sessions revoked, so no stale authorization survives; new sessions carry the new role. |
| Deactivation | Status `Deactivated`, stamp rotated, all sessions revoked; sign-in returns 403 `account_inactive` (only after a correct password). Outstanding invitation/reset links stop working. |
| Absolute / idle expiry | 8 h / 30 min (configurable under `Sessions`). |
| MVC restart | In-memory tickets are lost, so users sign in again (the API sessions expire on their own). A distributed ticket store is required before running several MVC instances. |

## Account flows

### Invitation (no self-registration, no emailed passwords)

1. Administrator creates the user (`POST /api/v1/users`): status `PendingActivation`, one role, no password.
2. API generates an Identity token with the dedicated **Invitation** data-protection provider (72 h) and emails
   `https://<App:PublicBaseUrl>/Account/AcceptInvitation?userId=…&token=…`.
3. The API returns the real email outcome (`Sent` = accepted by SMTP, `Failed`, `NotConfigured`); failures are audited
   and the account stays pending. **Resend** first rotates the security stamp, invalidating all older links.
4. MVC moves `userId`/`token` from the URL into the encrypted TempData cookie and redirects to a clean URL (tokens do
   not remain in history, request logs or `Referer`). The page validates the invitation and shows the name and email.
5. The employee sets a password (policy enforced by Identity). Accepting sets the password, confirms the email (the
   link proves mailbox control) and activates the account in one transaction; the stamp rotation makes the link
   single-use. Re-use returns `invitation_already_used`; tampered/replaced links return `invalid_token`; expired links
   return `invalid_token` with an "expired" message when the send time is older than the lifetime.

### Password reset

`POST /auth/forgot-password` (always 202) → for an active account an Identity reset token (default provider, 2 h) is
emailed via the background queue → `/Account/ResetPassword` (same clean-URL handling) → `POST /auth/reset-password`
verifies the token, enforces policy, rotates the stamp, revokes every session and queues a "password changed"
notification. Reused, expired or tampered tokens are rejected. Administrators can trigger the same email for a user.

### Email verification

Bootstrap creates the first administrator with `EmailConfirmed=false` (the address was typed by the operator, not
proven). **My Profile → Send verification email** sends a 2-hour confirmation link; `/Account/ConfirmEmail` asks for a
button press (not a GET side effect) and confirms through Identity. Invited users are confirmed when they accept the
invitation. Email confirmation is informational in Phase 2: sign-in does not require it (so the bootstrap
administrator is never locked out before Gmail is configured).

### Email address changes

Email addresses are **immutable** sign-in identifiers in Phase 2. A secure change flow (confirmation of the new
address, notification to the old one, stamp rotation) is deferred and documented as a limitation.

## Endpoints

| Method and route | Auth | Purpose |
| --- | --- | --- |
| POST /api/v1/auth/login | anonymous, rate limited | Credentials → session token |
| POST /api/v1/auth/logout | session | Revoke current session |
| GET /api/v1/auth/session | session | Current user, roles, session expiry |
| GET /api/v1/auth/password-policy | anonymous | Policy shown in forms |
| POST /api/v1/auth/forgot-password | anonymous, rate limited | Always 202 |
| POST /api/v1/auth/reset-password | anonymous, rate limited | Token + new password |
| POST /api/v1/auth/invitations/validate · /accept | anonymous, rate limited | Invitation flow |
| POST /api/v1/auth/confirm-email | anonymous, rate limited | Email verification |
| GET/PUT /api/v1/profile · POST /profile/change-password · /profile/email-verification | session | Self-service |
