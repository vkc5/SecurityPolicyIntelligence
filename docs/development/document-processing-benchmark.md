# Document-processing benchmark

`tests/SecurityPolicy.Benchmarks` is an opt-in console program, kept out of the automated suite (`dotnet test` never
runs it). It measures the real pipeline on fictional generated documents with ground truth, optionally plus public
documents, and writes `benchmark.md` and `benchmark.json` to an output folder.

```powershell
# Docker must be running. Release build for meaningful timings.
dotnet run -c Release --project tests/SecurityPolicy.Benchmarks -- --out C:\Temp\spi-benchmark
# Quick variant (smaller corpus and batches, 1 timing run):
dotnet run -c Release --project tests/SecurityPolicy.Benchmarks -- --quick
# Add public PDFs from a local folder (never your organisation's documents without authorisation):
dotnet run -c Release --project tests/SecurityPolicy.Benchmarks -- --public C:\Temp\public-corpus
```

Isolation: it starts its own PostgreSQL 17 container (random name, port and password; removed at the end, also on
failure), uses a temporary storage/key folder that it deletes, runs the API in-process in the `Testing` environment (no
User Secrets, email disabled) and never connects to `securitypolicy_app_db` or `securitypolicy_db`.

## What it measures

| Stage | Measurement |
| --- | --- |
| A — in-process | Per document, with production limits and chunk options: extraction / assembly / chunking time (median of 3), managed allocations, blocks, chunks, token distribution, determinism (3 runs identical), sentence recall and citation accuracy against ground truth (`CorpusEvaluator`), chunk invariant violations, uncovered characters |
| B — end to end | HTTP upload → durable job → background worker → PostgreSQL: batches of 1/10/50/100 mixed documents (worker concurrency 2), 12 × 57-page catalogue at concurrency 1/2/4, large + public documents; wall time, documents/minute, job durations (from job timestamps), outcome counts against expectations, peak working set and managed heap (sampled every 100 ms) |
| B — storage | `pg_total_relation_size` per table before/after; bytes per chunk and per normalized character |
| B — verification | Every active result re-read from PostgreSQL: chunk text equals the normalized text at its offsets, SHA-256, size limit, structure present, one active result per version, ground-truth sentences present |
| B — determinism | 8 versions reprocessed through the API; generation 2 chunk hashes/offsets compared with generation 1 |
| B — recovery | Graceful host stop with jobs in flight (released, then completed by a new host); simulated worker crash (jobs left `Processing` with expired leases) recovered on start |
| B — logs | Error/critical and warning entries written by the API host (messages listed) |

Corpus groups: **small** (the owner-layout fixtures, Arabic DOCX and visual-order Arabic PDF), **medium** (control
catalogue 20 controls, ISMS standard with Annex A, Word requirements matrix, 150-row multi-page PDF table, two-column
page), **failure** (encrypted, damaged, image-only PDF), **large** (57-page catalogue with 144 controls; Word matrix with a
1,200-row table) and **public** (from `--public`). Ground truth exists for the generated enterprise documents only.

## Results — 2026-12-01 (final run of pipeline `spi-pipeline-2.1`)

Environment: Windows 11 Pro (10.0.26200), AMD64 Family 26 (24 logical processors), 63 GiB available to .NET, .NET
9.0.14 Server GC, Release build, PostgreSQL 17.12 in Docker Desktop on the same machine. Public corpus: NIST
CSWP 29 (CSF 2.0, 32 pages) and NIST SP 800-53 Rev. 5 (492 pages) — U.S. Government works, downloaded from
nvlpubs.nist.gov, kept outside the repository. Numbers depend on this machine; rerun to compare.

**Stage A (selected rows; median of 3 runs)**

| Document | Pages | Extract ms | Chunk ms | Allocated MiB | Blocks | Chunks | Tokens p50/p90/max | Recall | Citation accuracy |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | --- | ---: | ---: |
| Control catalogue (20 controls) | 10 | 124 | 3 | 40 | 263 | 23 | 264/274/277 | 224/224 | 100 % |
| ISMS standard + Annex A | 5 | 54 | 1 | 19 | 88 | 10 | 318/485/492 | 112/112 | 100 % |
| 150-row multi-page PDF table | 7 | 44 | 1 | 16 | 157 | 6 | 491/499/499 | 150/150 | 100 % |
| Two-column page | 1 | 6 | 0 | 2 | 5 | 2 | 156/160/160 | 24/24 | 100 % |
| Word requirements matrix | — | 5 | 1 | 1 | 142 | 11 | 403/483/483 | 132/132 | 100 % |
| Control catalogue (144 controls) | 57 | 315 | 13 | 275 | 1,763 | 147 | 264/270/278 | 1,588/1,588 | 100 % |
| Word matrix, 1,200-row table | — | 63 | 11 | 14 | 1,456 | 92 | 483/483/483 | 1,440/1,440 | 100 % |
| NIST CSF 2.0 | 32 | 186 | 2 | 151 | 401 | 56 | 445/493/500 | n/a | n/a |
| NIST SP 800-53 Rev. 5 | 492 | 3,585 | 32 | 3,540 | 9,471 | 1,158 | 436/493/571 | n/a | n/a |

All documents: deterministic over 3 runs, 0 invariant violations, 0 uncovered characters, no chunk below the minimum;
encrypted → PasswordProtected, damaged → InvalidDocument, image-only → RequiresOcr.

**Stage B — end to end**

| Run | Docs | Wall s | Docs/min | Outcomes | Job p50/p95/max s | Peak working set MiB |
| --- | ---: | ---: | ---: | --- | --- | ---: |
| Mixed small/medium/failure, concurrency 2 | 1 / 10 / 50 / 100 | 0.4 / 0.5 / 1.7 / 3.2 | 168 / 1,284 / 1,719 / 1,901 | all as expected | 0.02 / 0.06 / 0.06 (100) | 324–345 |
| 12 × 57-page catalogue, concurrency 1 | 12 | 5.0 | 144 | 12 completed | 0.27 / 0.29 / 0.29 | 349 |
| 12 × 57-page catalogue, concurrency 2 | 12 | 2.7 | 270 | 12 completed | 0.29 / 0.32 / 0.32 | 408 |
| 12 × 57-page catalogue, concurrency 4 | 12 | 1.7 | 434 | 12 completed | 0.35 / 0.40 / 0.40 | 488 |
| Large + public (incl. NIST SP 800-53) | 4 | 4.7 | 51 | 4 completed | 0.20 / 3.56 / 3.56 | 523 |

- 201 uploads, 165 published results, 7,668 chunks, 85,238 blocks; **no unexpected outcome**.
- Storage: +54.1 MiB in total; processing tables **≈ 7.3 KB per chunk, ≈ 8.3 bytes per normalized character**
  (blocks 37.1 MiB, chunks 15.8 MiB — text is stored in blocks and again in chunks).
- Re-read verification: 0 of 7,668 chunks failed (text at offsets, SHA-256, size); 0 without structure; 0 versions with
  two active results; **67,900/67,900** ground-truth sentences present.
- Reprocessing 8 versions: **8/8 identical** chunk hashes and offsets in generation 2.
- Graceful stop with work in flight: running jobs were handed back to the queue without using an attempt; a new host
  completed 12/12 (0 duplicates). Crash: 5 expired-lease jobs recovered (5 `processing.recovered`), 5/5 completed on
  attempt 2 within 1.2 s of start.
- Host logs: 1 error entry — EF Core's probe of `__EFMigrationsHistory` while migrating the empty database (expected);
  42 warnings (intentional failures and crash recovery).

## Interpretation

- Throughput is dominated by extraction (CPU). Small policies take ~20–60 ms per job; a 57-page structured PDF ~0.3 s;
  a 492-page standard ~3.6 s. Worker concurrency scales close to linearly up to 4 on this 24-thread machine
  (144 → 270 → 434 documents/min for 57-page documents), at the cost of memory (peak working set +140 MiB).
- PdfPig's layout analysis allocates heavily (≈ 3.5 GB transient allocations for NIST SP 800-53, ~7 MB per page); peak
  memory stayed ≈ 0.5 GiB for the whole process because the allocations are short-lived. Very large PDFs processed
  concurrently multiply this — see the ingestion recommendations in [phase-3-production-readiness.md](phase-3-production-readiness.md).
- The mixed-batch documents/min figures are inflated by tiny documents and by upload, not processing, time; use the
  catalogue rows for capacity planning.
- Not measured: multi-instance workers, network-attached PostgreSQL, scanned documents (no OCR), real organisational
  documents, retrieval quality (Phase 4).
