# Document-processing configuration

Section `DocumentProcessing` in `src/SecurityPolicy.Api/appsettings.json` (no secrets). Bound to
`DocumentProcessingOptions` and validated at startup by `DocumentProcessingOptionsValidator`: an invalid value stops
the API with a clear message instead of allowing unbounded processing or invalid chunk sizes. Override per environment
with environment variables, e.g. `DocumentProcessing__Enabled=false`.

| Key | Default | Allowed | Rationale |
| --- | ---: | --- | --- |
| `Enabled` | `true` | bool | Runs the background worker. `false` keeps uploads working and leaves jobs Pending (durable). |
| `ScheduleOnUpload` | `true` | bool | New uploads/versions get a job automatically. Existing (Phase 2) versions are only processed by backfill. |
| `PollIntervalSeconds` | 5 | 1–300 | Idle polling; uploads wake the worker immediately via an in-process signal. |
| `MaximumConcurrentJobs` | 2 | 1–8 | Bounded CPU/memory per API instance. |
| `MaximumAttempts` | 3 | 1–10 | Per job, retryable failures only. Permanent failures stop after 1. |
| `RetryDelaySeconds` | 30 | 1–3600 | Linear back-off: attempt n waits n × value. |
| `LeaseDurationSeconds` | 120 | 15–3600, ≥ poll | Crash-recovery window; renewed every third of it while working. |
| `ExtractionTimeoutSeconds` | 60 | 1–1800 | Per extraction; ample for ≤ 25 MiB files. |
| `MaximumFileBytes` | 26 214 400 (25 MiB) | 1 KiB–200 MiB | Above the 10 MiB upload limit so every accepted upload is processable. |
| `MaximumExtractedCharacters` | 2 000 000 | 1 000–20 000 000 | ≈ 1 000 dense pages; bounds memory and row sizes. |
| `MaximumPdfPages` | 1 000 | 1–10 000 | |
| `MaximumContentBlocks` | 20 000 | 10–200 000 | Bounds rows per result. |
| `MaximumArchiveEntries` | 1 000 | 10–10 000 | DOCX ZIP entries (normal documents have < 50). |
| `MaximumDecompressedBytes` | 104 857 600 (100 MiB) | 1 MiB–1 GiB | DOCX archive-bomb limit (compression ratio > 200:1 is also refused). |
| `ChunkTargetTokens` | 500 | 50–4 000 | Typical retrieval chunk size; estimates, see document-chunking.md. |
| `ChunkMaximumTokens` | 800 | 50–8 000, ≥ target | Hard cap per chunk. |
| `ChunkOverlapTokens` | 80 | 0–1 000, ≤ target/2 | Context continuity between chunks, only within one section. |
| `ChunkMinimumTokens` | 12 | 0–500, ≤ target/2 | Pipeline 2.0: a section with less text (≈ one short sentence) is merged with a neighbour instead of becoming a fragment. 0 disables merging of fragments. |
| `BackfillMaximumBatchSize` | 500 | 1–5 000 | Upper bound of one backfill request (UI limits to 500). |
| `PipelineVersion` | `spi-pipeline-2.1` | ≤ 40 chars | Stored on jobs, results and chunks. Change it when extraction/normalization/chunking rules change. Results of other versions are reported as "Older pipeline" and reprocessed only on request (per version or "Reprocess batch"). |

Changing chunk sizes or the pipeline affects only new generations; reprocess versions to apply it (the previous
generation stays active until the new one completes). Integration tests set `Enabled=false` by default and enable the
worker per test class; they also shorten polling and retry delays.
