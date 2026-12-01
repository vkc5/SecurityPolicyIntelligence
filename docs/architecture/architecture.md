# Architecture

## Projects and boundaries

Six production projects target net9.0; two test projects verify them. References are acyclic.

| Project | Project references | Responsibility |
| --- | --- | --- |
| Domain | None (package: Microsoft.Extensions.Identity.Stores for Identity base types) | Entities and invariants: `ApplicationUser`, `ApplicationRole`, `UserSession`, `DocumentCategory`, `Document`, `DocumentVersion`, `DocumentPermission`, `AuditLog`, `SystemRecord` (Phase 1 probe); Phase 3: `DocumentProcessingJob` (state machine), `DocumentProcessingResult`, `ExtractedContentBlock`, `DocumentChunk` |
| Contracts | None | Transport DTOs (auth, users, documents, administration, common) |
| Application | Domain, Contracts | Use cases as services, `DocumentAccessPolicy`, file validation, email templates and links, abstractions (`IApplicationDbContext`, `ICurrentUser`, `IEmailSender`, `IEmailQueue`, `IDocumentStorage`, `IAuditStore`, `IEmailDiagnostics`) |
| Infrastructure | Application, Domain, Contracts | `ApplicationDbContext` (Identity + business schema), configurations, migrations, Identity stores and token providers, MailKit SMTP sender and diagnostics, background email queue, local private storage, audit store; Phase 3: PdfPig/Open XML extractors, PostgreSQL job queue, `DocumentProcessingWorker` |
| Api | Application, Infrastructure, Contracts | Composition root, controllers, session authentication handler, policies, rate limiting, forwarded headers, data protection, health, OpenAPI, `bootstrap-admin` and `check-config` commands |
| Web | Contracts | MVC controllers (incl. `Admin` area), Razor views, view models, `PortalApiClient`, cookie/BFF session handling |

Application uses EF Core abstractions (`DbSet`, LINQ) through `IApplicationDbContext` and Identity's `UserManager`
rather than a duplicate repository layer. API responses are Contracts DTOs, never EF entities.

## Request path

```mermaid
flowchart LR
    B[Browser] -->|HTTPS, __Host- cookie| W[MVC Web]
    W -->|HTTPS + Bearer session token| A[API]
    A --> S[Application services]
    S --> P[DocumentAccessPolicy]
    S --> I[Infrastructure]
    I --> D[(PostgreSQL)]
    I --> F[(Private file storage)]
    I --> G[Gmail SMTP]
```

- MVC never talks to PostgreSQL or storage. It calls the API through `PortalApiClient` (typed `HttpClient`) whose
  `ApiSessionTokenHandler` attaches the server-held session token and the client IP (`X-Forwarded-For`).
- Cross-cutting API failures map to MVC behaviour in `ApiFailureFilter`: 401 → sign-out and redirect to sign-in;
  timeouts/5xx/connection errors → friendly 503 page. Business errors (400/403/404/409/413) return ProblemDetails with
  a machine-readable `code`, which MVC maps onto form fields (`ModelState.AddApiProblem`).
- Short timeout (5 s) for normal reads; longer (90 s) for uploads and SMTP-backed operations.
- Health endpoints, generic exception handler, trace IDs and security headers from Phase 1 are unchanged.

## Persistence and storage

PostgreSQL schema: see [schema.md](../database/schema.md). Audit records are written through a separate short-lived
context (`IDbContextFactory`) so they persist independently of the caller's unit of work. Files are stored outside
the web root under random 32-hex identifiers, staged and hashed while copying, moved atomically, and re-hashed on
every download (integrity check). The database row is written after the file is committed; on failure the file is
deleted again.

## Email

`IEmailSender` (Infrastructure: `SmtpEmailSender`) returns a classified result instead of throwing. Synchronous sends
are used where the administrator needs the result (invitations, administrator-initiated reset, verification,
diagnostics); a bounded in-process queue (`EmailDispatchWorker`) delivers notifications whose timing must not reveal
information (self-service reset, password changed, account status). See
[email-configuration.md](../development/email-configuration.md).

## Authentication and authorization

See [authentication-flow.md](authentication-flow.md) and [authorization-model.md](authorization-model.md).

## Document processing (Phase 3)

Uploads insert a durable Pending job in the same transaction as the version; the `DocumentProcessingWorker` hosted by
the API claims jobs from PostgreSQL, and `DocumentProcessor` (Application) validates, extracts, normalizes, chunks and
publishes results atomically. See [document-processing-pipeline.md](document-processing-pipeline.md),
[processing-job-queue.md](processing-job-queue.md) and [document-chunking.md](document-chunking.md).

## Later phases

Search, embeddings and RAG (Phase 4+) start from `RetrievalQueries.RetrievableChunks` (active result of the current
version, readable documents only), must re-check `DocumentAccessPolicy.Evaluate` when serving citations, and must
re-count tokens with the embedding model's tokenizer. Document text is untrusted input (prompt injection).

## Development and production

Both hosts have HTTPS launch profiles (7001 MVC, 7002 API). Production requires a supported .NET LTS, real
certificates and host names, `App:PublicBaseUrl`, secret management for the connection string and SMTP credentials,
shared data-protection keys and a distributed ticket store if MVC is scaled out, a durable email outbox, verified
database TLS, least-privilege database roles, malware scanning of uploads, backups and monitoring.
