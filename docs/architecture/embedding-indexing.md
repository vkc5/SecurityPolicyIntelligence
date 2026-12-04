# Embedding indexing (Phase 4)

## Data model

| Table | Purpose | Key constraints |
| --- | --- | --- |
| `EmbeddingJobs` | Durable unit of work: embed every chunk of one processing result in one embedding space | Composite FK to the result (Id, VersionId, DocumentId); **unique active job per (ResultId, EmbeddingSpace)** (Pending/Running); lease check (Running ⇒ token + expiry); Completed ⇒ EmbeddedCount = ChunkCount and a 64-hex context fingerprint |
| `ChunkEmbeddings` | One vector per chunk and space | **Unique (ChunkId, EmbeddingSpace)**; FK to the chunk (cascade) and the result; `vector_dims(Vector) = Dimensions`; SHA-256 checks on ContentHash, ContextHash, InputHash; no chunk text stored |

The embedding space is `provider/model/dimensions` (`ollama/bge-m3/1024`). Vectors of different spaces are never
compared: every search filters on the space, and the partial HNSW index exists only for the default space
(`IX_ChunkEmbeddings_Hnsw_ollama_bge_m3_1024`, cosine, m=16, ef_construction=64). Other spaces work with exact search
until an equivalent index is added by migration.

## Embedding input (unchanged Phase 3 concepts)

Original file → extracted/normalized text → **chunk text (citation source of truth, never altered)** → context header
(`EmbeddingInput.Header`: document title, declared identifier, category, *system version* with the *declared version* in
parentheses, section paths, table column headers) → embedding input = header + blank line + chunk text. Generated
metadata never enters the chunk text and is never cited. Hashes: ContentHash (chunk text), ContextHash (header),
InputHash (complete input).

## Lifecycle

| Event | What happens |
| --- | --- |
| Upload / new version / reprocessing publishes a result | `DocumentProcessor.PublishAsync` inserts a `Published` job **in the same transaction** (if `Ai:Enabled` and `AutoIndexPublishedResults`) |
| Documents processed before Phase 4 | Administration → AI and indexing → "Index missing" (bounded batches); never automatic |
| Title / category / declared metadata changed | The job's context fingerprint differs → state **Outdated** → "Re-index outdated" replaces the affected vectors |
| New generation with identical chunks | Vectors with the same InputHash are **copied** (no provider call; measured: reprocessing reused 100 %) |
| Archived document | Excluded from retrieval scope immediately; vectors kept |
| Permission change | No re-embedding: authorization is evaluated at query time |
| Embedding model change | New space key; old vectors stay untouched; re-index all versions; queries use only the configured space |
| Superseded generation / older version | Vectors kept for history; never in scope (only the active result of the current version is searchable) |

**Consistency:** the scope is always "current version → active result". When a new version is uploaded it immediately
becomes current, so the previous version disappears from answers; until the new version is processed and indexed, the
document is answered only from keyword/identifier search of the new version (once processed) or not at all — an older
version is never presented as current. A reprocessed generation replaces the previous one atomically (Phase 3); its
vectors appear as the job runs (keyword search covers the gap).

## Job execution (`EmbeddingIndexer`)

Resumable and idempotent: chunks whose stored InputHash equals the current input are skipped; stale vectors are
deleted and rebuilt; identical inputs anywhere in the space are copied; batches (`Ai:Embedding:BatchSize`, 16) are
written and progress is reported with a lease renewal; completion re-counts vectors under a row lock. Failures map to
sanitized codes (ProviderUnavailable, RateLimited, Timeout, Rejected, InvalidResponse, DimensionMismatch, InputTooLong,
SourceUnavailable, DatabaseFailure, Interrupted, Disabled); transient ones retry with exponential back-off + 20 % jitter
up to `MaximumAttempts` (5), the rest fail immediately — no infinite loops.

## Worker and queue

`EmbeddingIndexingWorker` (API host) mirrors the Phase 3 worker: `FOR UPDATE SKIP LOCKED` claims, lease heartbeat
(lease 180 s), recovery of expired leases (→ Pending with `Interrupted`, or Failed when attempts are exhausted), graceful
hand-back on shutdown, wake-up signal on new jobs, bounded concurrency (1 by default: one GPU). Cancelling a running job
takes effect at the worker's next progress report or heartbeat.

## Measured (RTX 5070)

NIST SP 800-53 (1,158 chunks, 420,080 BGE-M3 tokens): 19.5 s ≈ 59 chunks/s ≈ 21,500 tokens/s. Whole evaluation corpus
(1,276 chunks): 30.6 s job time. Storage: 18.6 MB for 1,276 vectors with indexes (≈ 14.6 KB per chunk).
