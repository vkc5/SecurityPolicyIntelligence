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
| `PipelineVersion` | `spi-pipeline-2.3` | ≤ 40 chars | Stored on jobs, results and chunks. Change it when extraction/normalization/chunking rules change. Results of other versions are reported as "Older pipeline" and reprocessed only on request (per version or "Reprocess batch"). |

Changing chunk sizes or the pipeline affects only new generations; reprocess versions to apply it (the previous
generation stays active until the new one completes). Integration tests set `Enabled=false` by default and enable the
worker per test class; they also shorten polling and retry delays.

## Development overrides for real-world publications (2026-12-02)

Measured with the application's own extractor on the 108 files of the Phase 4 real-world dataset
(`tests/SecurityPolicy.Benchmarks -- --profile <folder>`; see `phase-4-real-world-dataset-report.md`). The PDF
extractor applies `MaximumContentBlocks` to **candidate** blocks *before* repeated headers, footers and page numbers are
removed, so long publications need more headroom than their final block count suggests.

| Setting | Default (production) | Development (`appsettings.Development.json`) | Evidence |
| --- | --- | --- | --- |
| `MaximumContentBlocks` | 20 000 | **50 000** | NIST SP 800-53A Rev. 5 (733 pages): 17 417 blocks after furniture removal, > 20 000 candidates → `ProcessingLimitExceeded`. 50 000 ≈ 2.9× the largest measured document; pages stay capped at 1 000. |
| `MaximumExtractedCharacters` | 2 000 000 | **4 000 000** | SP 800-53A: 1 761 636 characters (88 % of the old limit). |
| `MaximumFileBytes` | 25 MiB | **50 MiB** | Equal to the development upload limit (`Documents:MaxUploadBytes` 50 MiB), so an accepted upload is never refused by processing. |
| `MaximumPdfPages` | 1 000 | unchanged | Largest dataset document: 733 pages. |
| `ExtractionTimeoutSeconds` | 60 | unchanged | Largest extraction 7.5–7.9 s (8× headroom). |
| `LeaseDurationSeconds` | 120 | unchanged | Renewed by the worker heartbeat; only a debugger pause of the whole process lets it expire. |

Memory: SP 800-53A peaks at ≈ 1.6 GiB working set in a separate profiling process (≈ 5.3 GiB allocated in total
during the run); a 7-page document ≈ 90 MiB. With `MaximumConcurrentJobs` = 2 plan ≥ 4 GiB for the API host when
processing several large standards at once. Production defaults were not changed; raising them for production should
come with that sizing.

### Other real-world findings (2026-12-02)

- **Supplementary-plane characters.** ENISA's pseudonymisation reports (2019, 2021) and NIST IR 8053 contain
  mathematical italic letters (U+1D400 block). `DocumentChunk.CharacterCount` used `string.Length` (UTF-16 units) while
  `CK_DocumentChunks_Text` compares it with PostgreSQL `length()` (code points), so these documents failed with
  `DatabaseFailure` after every attempt. `CharacterCount` now counts code points; text and offsets are unchanged
  (no pipeline bump). Tests: `ChunkCharacterCountTests`, `SupplementaryCharacterTests`.
- **Words drawn right to left (pipeline 2.2).** RFC Editor PDFs (and a few NIST reference lists) draw URLs, `[RFC…]`
  references and italic titles letter by letter from right to left; the stored text read `koobdnaH`. Fixed in
  `PdfTextExtractor.InVisualOrder`. Test: `RightToLeftDrawnWordTests`. Existing results keep pipeline 2.1 until the
  affected versions are reprocessed on request.
- **Image pages and page labels (pipeline 2.3).** Pages that are images of text are flagged as requiring OCR and results
  report `TextCoverage`; margin page labels (`iv`, `G-1`) are furniture. Tests: `ImageTextPageTests`, `TextCoverageTests`,
  `PageLabelTests`. Details: `phase-4-real-world-dataset-report.md`.
- **Debugger pauses.** Pausing the API in a debugger freezes the lease heartbeat; running jobs then expire and are
  recovered (SP 800-53A needed a third attempt during the import). Run long imports without a debugger attached.
