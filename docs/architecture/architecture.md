# Architecture

## Phase 1 boundary

Six production projects target net9.0; two separate test projects verify the foundation. No authentication, documents, search or AI use cases are implemented. No fake identity headers or temporary login bypasses exist.

| Project | Allowed project references | Responsibility |
| --- | --- | --- |
| Domain | None | Pure domain model, probe invariants |
| Application | Domain | Use cases and dependency abstractions |
| Infrastructure | Application, Domain | EF Core/PostgreSQL, configurations, migrations |
| Contracts | None | Stable transport DTOs |
| API | Application, Infrastructure, Contracts | Backend composition root and HTTP pipeline |
| Web | Contracts | Presentation and typed API client |

The test projects may reference hosts and implementation projects for verification. No generic repository layer duplicates EF Core. Application's readiness interface permits the infrastructure connectivity implementation to be replaced in HTTP pipeline tests. Application DI currently introduces no business services.

## Request path and trust boundaries

```mermaid
flowchart LR
    B[Browser] -->|HTTPS| W[MVC Web]
    W -->|Server HTTP client over HTTPS| A[API]
    A --> AP[Application abstractions]
    AP --> I[Infrastructure]
    I --> P[(PostgreSQL)]
```

Razor HTML includes status text, not credentials or API exception details. Web knows only API origin and timeout. HttpClientFactory manages handlers and .NET propagates W3C trace context on outgoing requests. Response trace IDs assist diagnosis; future telemetry may extend this without logging document contents.

API composes Application and Infrastructure through DI. Infrastructure resolves ConnectionStrings:Database at startup, validates required fields without echoing the value, registers scoped DbContext and database readiness, and configures Npgsql. Sensitive data logging is not enabled.

Readiness checks connectivity only; liveness excludes the database. JSON is restricted to healthy/unhealthy. A successful liveness response does not mean the database is available or schema current. Health middleware returns 503 when readiness fails. Future business controllers use /api/v1/, ApiController request validation, application services and contracts. There are no sample weather or business controllers.

## Persistence

SystemRecord is a temporary schema probe with UUID, constrained Name and UTC timestamp. Fluent configuration resides in Infrastructure. InitialCreate, its target model and model snapshot are included. The source-authored migration was applied successfully on 2026-11-14; EF tooling reports no pending model changes. The isolated database integration test passed migration, UTC round-trip and restart persistence checks.

Apply migrations explicitly through the API startup project. There is no startup Database.Migrate call. Retire the probe through a reviewed migration when the business schema is introduced.

Compose runs PostgreSQL 17 on 127.0.0.1:5433, with an environment password, readiness check and named persistent volume. The image major is pinned; patch image updates should be reviewed and production images pinned according to deployment policy.

## Planned modules, not implemented

Introduce Identity users/roles and backend authorization first. Then categories, documents, versions, ownership/access grants and processing-job state. Document bodies belong in private storage; metadata and durable processing state belong in PostgreSQL. Avoid binding external storage SDKs or AI providers into Domain.

Later extraction/chunking and indexing services implement Application abstractions. PostgreSQL full-text search is the first search approach; pgvector/hybrid retrieval is optional. Permission predicates must apply in the backend **before** search/retrieval, and again for source downloads and citations. Citation visibility cannot exceed the requesting user's document visibility.

RAG orchestration must retrieve approved accessible versions, preserve immutable source identifiers and locations, treat document text as untrusted data, require evidence and reject unsupported answers. Question history, citations, audit events and evaluation data can be added through explicit migrations without moving persistence into MVC.

## Future authentication

Prefer secure MVC session cookies with an independent API authentication/authorization mechanism. Decide token issuance/validation, server-side storage and lifetime before implementation; Identity alone does not define the API token protocol. Never place access tokens in localStorage or infer authorization from the caller being MVC. No arbitrary identity headers.

Persist/encrypt data protection keys, configure cookie flags, antiforgery, session revocation and audit logging before sessions are introduced. The current MVC filter automatically validates unsafe form requests, but there are no authenticated forms yet.

## Development and production

Both hosts have separate HTTPS launch profiles; multiple startup projects are configured in local Visual Studio solution properties. Production requires supported .NET LTS, certificate/host configuration, trusted proxy decisions, verified database TLS, least privilege, encrypted persistent keys and operational monitoring. No deployment automation is included.
