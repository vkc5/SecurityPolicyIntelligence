# Phase 4 verification (2026-12-01)

## Automated

| Check | Command | Result |
| --- | --- | --- |
| Restore / build | `dotnet restore --configfile NuGet.Config; dotnet build --no-restore` | 0 warnings, 0 errors (11 projects incl. new `SecurityPolicy.Evaluation`) |
| Tests | `$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build` | **Unit 291 passed** (215 existing + 76 new), **integration 126 passed** (107 existing + 19 new), 0 failed, 0 skipped |
| Formatting | `dotnet format whitespace --verify-no-changes` | clean |
| Packages | `dotnet list package --vulnerable --include-transitive` | no vulnerable packages in any project; new package: `Pgvector.EntityFrameworkCore` 0.3.0 (→ Pgvector 0.3.2) |
| Migration | applied to two restored copies of the live DB + every test database | 2.3–2.5 s, all counts unchanged, extensions and indexes present |

New integration tests (pgvector test containers, deterministic test providers): scenarios A (upload → process → index
→ answer → verified citation, audit without content), B (restricted document, other users' conversations/citations/
diagnostics), C (new version supersedes old evidence), D (no invented answers), E (document instructions stay data;
invented citation ids and unsupported values refused after one correction; HTML stays text), F (revocation hides
history and blocks new answers), H (embedding and generation outages, recovery without duplicates), archived
documents, conversation ownership/rename/delete/feedback/validation, per-user rate limit, AI disabled, admin-only
endpoints without endpoint disclosure, stale-context re-indexing after a rename, vector reuse after reprocessing,
diagnostics scores, duplicate-job refusal, cancel/retry, expired-lease recovery, bounded batches, MVC → API flows
(answer rendering, source page, XSS encoding, admin pages).

Changed existing test code (no assertion weakened): disposable PostgreSQL image `postgres:17` → `pgvector/pgvector:pg17-trixie`
(test harness and benchmark tool); the two hand-built `DbContext` options in `DatabaseTests` add `UseVector()`.

## Evaluation (local models, fictional + public documents)

See [phase-4-retrieval-evaluation.md](phase-4-retrieval-evaluation.md): held-out hybrid Hit@5 97.1 %, MRR 0.850,
identifiers 16/16, 0 unauthorized and 0 superseded chunks; final RAG run 105/112, 0 forbidden content, 112/112
citations resolvable, p50 1.4 s.

## Runtime checks performed

- Ollama in Docker with GPU: `inference compute … CUDA compute=12.0 RTX 5070`; `ollama ps` → 100 % GPU.
- `scripts\Initialize-LocalAi.ps1`: runtime up, models present, 1,024-dimension probe, pgvector 0.8.7 detected.
- The real API pipeline (in-process host, HTTPS endpoints, real Ollama) answered 112 × 5 evaluation runs.

## Not verified

- **Browser verification** of the new pages (only server-rendered HTML was checked by tests).
- **Live database migration** (blocked for the agent; owner step) and therefore the running application against the
  owner's data, including indexing of the owner's 6 documents.
- Approximate (HNSW) recall with real embeddings at > 50,000 vectors (only synthetic vectors measured).
- Load with several concurrent users (generation is serialized; queueing measured only implicitly).
- Benchmarks at 100/500/1,000 documents (not run; indexing throughput measured on NIST: 59 chunks/s).
- Real-provider smoke tests for hosted providers (none configured, by decision).

## Refinement verification (2026-12-02)

| Check | Result |
| --- | --- |
| Build | 0 warnings, 0 errors |
| Unit tests | **338 passed** (291 + 47 new), 0 failed, 0 skipped |
| Integration tests (`SPI_REQUIRE_DOCKER=true`) | **135 passed** (126 + 9 new), 0 failed, 0 skipped — run before a final whitespace-only `dotnet format` of four files; unit tests re-run after it |
| Formatting | `dotnet format whitespace --verify-no-changes` clean |
| Packages | no vulnerable packages; no new package (browser automation used `playwright-core` in a scratch folder, not in the repository) |
| Browser (Playwright + Edge, isolated evaluation database) | before/after screenshots and metrics in `phase-4-refinement-screenshots/`; 0 console errors |
| Evaluation | conversations 83/86 (held-out 65/67, baseline 45/67); original 103/112 (held-out 74/80, baseline 75/80); details in [phase-4-refinement-report.md](phase-4-refinement-report.md) |
| Development database | read only (one `pg_dump`); replays ran on a disposable copy |
