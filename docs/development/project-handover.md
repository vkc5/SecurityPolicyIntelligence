# Project handover (updated 2026-12-20, Hybrid AI)

> Hybrid AI (2026-12-20): Local / Hybrid (DeepSeek) answer generation — start with [hybrid-ai-integration-handover.md](hybrid-ai-integration-handover.md). Migration `HybridAiProviders` applied to the development database 2026-12-20 (verified backup); real DeepSeek smoke test passed.
> Phase 6 (testing and evaluation): start with [phase-6-handover.md](phase-6-handover.md) and [phase-6-owner-acceptance-guide.md](phase-6-owner-acceptance-guide.md).
> Phase 5: [phase-5-handover.md](phase-5-handover.md) (owner procedure, migration `Phase5SecurityAndFeatures`, backlog). Phase 4 final: [phase-4-final-handover.md](phase-4-final-handover.md). Sections below describe earlier phases.

Read this first in a new session, then `CLAUDE.md`. It summarises state; details live in the linked documents.

## Where things stand

| Phase | State | Evidence |
| --- | --- | --- |
| 1 Foundation (solution, PostgreSQL, health, MVC↔API) | Complete | [verification.md](verification.md) |
| 2 Identity, users, documents, permissions, audit, design system | Implemented; owner completed manual acceptance (Gmail delivery confirmed by the owner) | [phase-2-verification.md](phase-2-verification.md) |
| 3 Document processing and indexing | Implemented; owner tested most of it manually | [phase-3-verification.md](phase-3-verification.md) |
| 3 refinement (pipeline 2.0: structure, chunking, citations) | Implemented and verified (267 tests, runtime + browser checks); awaiting the owner's manual acceptance | [phase-3-refinement.md](phase-3-refinement.md) |
| 4 Local AI, embeddings, hybrid retrieval, RAG answers with citations, conversations | Implemented 2026-12-01; awaiting owner acceptance; live-DB migration is an owner step | [phase-4-handover.md](phase-4-handover.md) |
| 4 final (publication identifiers, local OCR, attribution, pipeline `spi-pipeline-3.0`) | Implemented 2026-12-03 and rehearsed on a disposable copy; awaiting owner migration, reprocessing and acceptance | [phase-4-final-handover.md](phase-4-final-handover.md) |
| 5 Security hardening, optional TOTP MFA, version comparison, advanced search, notifications, bookmarks, dashboards, administrator AI evaluation | Implemented 2026-12-04, migration rehearsed on a disposable copy (not applied); **not accepted** — owner migration and manual acceptance pending; 5.4, 5.6, 5.13–5.15 deferred | [phase-5-handover.md](phase-5-handover.md) |
| 6 System testing and evaluation (CI fix, regression, real-model evaluation, security, performance, reliability, browser) | Completed 2026-12-13, **not accepted**; 6 defects fixed (unstaged); GitHub Actions verification and manual acceptance pending | [phase-6-handover.md](phase-6-handover.md) |
| Hybrid AI (Local / Hybrid mode, DeepSeek generation, budget, usage, provider labels) | Implemented 2026-12-20, **not accepted**; migration applied (backup verified, data unchanged); minimal real DeepSeek smoke test passed | [hybrid-ai-integration-handover.md](hybrid-ai-integration-handover.md) |

All Phase 3 work is **uncommitted** on `main`; the owner commits and pushes.

## What Phase 3 added (one paragraph)

Each uploaded version gets a durable job in `DocumentProcessingJobs` (same transaction as the upload). The API hosts
`DocumentProcessingWorker`, which claims jobs from PostgreSQL with leases, and `DocumentProcessor` validates the stored
file's checksum, extracts text (PdfPig / Open XML SDK), normalizes it, builds heading-aware chunks with offsets, pages or
paragraph indexes, and publishes a new **generation** atomically (`DocumentProcessingResults`, `ExtractedContentBlocks`,
`DocumentChunks`). Administrators manage it under Administration → Document processing. See
[pipeline](../architecture/document-processing-pipeline.md), [queue](../architecture/processing-job-queue.md),
[chunking](../architecture/document-chunking.md), [configuration](document-processing-configuration.md).

## Environment facts (this machine)

- Compose container `securitypolicy-postgres` (127.0.0.1:5433). Application database **`securitypolicy_app_db`**
  (migrations: InitialCreate, Phase2SecurityFoundation, Phase3DocumentProcessing, Phase3RefinementStructure). Legacy `securitypolicy_db` holds
  data from an abandoned attempt — never modify it.
- API User Secrets (`securitypolicy-api-development`) hold the connection string and Gmail settings — never print or
  change them. `.env` is restored. Private document storage: `%LOCALAPPDATA%\SecurityPolicyIntelligence\documents`.
- Pre-Phase-3 and pre-refinement `pg_dump` backups of the application database are in the session's temp scratchpad
  (they contain password hashes); the owner may delete them. Existing results there are pipeline 1.0 until reprocessed.

## How to verify quickly

```powershell
dotnet build --no-restore
$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build     # 161 unit + 106 integration, all must pass
```

Integration tests use disposable PostgreSQL containers; the worker is off by default in test factories and enabled
per Phase 3 test class. For runtime checks, Phase 2/3 used a disposable container, temp storage, `Email__Enabled=false`
and a fictional administrator via `bootstrap-admin` — never the owner's accounts or real documents.

## Gotchas learned

- File-writing tools in this environment may turn `\uXXXX` escapes into raw characters: use `(char)0x…` constants
  (see `Chars` in `TextNormalizer.cs`) instead of `\u` escapes in C#.
- Some project files use CRLF; prefer structured edits over regex replacements on them.
- PdfPig's document *builder* cannot encode most accents with standard fonts; tests use an embedded TrueType font.
- Run the MVC host in Development (or from `dotnet publish` output) — the unpublished build output in another
  environment serves empty gzip static assets.
- Many integration tests: `PortalApiFactory` clears its database's Npgsql pool on dispose to avoid exhausting the
  disposable server's connection limit.
- Stop hosts you start and run `dotnet build-server shutdown` so Visual Studio builds are not blocked.
- `section` is a Razor keyword: do not use it as a loop variable in views. Razor encodes “ ” – as `&#x201C;` etc., so
  string checks against rendered HTML must use the encoded form.
- Windows PowerShell 5.1: curly quotes are string delimiters and `>` is not binary-safe (use `pg_dump -f` in the
  container + `docker cp` for backups).
- The fixtures in `tests/Shared/PolicyFixtures.cs` reproduce the owner's manual-test layouts; use them to compare
  pipeline output before/after a change (see phase-3-refinement.md).

## Next phase (4) starting points

`RetrievalQueries.RetrievableChunks` (access-filtered, current version, active result), `RetrievalQueries.SectionBlocks`
(parent sections), `DocumentChunk.Structure` + `CitationFormatter.SectionReference` (per-section citations),
`EmbeddingInput` (context header + hash; never alter chunk text), chunk `ContentHash`/offsets for citation verification, `PipelineVersion` for re-indexing, and the documented need to use the
embedding model's tokenizer, treat document text as prompt-injection input, and re-check `DocumentAccessPolicy` when
serving citations. pgvector/embeddings are not yet in the schema.

## Phase 3 refinement (pipeline 2.0) in one paragraph

PDF extraction detects the title and uses one heading-level scale, removes page numbers and repeated running
headers/footers (first occurrence kept), keeps metadata lines apart and restores right-to-left text to reading order;
DOCX extraction treats the Title style as the root, reconstructs Word automatic numbering, flags table header rows and
places footnotes after their paragraph. Chunking no longer combines unrelated top-level sections, keeps related
subsections, small tables, list introductions and qualifiers together, and overlaps only within a section. Every chunk
stores `Structure` (jsonb: all covered sections and tables with exact offsets) and cites every section it contains.
`EmbeddingInput` builds the Phase 4 context header on demand; `RetrievalQueries.SectionBlocks` gives parent sections.
Results of pipeline 1.0 stay valid and are reprocessed only on request ("Reprocess batch"). Details:
[phase-3-refinement.md](phase-3-refinement.md), [chunking](../architecture/document-chunking.md).

## Pipeline 2.1 (2026-12-01)

Fixed the owner's two findings (end marker with identifier, inline metadata fields) and hardened PDF extraction on real
framework PDFs (NIST SP 800-53, CSF 2.0): detached numbers/IDs/bullets joined by position, side-margin and chapter
running headers, table header cells, stable levels, PDF table rows, dot leaders. No schema change. Tests 215 unit + 107
integration. Opt-in benchmark: `tests/SecurityPolicy.Benchmarks` — see
[document-processing-benchmark.md](document-processing-benchmark.md) and
[phase-3-production-readiness.md](phase-3-production-readiness.md). Owner documents remain 2.0 until reprocessed.
