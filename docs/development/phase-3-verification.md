# Phase 3 verification report — 2026-11-29

> Refined on 2026-12-01 (pipeline 2.0): see [phase-3-refinement.md](phase-3-refinement.md) for the structure, chunking and
> citation changes, their verification and updated test totals. This report describes the original Phase 3 delivery.

Document processing and indexing pipeline. Every result below comes from commands, tests and runtime checks actually
run on 2026-11-29 on the development machine (Windows 11, .NET SDK 9.0.312, ASP.NET Core 9.0.14, Docker Engine
29.8.1, PostgreSQL 17). Baseline commit `796262c`; all changes are uncommitted in the working tree of `main`.

## A. Initial assessment

- **Repository:** `main`, clean working tree at `796262c` (Phase 2). Six production projects + two test projects,
  acyclic references, MVC with no database access — as documented.
- **Baseline:** restore OK; build 0 warnings / 0 errors; `SPI_REQUIRE_DOCKER=true dotnet test`: 60 unit + 76
  integration = **136 passed**, 0 failed, 0 skipped (the Phase 2 report's 134 plus the 2 post-acceptance web-flow
  tests). API and MVC started over HTTPS; `/health/live` and `/health/ready` 200; anonymous API 401.
- **Database:** `securitypolicy_app_db` with `InitialCreate` + `Phase2SecurityFoundation`; 2 users, 22 audit rows,
  0 documents. Legacy `securitypolicy_db`: 23 audit rows, 2 history rows (unchanged at the end).
- **Existing issues found:** none blocking. During Phase 3 testing a latent harness issue appeared (see §K).

## B. Architecture

See [document-processing-pipeline.md](../architecture/document-processing-pipeline.md) and
[processing-job-queue.md](../architecture/processing-job-queue.md). Uploads insert a Pending job in the same
transaction as the version; a `BackgroundService` in the API claims jobs from PostgreSQL (`FOR UPDATE SKIP LOCKED`,
single-statement claim, lease token + heartbeat, bounded concurrency), and the Application-layer `DocumentProcessor`
validates (checksum), extracts, normalizes, chunks and publishes atomically under a row lock with a lease re-check.
Crash recovery via lease expiry; graceful shutdown releases jobs without consuming attempts.

## C. Database

Migration `20261129124940_Phase3DocumentProcessing` (additive): `DocumentProcessingJobs`,
`DocumentProcessingResults`, `ExtractedContentBlocks`, `DocumentChunks` and the unique constraint
`AK_DocumentVersions_Id_DocumentId` (target of composite foreign keys that keep document/version/result/chunk
consistent). Check constraints, filtered unique indexes (one queued/running job per version, one active result per
version), claim/lease indexes. Details: [schema.md](../database/schema.md).

Applied to `securitypolicy_app_db` after a `pg_dump` backup (kept outside the repository in the session scratchpad;
see §M): history now lists all three migrations, `has-pending-model-changes` → "No changes", existing row counts
unchanged (2 users, 22 audit rows, 0 documents), `securitypolicy_db` untouched.

## D. PDF extraction — PdfPig 0.1.16 (Apache-2.0)

Latest stable release (newer builds are alpha); no known vulnerabilities reported by `dotnet list package --vulnerable`.
Features, heuristics and limitations: pipeline document. Tested: multi-page text PDF with page references and
headings (heading split from body by typography), numbers/punctuation, embedded-font Latin accents and an unshaped
Arabic line (logical order), image-only (RequiresOcr), mixed (pages needing OCR reported), encrypted
(PasswordProtected), corrupted (InvalidDocument), page and character limits, cancellation.
**Finding:** PdfPig's *document builder* cannot encode most accented characters with standard fonts (it wrote "é" so
that the reader decoded "Ø"); accented-text tests therefore use an embedded TrueType font and are skipped (with a
reason) on machines without one. Not verified: real-world Arabic PDFs, complex layouts.

## E. DOCX extraction — DocumentFormat.OpenXml 3.5.1 (MIT)

Tested: headings (styles, levels), paragraphs, list items, tables (rows, cells, indexes), structural references (no
page numbers), Arabic/mixed-direction text, empty document (NoExtractableText), corrupted package, DOCTYPE/external
entity (refused, secret file not read), external hyperlink and linked-image relationships (no network connection
made), archive entry, decompressed-size and compression-ratio limits, block and character limits.
Limitations: automatic numbering labels not reproduced; headers/footers/footnotes/comments excluded; nested tables
flattened.

## F. Normalization and chunking

Rules: [document-chunking.md](../architecture/document-chunking.md). NFC + targeted presentation-form mapping,
control/invisible/bidi-override removal, whitespace and newline normalization, paragraph preservation. Token counts are
labelled estimates (⌈len/4⌉ Latin, ⌈len/2.5⌉ other scripts, 1 per symbol). Chunking: sentence/row segments, target 500,
max 800, overlap 80 (whole sentences), heading-aware boundaries, deterministic, no empty chunks, no content loss, exact
offsets into the normalized text, SHA-256 per chunk.

## G. Processing lifecycle

Scheduling (upload/new version automatic; schedule/retry/reprocess by administrators), state machine and valid
transitions, retryable vs permanent failures, retry delay and attempt limit, pending-only cancellation, lease-based
crash recovery, restart recovery, graceful release, bounded backfill (current versions only by default, archived
skipped, no duplicates) — all covered by tests (§K) and runtime checks (§L).

## H. Versioning and citation readiness

Per-version jobs and results; generations per version; one active result per version; failed reprocessing keeps the
previous result active; new versions processed independently; archived documents excluded from retrieval.
`RetrievalQueries.RetrievableChunks` (Phase 4 integration point) returns only chunks of the active result of each
readable document's current version (tested). Chunks carry document, version, generation, pipeline, block range,
page range (PDF) or paragraph range (DOCX), section heading and path, offsets and hash; `CitationFormatter` renders
e.g. "Pages 1–2, Section “Fictional Password Management Policy”" or "Section “Fictional Access Control Policy”,
Paragraphs 1–8" (actual runtime outputs).

## I. Frontend

New: Administration → **Document processing** (live counts, backfill card, filters for search/status/file
type/category/current-vs-all versions, sorting, server-side paging, row actions), **Processing details** (state
alerts for pending/processing/failed/OCR-required/historical version/previous result still active, active result,
warnings, history, generations, version and latest-job panels, actions), **Extracted content** (bounded normalized-text
preview + paged structured blocks) and **Chunks** (paged chunk cards with source references and metadata).
Updated: sidebar link, administrator dashboard (four processing tiles + shortcut), document management list
(processing column), admin document details (per-version processing card with actions), employee document details
("Search readiness" badge only). Existing design system reused; three icons and a small CSS block added; no inline
styles/scripts; CSP unchanged.

**Browser verification (performed):** headless Google Chrome driven over the DevTools protocol, signed in as the
fictional runtime administrator. 11 pages at 1440 px and the four processing pages at 820 px (tablet) and 390 px
(mobile): no console errors, no CSP violations, no horizontal page overflow; screenshots reviewed visually. Issues
found and fixed during this review: chunk cards overflowed their card on mobile (grid `min-width`), the processing
history failure column wrapped into very tall rows, and the details-page action buttons were made outlined.
**Finding (environment, not Phase 3):** running the *unpublished* MVC build output with a non-Development environment
serves empty bodies for gzip-negotiated static assets (MapStaticAssets maps precompressed files that only exist after
`dotnet publish`). Visual Studio/Development is unaffected; production must deploy published output.
Not verified: hover/press motion, keyboard-only walkthrough, real tablets/phones, browsers other than Chrome.

## J. Security

Controls: [security-design.md](../security/security-design.md) (Phase 3 section). Authorization: Administrator policy +
service re-check on all processing endpoints; Download-level access policy for previews; employees get only coarse
availability for documents they can read. Remaining risks: in-process parsers (isolation needed in production), no
malware scanning, extracted text stored in plaintext like other DB data, superseded generations retained indefinitely.

## K. Automated tests

Command: `$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build` (TRX `tests/*/TestResults/phase3-final.trx`).

| Suite | Existing (Phase 1–2) | New (Phase 3) | Passed | Failed | Skipped |
| --- | ---: | ---: | ---: | ---: | ---: |
| Unit | 60 | 56 | 116 | 0 | 0 |
| Integration (isolated PostgreSQL) | 76 | 26 | 102 | 0 | 0 |
| **Total** | **136** | **82** | **218** | **0** | **0** |

Build: 0 warnings, 0 errors. `dotnet format whitespace --verify-no-changes`: clean.

New unit tests: normalization (10), token estimate, content assembly (offsets, hierarchy, limits), chunking (12:
short/long documents, maximum, overlap, determinism, sentence boundaries, surrogate-safe splitting, heading
boundaries, merging, page/paragraph references, Arabic, invalid options, citation formatting), job state machine (6
incl. retry limits, permanent failures, stale leases, recovery, cancellation), options validation, PDF extractor (9),
DOCX extractor (8). New integration tests: PDF and DOCX end-to-end, OCR-required, mixed PDF, permanent failures
(damaged/encrypted/empty), new-version independence + retrieval query, reprocessing generations without duplicate
active chunks, failed reprocess keeps previous result, archived documents, retry limit with a failing extractor,
durable pending jobs + list/summary/document-list status, 6 concurrent claimers, duplicate prevention (API and
database), lease expiry recovery and exhaustion, stale-worker protection and idempotency, cancellation, graceful
release, bounded backfill, restart recovery (two hosts on one database), authorization matrix (anonymous 401,
employee 403 on every processing endpoint), employee availability vs permissions, no storage identifiers/paths in
responses, MVC rendering with encoded hostile text + antiforgery + external return URL ignored, employee page access.

Test-infrastructure changes (no assertion of an existing test changed): the shared factories disable the worker by
default (Phase 3 tests enable it) and capture logs; `PortalApiFactory` now clears its test database's connection
pool on dispose — the larger suite otherwise exhausted the disposable server (`53300: too many clients`, 17 Phase 2
tests failed in the first full run, all passing after the fix); unit tests reference Infrastructure (extractors are
internal with `InternalsVisibleTo`) and share fictional document builders (`tests/Shared/TestDocuments.cs`).

## L. Runtime verification (real hosts, isolated data)

API and MVC were run from the build output on https://localhost:7002 / :7001 against a **disposable PostgreSQL 17
container** (random name, port and password), temporary storage/keys, `Email:Enabled=false`, no User Secrets loaded,
and a fictional administrator created with the CLI bootstrap. Fictional PDF/DOCX files were generated for the run.

- Migrations applied to the empty database (3 migrations, 19 tables). Bootstrap CREATED/VERIFIED.
- **Phase A (worker disabled), 8/8:** sign-in; anonymous processing endpoints 401; PDF upload via API; DOCX upload
  via the MVC form (antiforgery); 4 durable Pending jobs, `workerEnabled=false`; re-scheduling refused (409).
- **API restart with the worker enabled, Phase B 33/33:** all 4 queued jobs processed after restart (PDF 0.42 s);
  scanned PDF → RequiresOcr after 1 attempt; damaged PDF → Failed/InvalidDocument after 1 attempt; PDF result 3 pages,
  PdfPig 0.1.16, 8 blocks, 2 chunks; "3.2 Password Rotation" heading on page 2 and POL-SEC-007 on page 3; preview;
  chunks exact at offsets with page ranges; DOCX headings/list items/table rows without page numbers and
  paragraph-based citations; retry → generation 2 failed again (permanent); reprocess → generation 2 active,
  generation 1 superseded; new version v2 processed independently, v1 kept its result and is marked historical, v2
  content distinct; OCR-required document downloads with identical bytes; audit events for scheduled/started/
  completed/failed/ocr_required/retry/reprocess without document text; 11 MVC pages 200 with CSP and no inline
  style/script; extracted `<script>` text HTML-encoded; MVC POST without antiforgery 400.
- **Database invariants:** no version with more than one active result, no duplicate active chunk indexes, no chunk
  whose document differs from its version's document.
- **Crash recovery:** a queued job was put into Processing with an expired lease (simulated dead worker) and the API
  stopped; on restart it was recovered (`processing.recovered`, Pending), completed on attempt 2, generation 2 active.
- **Logs:** 0 error/critical entries in all host logs; no document text; the administrator password never logged.
- **Real environment:** after migrating `securitypolicy_app_db`, both hosts started with the normal `https` launch
  profiles: health live/ready 200, landing page Connected/Ready, worker started (0 errors/warnings), anonymous
  processing endpoint 401, OpenAPI lists the processing routes. No data was created in the real database.
- All processes started for verification were stopped, CLI build servers shut down, the disposable container
  removed; `securitypolicy-postgres` kept running.
- Self-inflicted issue (corrected): in the isolated run, two Windows paths in a shell variable file lost their
  backslashes, so that run's temporary storage/key folders were created in the repository root. They contained only
  the 5 fictional runtime files and a disposable key and were deleted; they were never staged.

## M. Manual steps for you

1. **Migration** — already applied to `securitypolicy_app_db`. On another machine: `$env:ASPNETCORE_ENVIRONMENT='Development';
   dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api`.
   The pre-migration backup is `%TEMP%\claude\…\scratchpad\securitypolicy_app_db-before-phase3.dump` (contains password
   hashes — delete it when no longer needed).
2. **Run** — Visual Studio: multiple startup projects SecurityPolicy.Api + SecurityPolicy.Web (profile `https`), or the
   two `dotnet run` commands in the README. Sign in at https://localhost:7001 as your administrator.
3. **PDF** — Administration → Document management → Upload document → a fictional multi-page text PDF (e.g. exported
   from Word with headings "1 Purpose", "3.2 Password Rotation"). Open Administration → Document processing: the
   version moves Pending → Completed within seconds (Refresh). Open *Details* → *Extracted content* (normalized text +
   blocks with page numbers) → *Chunks* (source references such as "Pages 1–2, Section …").
4. **DOCX** — upload a fictional Word file with Heading 1/2 styles, a bulleted list and a table. On *Extracted content*
   check block types (Heading/List item/Table row), heading levels, paragraph/table/row indexes and that no page
   numbers appear; chunk references read "Section …, Paragraphs x–y".
5. **Failed processing** — upload a password-protected PDF (Word/Acrobat "Encrypt with password"): status Failed,
   `PasswordProtected`, 1 attempt; the file still downloads; *Retry* creates generation 2.
6. **OCR required** — upload a scanned PDF or a PDF of an image only: status *Requires OCR*, no result, not retried.
7. **Reprocess** — on a completed version press *Reprocess*: generation 2 becomes active, generation 1 is listed as
   superseded in *Published generations*.
8. **New version** — upload v2 on the document page: the *Content processing* card shows v2 processing and v1 keeping
   its own result.
9. **Existing documents** — if you uploaded documents before Phase 3, use *Process existing documents* (batch size,
   current versions only). Only process documents you are allowed to process.
10. **Permissions** — as an employee: no *Document processing* link, `/Admin/Processing` → Access denied, the document
    page shows only "Search readiness"; a Restricted document without a grant stays invisible.
11. **UI review** — check the processing pages at desktop, ≈ 800 px and ≈ 390 px in your browser (dev tools), including
    keyboard focus on the action buttons and confirmation dialogs.
12. **Optional config** — see [document-processing-configuration.md](document-processing-configuration.md); set
    `DocumentProcessing:Enabled=false` to pause processing without affecting uploads.

## N. File changes

Added — Domain `Processing/DocumentProcessing.cs`; Contracts `Processing/ProcessingContracts.cs`; Application
`Processing/` (`ProcessingOptions`, `ExtractionModels`, `TextNormalizer` (+`TokenEstimator`), `ContentAssembler`,
`DocumentChunker`, `ProcessingAbstractions` (+`CitationFormatter`, `RetrievalQueries`), `DocumentProcessor`,
`ProcessingService`); Infrastructure `Processing/` (`PdfTextExtractor`, `DocxTextExtractor`, `ProcessingQueue`,
`DocumentProcessingWorker`), `Persistence/Configurations/ProcessingConfigurations.cs`, migration
`20261129124940_Phase3DocumentProcessing` (+ Designer); Api `Controllers/ProcessingController.cs`; Web
`Areas/Admin/Controllers/ProcessingController.cs`, `Areas/Admin/Views/Processing/{Index,Details,Content,Chunks}.cshtml`,
`Views/Shared/_ProcessingActions.cshtml`, `ViewModels/ProcessingViewModels.cs`; tests `tests/Shared/TestDocuments.cs`,
`tests/SecurityPolicy.UnitTests/Phase3/*`, `tests/SecurityPolicy.IntegrationTests/Phase3/*`; docs listed in README,
`CLAUDE.md`, `docs/development/project-handover.md`.

Modified — Domain `AuditLog.cs` (action codes); Contracts (optional `ProcessingStatus`, `Processing` summary, error
codes); Application `Abstractions.cs` (DbSets, ChangeTracker), `DependencyInjection.cs`, `DocumentService.cs`
(job in upload transaction, admin list status, dashboard summary); Infrastructure `DependencyInjection.cs`,
`ApplicationDbContext.cs`, model snapshot, csproj (packages); Api `Program.cs` (worker), `DocumentsController.cs`
(availability), `appsettings.json` (`DocumentProcessing` section); Web API client, admin/workspace controllers, view
models, layout, dashboard, document list/details views, `UiHelpers.cs`, view imports, `site.css`, `icons.svg`; tests
`ApiFactory.cs`, `Phase2/TestHarness.cs`, both test csproj files; docs README, schema, security design, architecture,
authorization model, design system.

Removed — none. New packages: `PdfPig` 0.1.16, `DocumentFormat.OpenXml` 3.5.1 (+ `DocumentFormat.OpenXml.Framework`,
`System.IO.Packaging` 8.0.1 transitively). Configuration outside the repository: none changed (User Secrets and Gmail
settings untouched); database `securitypolicy_app_db` migrated.

## O. Git

No branches created, nothing staged, no commits, no pushes, no pulls, no remote changes. Only read-only Git commands
were used. All Phase 3 changes are unstaged in the working tree.

## P. Remaining issues and limitations

- OCR not implemented (detection only); scanned pages produce RequiresOcr / warnings.
- PDF headings and reading order are heuristic; real-world Arabic PDFs, complex multi-column/table layouts and
  right-to-left reading order are unverified; PDF headers/footers are not de-duplicated; PDF hyphenation not undone.
- DOCX: automatic numbering labels, headers/footers, footnotes, comments not extracted; nested tables flattened.
- Token counts are estimates; Phase 4 must use the embedding model's tokenizer.
- Parsers run in-process (production: isolate with resource limits); malware scanning still missing.
- Superseded generations are retained indefinitely (no retention job); extracted text is plaintext in PostgreSQL.
- Running jobs cannot be cancelled (pending only, by design). Multi-instance workers are designed for but untested.
- ProblemDetails from controllers with `[Produces("application/json")]` are served as `application/json` (existing
  convention, unchanged).
- Unpublished build output in non-Development environments serves empty gzip static assets (deploy published output).
- Browser verification used headless Chrome only; motion, keyboard-only use and other browsers not verified.
- From earlier phases (unchanged): .NET 9 out of support, no MFA, in-memory MVC ticket store and email queue,
  production secret management/TLS/backups/monitoring outstanding.

## Q. Verdict

**PHASE 3 COMPLETE** — all scoped functionality is implemented and verified by 218 passing automated tests (0 failed,
0 skipped), 41 isolated runtime checks plus database-invariant, log and crash-recovery checks, a successful migration
and startup on the real development database, and headless-browser rendering at three widths. The limitations in §P
are documented scope boundaries or production requirements, not unverified Phase 3 acceptance criteria.
