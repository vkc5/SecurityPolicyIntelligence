# Phase 4 plan — local AI, hybrid retrieval and grounded answers

Created 2026-12-01, status updated 2026-12-01: milestones 4.0–4.12 implemented (live-database migration pending as an owner step). Living document: decisions here are kept in sync with [phase-4-progress.md](phase-4-progress.md)
(milestone log) and [phase-4-handover.md](phase-4-handover.md) (resume point).

## Owner decisions (2026-12-01)

| Topic | Decision |
| --- | --- |
| AI providers | **Fully local.** No external API keys, paid services, or automatic fallback to external providers. Claude/OpenAI/others must be pluggable later without changing the RAG pipeline. |
| Embeddings | **BGE-M3** (multilingual EN/AR, 1024 dimensions, 8,192-token input) on the local GPU. |
| Generation | **Ollama** runtime; model chosen by measured local evaluation (Qwen 3.5, Gemma 4, Qwen 3 candidates) for EN/AR, grounding, JSON output, latency and VRAM. |
| pgvector | Switch the live container to `pgvector/pgvector:pg17-trixie` (same PostgreSQL 17.12 Debian trixie build) **after** a verified backup, reusing the existing volume. |
| Local requests | Local inference needs no per-request approval. No document content may be transmitted externally. |

## Baseline (verified 2026-12-01, before any Phase 4 change)

- Git: `main` clean at `90cd217` (Phase 3 committed by the owner). All Phase 4 changes are new, uncommitted work.
- SDK 9.0.312 (global.json), .NET 9 (out of Microsoft support — documented limitation, no migration in Phase 4).
- Build: 0 warnings, 0 errors. Tests: **215 unit + 107 integration = 322 passed, 0 failed, 0 skipped**.
- Live DB: container `securitypolicy-postgres` (`postgres:17`, PostgreSQL 17.12, Debian trixie), volume
  `securitypolicy_postgres_data`, application database `securitypolicy_app_db`; extensions available: `pg_trgm`,
  `unaccent`; **pgvector not installed**. Text-search configurations include `simple`, `english`, `arabic`.
- Hardware: Ryzen 9 9900X (24 threads), 62 GiB RAM, RTX 5070 12 GiB (≈ 2.9 GiB used by the desktop); Docker GPU
  passthrough works (driver 610.88, CUDA compute 12.0).

## Architecture (fits the existing Clean Architecture)

```
Web (MVC) ──HTTP──► Api ──► Application (RAG orchestration, retrieval, indexing, citations, conversations)
                         └► Infrastructure (EF Core + pgvector SQL, Ollama HTTP providers, workers)
Ollama (Docker, loopback) ◄── Infrastructure only.  PostgreSQL + pgvector ◄── Infrastructure only.
```

- **Provider abstractions (Application):** `IEmbeddingProvider`, `IChatCompletionProvider`, `ITokenBudget`
  (model-aware limits). Implementations: Ollama (default), deterministic fakes (tests only; the API refuses to start
  with a fake provider outside the Testing environment). A hosted provider is one new class + configuration.
- **Embedding space key** `provider/model/dimensions` (e.g. `ollama/bge-m3/1024`) is stored on every vector; vectors
  of different spaces are never compared. Model change = new space, controlled re-index, old vectors kept.
- **Indexing:** durable `EmbeddingJobs` (same lease/queue pattern as Phase 3) per (processing result, space). Jobs are
  created atomically when a result is published (configurable) and by administrators (single, batch, re-index,
  retry, cancel). Idempotent: unique active job per result/space, unique vector per chunk/space, reuse of vectors with
  an identical embedding-input hash.
- **Retrieval (hybrid):** the authorized scope (documents readable by the caller, current version, active result) is
  resolved once with `DocumentAccessPolicy`; every search (vector, full-text, exact identifier, neighbours) is
  restricted to that result set in SQL. Fusion by weighted Reciprocal Rank Fusion; noise down-ranking (contents
  pages, front matter) unless the question asks for it; neighbour expansion inside the same section; token-budgeted
  context selection.
- **Vector search:** exact cosine search when the authorized chunk count is small; HNSW (+ pgvector 0.8 iterative
  scan) above a threshold, with an exact fallback if too few authorized results come back. Measured.
- **Answers:** structured JSON (Ollama `format` = JSON schema), evidence passed as JSON data with server-generated
  ids (`S1…Sn`), server-side validation of every citation (exists, was in context, still authorized, offsets and
  excerpt match the stored chunk) and a deterministic support check (numbers/identifiers/content overlap); one
  bounded correction attempt, otherwise an insufficient-evidence response. Never fabricated replacement citations.
- **Conversations:** owner-only; bounded follow-up context; historical answers whose sources became inaccessible
  are hidden; configurable retention.
- **UI:** MVC "AI Assistant" (employees) and Administration → AI & indexing + Retrieval diagnostics (administrators).

## Milestones

| # | Milestone | Exit criteria |
| --- | --- | --- |
| 4.0 | Baseline, plan, local AI runtime | baseline recorded; Ollama + GPU verified; models pulled |
| 4.1 | AI options + providers (Ollama, fakes) | validated options; availability status; unit tests |
| 4.2 | Schema: pgvector, embeddings, jobs, conversations | migration tested on disposable pgvector DB; tests use pgvector image |
| 4.3 | Embedding indexing pipeline + worker + admin API | idempotent, recoverable, rate-limited; integration tests |
| 4.4 | Hybrid retrieval + diagnostics | permission-aware; exact IDs; fusion; tests |
| 4.5 | Retrieval evaluation (≥ 100 labelled questions) | measured lexical vs vector vs hybrid; settings justified |
| 4.6 | RAG orchestration + structured answers | validation, insufficient evidence, conflicts, placeholders |
| 4.7 | Citation validation + evidence preview | server-side checks; revocation behaviour |
| 4.8 | AI security | injection tests, XSS-safe rendering, limits |
| 4.9 | Conversations | ownership, retention, follow-ups |
| 4.10 | UI (assistant + admin) | CSP-safe, accessible, RTL |
| 4.11 | Observability, benchmarks | audit events, usage, latency p50/p95/p99 |
| 4.12 | Tests, live DB switch, docs, final verification | all tests pass; handover complete |

## Out of scope / not changed

Phase 3 chunk settings (500/800/80/12) unless retrieval evaluation proves a need; OCR; framework upgrade; external
AI providers; answer caching (deferred unless safe invalidation is demonstrated).
