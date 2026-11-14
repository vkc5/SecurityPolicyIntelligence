# Security design

## Implemented foundation controls

- Separate browser/MVC/API/database boundaries. MVC references Contracts only and calls the API on the server.
- HTTPS-only launch profiles, HTTPS redirection, HSTS outside Development, normal TLS certificate validation.
- No CORS policy is enabled; differing server ports do not require browser cross-origin API access.
- API centralized exception handler produces generic ProblemDetails with traceId. It logs exception type and trace only, never raw provider messages.
- Default exception-handler middleware logging is suppressed to avoid duplicate raw exception logging. Other logging uses built-in structured JSON console output; EF detailed errors and sensitive-data logging are not enabled.
- Health JSON contains only healthy/unhealthy; no exception, database name, host or credentials. Liveness is independent of readiness.
- ApiController conventions provide automatic validation responses for future controllers. No actual business controller is exposed in Phase 1.
- Development-only OpenAPI JSON; no public production documentation route.
- Web content security policy, nosniff, referrer policy, trace headers and automatic antiforgery validation for unsafe MVC requests. Bootstrap/CSS are local; no third-party scripts or fonts are loaded.
- API no-store responses. MVC status page disables response caching.
- Connection configuration fails clearly without echoing secrets. MVC validates an HTTPS origin URL and bounded timeout.
- Compose database binds only 127.0.0.1; data uses a named volume and random local credentials.
- .env, secret files, build outputs, certificate keys and future upload storage are ignored by Git.

Source review, real API/database/HTTPS checks and all 25 automated tests passed on 2026-11-14, as described in the verification report. This foundation is not authorized for production use.

## Secrets and database protection

appsettings files contain safe defaults only. API uses User Secrets in development and hosting environment/secret management in deployment. Docker .env is local and is not an ASP.NET configuration provider. The initialization script sends secrets through standard input rather than command arguments.

User Secrets and .env are plaintext local development storage. Restrict filesystem access and use a protected Windows account. Never print or attach their contents to tickets, logs or screenshots. .local/appdata exists only for the restricted implementation session and is ignored; rerun setup in the developer account.

The local Compose POSTGRES_USER is the container's initialization superuser. Production requires a least-privilege runtime role separate from the migration role, private networking, verified PostgreSQL TLS, encrypted backups, retention and restore testing. Do not reuse the development credentials or Compose topology as production deployment policy.

No credentials, tokens or confidential document contents should enter logs. Future provider/extraction integrations need redaction review; source-level defaults cannot guarantee safe behavior of future code.

## Planned authentication and trust model

ASP.NET Core Identity will manage users and roles. Prefer a BFF-style MVC flow with secure HttpOnly/Secure cookies and appropriate SameSite, bounded session lifetime, revocation and CSRF defenses. Store server-side API credentials/tokens securely. Do not store tokens in browser localStorage.

The API must validate its own authenticated identity and authorize every business operation. Requests from MVC are not automatically trustworthy. Reject arbitrary identity headers. Choose a supported server-to-server/user delegation protocol and verify issuer, audience, signing and lifetime. No fake authentication is included now.

Persist data protection keys in an encrypted, restricted repository before session cookies are added. The restricted sandbox used ephemeral keys, which is unsuitable for durable sessions or production. Configure trusted forwarded proxies explicitly before enabling forwarded headers in a deployment.

## Planned document authorization and storage

Roles (Administrator/Employee) are only one dimension. Document ownership, access grants, access level, approval state and version must be checked server-side for metadata, search results, chunks, downloads, retrieved AI context and source citations.

Apply permission filters before ranking/retrieval, and recheck source access when opening citations. Do not disclose inaccessible titles, excerpts, embeddings or existence through counts, errors or caches. Cache keys must include relevant permission context; none are implemented yet.

Store uploaded files outside wwwroot in private storage with server-generated identifiers, never trusted original paths. Enforce extension/MIME/signature checks, size limits, safe filenames, scanning and quarantine. Process PDF/DOCX in bounded isolated workers with time/resource limits and no macro execution. Apply retention, encryption and least-privilege access to originals and derived chunks/indexes.

## Planned AI/RAG safety

Approved documents and user questions are untrusted content, not system instructions. A document may contain prompt injection attempting to override policies, exfiltrate secrets or trigger tools. Keep instructions separate, limit tools/network access and never grant authority based on retrieved text.

Retrieve only accessible approved content. Require citations linked to the exact accessible document version and location. If evidence is absent or insufficient, return an explicit insufficient-evidence response rather than an invented answer. Recheck citation authorization at download time.

Evaluate correctness, grounding and citation validity using fictional/sanitized datasets. Test adversarial injections, role/document boundary leakage, cross-user history access and inappropriate provider logging. Audit security-relevant actions while minimizing retained document/question text. Define provider data handling, retention, contractual and regional requirements before connecting any external AI service.

## Data restrictions and deployment gates

Only fictional or properly sanitized documents may be used in development/testing. Real company policy material requires explicit company mentor approval. No company documents are included.

Before production: move from unsupported .NET 9 to a supported LTS, review runtime/package advisories, implement authentication/authorization and audit controls, secure database/storage/keys/backups, establish monitoring and incident handling, conduct security tests and approve deployment/AI data destinations. No deployment or remote publication is configured in this phase.
