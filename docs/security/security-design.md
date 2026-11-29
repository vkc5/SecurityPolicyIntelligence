# Security design

## Implemented controls (Phase 1 + Phase 2)

**Identity and sessions**
- ASP.NET Core Identity for password hashing (PBKDF2), security stamps, lockout (5 failures → 15 min), email
  confirmation, reset/verification tokens and roles. Password policy: ≥ 12 characters, upper, lower, digit, symbol,
  ≥ 4 unique characters.
- Opaque server-side API sessions (256-bit random token, SHA-256 hash stored), validated on every request against
  expiry (8 h), idle timeout (30 min), revocation, account status, lockout and security stamp. Roles re-read per request.
- Password change/reset, role change and deactivation rotate the stamp and revoke sessions.
- Browser: BFF pattern; `__Host-` cookie (Secure, HttpOnly, SameSite=Lax) holding only a reference to a server-side
  ticket; API token never sent to the browser. Global antiforgery; validated local return URLs.
- No default credentials; first administrator via the bootstrap command (password on stdin, never logged); bootstrap
  cannot promote existing accounts or create a second administrator.
- No account enumeration on sign-in or password reset (identical messages, equalised hashing time, queued email).
- Rate limiting of authentication endpoints in API and MVC; forwarded client IP trusted only from loopback by default.

**Authorization**
- Deny by default in both hosts. Administrator policy enforced in the API; self-modification and last-administrator
  protection (advisory-locked).
- Document-level access policy (classification + owner + user/role grants), applied to every read path including
  counts; inaccessible documents return 404 (IDOR protection); denials audited.

**Documents**
- Private storage outside wwwroot, random identifiers (no client path ever used), staging + atomic move, size limit
  (10 MiB, streaming enforcement, Kestrel/form limits), extension allowlist, declared-type check, signature and
  structure validation (PDF header/EOF; DOCX OPC package, main document part, macro and unsafe-entry rejection,
  zip-bomb limits), SHA-256 checksums verified on every download, safe RFC 6266 `Content-Disposition`, `nosniff` and
  sandbox CSP on downloads, immutable versions, archival instead of deletion.
- **Not implemented: malware scanning.** Uploads are not scanned for malicious content; structural validation is not a
  substitute. Integrate an antivirus/CDR service before accepting untrusted or real documents.

**Email**
- Gmail SMTP over STARTTLS with normal certificate validation (MailKit ≥ 4.16, fixing the STARTTLS response-injection
  advisory GHSA-9j88-vvj5-vhgr in 4.14.x). App Password only in API User Secrets/secret manager. Classified, sanitized
  failures; no secrets, tokens, links or bodies in logs. Honest outcome reporting (SMTP acceptance ≠ delivery).
  Diagnostics restricted to administrators, Development, and approved recipients. Templates HTML-encode all values and
  require HTTPS links built from configuration (never from request headers).
- Emailed tokens are moved out of URLs into encrypted TempData on arrival (no tokens in history, logs or Referer);
  all public authentication pages declare `<meta name="referrer" content="no-referrer">`.

**Audit**
- Append-only audit log of sign-in success/failure, sign-out, bootstrap, user creation/update, invitations, activation,
  deactivation, role changes, password reset requests/completions, password changes, email verification, category and
  document creation/changes, version uploads, downloads, access denials, permission changes, archival/restoration,
  upload rejections, email dispatch and diagnostics. Records contain actor, action, entity, outcome, timestamp, IP and
  trace ID — never passwords, tokens, links, SMTP credentials or document contents. Administrator-only access.

**Platform (Phase 1)**
- HTTPS only, HSTS outside Development, CSP (`default-src 'self'`, no inline script/style), `X-Frame-Options: DENY`,
  `nosniff`, referrer and permissions policies, generic ProblemDetails with trace IDs, development-only OpenAPI,
  loopback-only PostgreSQL, secrets outside Git, persisted DPAPI-protected data-protection keys.

## Remaining risks and production requirements

| Area | Requirement |
| --- | --- |
| Runtime | .NET 9 is out of support: upgrade to a supported LTS and review package advisories |
| Uploads | Malware scanning / content disarm before production use |
| Sessions | Distributed ticket store and shared data-protection keys for multiple MVC instances; consider MFA for administrators |
| Email | Durable outbox (queued notifications are lost on restart); production sender domain/SPF/DKIM or a transactional provider if Gmail limits are insufficient |
| Secrets | Secret manager for connection strings and SMTP credentials; rotate the development credentials; User Secrets are plaintext |
| Database | Least-privilege runtime role separate from the migration role, TLS to PostgreSQL, backups, restore tests |
| Network | Real certificates, trusted proxy configuration for forwarded headers, restricted API exposure |
| Monitoring | Central log collection and alerting on audit events (failed logins, denials) |
| Accounts | Secure email-change flow (deferred; emails are immutable now) |

Only fictional or properly sanitized documents may be used in development and testing. Real company policy material
requires explicit company approval.
