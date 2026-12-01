# CLAUDE.md — Security Policy Intelligence (VirtuThinko W.L.L.)

Internship project: employees will ask questions about security policies and get AI answers with verifiable
citations from documents they are authorized to read. **Never disclose content from documents a user cannot access.**
Start with `docs/development/project-handover.md` for the current state.

## Current phase

Phases 1–3 implemented, plus the Phase 3 refinement (pipeline `spi-pipeline-2.1`: structure-aware extraction,
section-aware chunking, per-chunk section/table citation metadata), awaiting owner acceptance. Phase 4 (search, embeddings,
RAG, AI answers, OCR) not started — do not build it unless asked.

## Architecture (Clean Architecture, acyclic)

Domain ← Application ← Infrastructure; Api = composition root (references Application, Infrastructure, Contracts);
Web (MVC/Razor) references **only Contracts** and talks to the API via `PortalApiClient` — never to PostgreSQL or file
storage. Business rules live in Application services/Domain, not controllers or views. API returns Contracts DTOs only.

## Stack

C# / .NET 9 (SDK 9.0.312 via global.json — keep net9.0; upgrade only on request), ASP.NET Core MVC + Web API,
EF Core 9 + Npgsql, PostgreSQL 17 (Docker Compose), ASP.NET Core Identity, MailKit (Gmail SMTP), PdfPig, Open XML SDK,
xUnit. Plain CSS design system, no front-end framework or build.

## Commands

```powershell
dotnet restore --configfile NuGet.Config; dotnet build --no-restore
$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build          # Docker required for Category=Database
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet ef migrations add <Name> --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api --output-dir Persistence/Migrations
dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet run --project src/SecurityPolicy.Api --launch-profile https   # https://localhost:7002
dotnet run --project src/SecurityPolicy.Web --launch-profile https   # https://localhost:7001
dotnet format whitespace --verify-no-changes
```

## Database conventions

Application DB `securitypolicy_app_db` (container `securitypolicy-postgres`, port 5433). Never touch `securitypolicy_db`,
never reset databases or delete volumes. Additive migrations only, never applied at startup; convert new migration
files to file-scoped namespaces. UTC `timestamptz`, enums as strings, explicit FKs/checks/indexes, documents and
versions are never deleted (archive instead).

## Security requirements

- Every document read path uses `DocumentAccessPolicy` (`FilterReadable` for queries, `Evaluate` for one document);
  unreadable → 404. Processing previews need Download level; employees see only coarse availability.
- Deny by default; administrator endpoints use the `Administrator` policy and services re-check the role.
- Uploaded files are untrusted: no client paths, checksum checks, limits, no DTD/external fetches, no execution.
- Never log or audit passwords, tokens, links with tokens, secrets or document/chunk text. Never print User Secrets.
- No real emails in tests (capturing sender) or verification (`Email__Enabled=false`). Use only fictional documents.
- Malware scanning is NOT implemented — never claim otherwise.
- Chunk text is the citation source of truth: never alter it or its offsets; context for embeddings goes through
  `EmbeddingInput`. Changing extraction/chunking rules means bumping `PipelineVersion`; never reprocess automatically.

## UI conventions

Follow `docs/design/design-system.md` (VirtuThinko red #C00020/#8A0017, charcoal sidebar, `site.css` tokens, partials
`_EmptyState`, `_Pagination`, `_SortHeader`, `_ProcessingActions`, `@Html.Badge`, `@Html.Icon`). CSP forbids inline
scripts and styles. Admin pages live in the `Admin` area. Untrusted text is rendered encoded (no `Html.Raw`).

## Testing conventions

Unit tests (no I/O) + integration tests with WebApplicationFactory and disposable PostgreSQL (`[DockerFact]`,
`Category=Database`), one fresh database per test class. Fictional documents from `tests/Shared/TestDocuments.cs`.
Do not weaken tests; a run that prints no results is not a pass.

## Git — mandatory

The owner handles all Git/GitHub. Never create branches, stage, commit, push or pull. Read-only git commands only.
Leave changes unstaged. Reference repos (VirtuThinko portals) are read-only.

## Key documentation

`README.md` · `docs/development/{project-handover,setup,phase-2-verification,phase-3-verification,phase-3-refinement,phase-3-production-readiness,document-processing-benchmark,document-processing-configuration}.md` ·
`docs/architecture/{architecture,authorization-model,authentication-flow,document-processing-pipeline,processing-job-queue,document-chunking}.md` ·
`docs/database/schema.md` · `docs/security/security-design.md` · `docs/design/design-system.md`

## Known production limitations

.NET 9 out of support; no malware scanning; in-process document parsers (isolate in production); no OCR; in-memory MVC
ticket store and email queue; no MFA; development secrets in User Secrets; database TLS, least-privilege roles,
backups, monitoring and dependency reviews outstanding. Do not claim production readiness.
