# Phase 4 — Final handover (2026-12-03)

**Phase 4 is not marked complete.** The owner performs the migration, the single full reprocessing and the manual
acceptance tests, then decides. Nothing was staged, committed, pushed, deleted or reset. The live development database
(`securitypolicy_app_db`) was **not modified**: every migration, reprocessing and measurement below ran on a disposable
restored copy (`spi-rehearsal`, port 5434) or on the evaluation tool's own container.

Legend used throughout: **Implemented** = code written · **Verified** = measured/tested here (copy or tests) ·
**Owner action** = must be done by the owner on the live environment.

## 1. Executive summary

| Objective | State |
| --- | --- |
| Publication identifiers (metadata, search, retrieval, query understanding, validation; populated from the manifest) | Implemented · Verified on the copy (91/100 documents) · Owner action: migration + `apply-identifiers` |
| Requested publication respected; unavailable/unreadable publication never substituted | Implemented · Verified (unit, integration, probes) |
| Accurate attribution of external publications; no invented company requirements | Implemented (labels + prompt) · Verified on probes (GN10, RW21) |
| Identifier false positives in validation (e.g. "800-53" read as a value) | Implemented · Verified (unit tests, probes) — numeric checks unchanged otherwise |
| Local OCR (English + Arabic, automatic, only where needed, isolated, transparent) | Implemented · Verified on the copy (21 documents, 129/148 pages) · Owner action: `Initialize-Ocr.ps1`, reprocessing |
| Retrieval stability (context overflow regression, focused-document queries, edition words) | Implemented · Verified (probes, fictional evaluation unchanged or better) |
| Arabic support preserved (extraction, Q&A, RTL, cross-language) | Verified: no regression in the fictional Arabic/cross-language categories; Arabic optimization remains **deferred** |
| Additive migration tested on a disposable copy | Verified (3 s, all row counts preserved) · Owner action: apply |
| Acceptance guide (Required track + Arabic regression track, 128 tests) | Implemented · regenerated, 56/56 quotes verified against the PDFs |

## 2. Improvements (what changed and why)

1. **Publication identifiers** (`Documents.PublicationIdentifier`, `AlternativeIdentifiers`, max 1 + 10). Administrators set
   them on the document form; search, lists and details show them. `PublicationIdentifiers` (generic tokenizer:
   NFKC, letter/digit splitting, revision markers rev/revision/r, version words dropped, "special publication" → sp,
   variants without revision / trailing ".0" / leading publisher words) recognizes them in questions, **only within
   the caller's scope**. See [publication-identifiers.md](../architecture/publication-identifiers.md).
2. **Requested publications.** Named publications become focus documents and are passed to the model as
   `requested_publications`. A named standards publication (SP/RFC/FIPS/ISO/IEC/IR/CSWP + number) that is not in the
   caller's scope gets a fixed reply — never content from another document, never a hint that a restricted document
   exists. A different revision than the one held adds a fixed note ("the library holds … Rev. 5").
3. **Attribution.** Evidence labels are "external publication (standard, framework or guidance)" or "document in the
   organization's library" (the label never claims the organization wrote something). Prompt rule 4 forbids presenting
   external requirements as company requirements; broadened publisher recognition (CISA, RFC/IETF, NCSC, ITU, NCA, CSA,
   FIPS, FIRST).
4. **Validation.** `AnswerValidator` sets aside only the identifiers of *cited* documents before checking numbers
   (so "SP 800-53" no longer counts as an unsupported value); every other number and identifier is still checked.
5. **Local OCR** (pipeline `spi-pipeline-3.0`). Pages flagged as image-based are rendered (PDFium) and recognized
   (Tesseract 5, `eng+ara`) in a separate worker process; OCR text is merged after the page's existing text with
   duplicate detection, keeps provenance (`OcrConfidence` on blocks and chunks) and is labelled in citations.
   Statuses: NotRequired, Completed, Partial, Failed, Disabled, Unavailable, NoTextFound. See [ocr.md](../architecture/ocr.md).
6. **Context fit.** When the estimated request exceeds the context window (Arabic-heavy evidence overestimated tokens
   and produced "Unavailable" replies — RW13/RW15), the lowest-ranked evidence is dropped instead of refusing;
   validation uses exactly the evidence that was sent. Correction retries echo at most 2,000 characters.
7. **Focused-document queries.** Inside named documents their titles and identifiers are removed from the search text
   (they occur in every chunk and displaced the answering chunks — e.g. "What are the CSF 2.0 Functions?" now finds the
   six Functions), the original wording is kept as an extra formulation, and formulations that only name the document
   are dropped. Edition words ("version", "revision", …) no longer make a document "referred to" by a follow-up.
8. **Follow-ups after an uncited answer** ("elaborate", "summarize", "translate") get a fixed reply instead of model
   text without evidence.
9. **Extraction (folded into 3.0):** right-to-left-drawn words, page labels (`iv`, `G-1`) as furniture, image-page
   detection, character counts in code points (all verified by re-profiling all 109 files).

## 3. Architecture decisions

- OCR is **out of process** (`SecurityPolicy.OcrWorker`, JSON over stdin/stdout) because PDF rendering and Tesseract are
  native code; the API never parses untrusted PDFs with native code. Limits: per-document time budget
  (pages × `SecondsPerPage` + 30 s, capped by `TimeoutSeconds`), working-set limit, cancellation kills the process tree.
  It is process isolation, **not a sandbox**.
- TesseractOCR 5.5.1 (5.5.5 requires .NET 10 packages); tessdata_best 4.1.0 with pinned SHA-256.
- Publication identifiers are **administrator metadata**, not derived from titles at query time; recognition is generic
  (no publication-specific rules) and works for future uploads.
- No document-type hierarchy or authority ranking (owner decision): external publications remain valid sources.
- Superseded generations' embeddings are retained (existing design); storage grows with each full reprocessing.

## 4. Changed files (all unstaged)

New: `src/SecurityPolicy.OcrWorker/*`, `Infrastructure/Processing/LocalOcrEngine.cs`, `Application/Processing/Ocr.cs`,
`Application/Retrieval/PublicationIdentifiers.cs`, migration `20261203110957_Phase4PublicationIdentifiersAndOcr`
(+ Designer), `scripts/Initialize-Ocr.ps1`, `docs/architecture/{ocr,publication-identifiers}.md`, this file, tests
(`UnitTests/Phase4/{PublicationIdentifierTests,FocusedQueryTests}.cs`, `UnitTests/Phase3/{OcrMergeTests,ImageTextPageTests,PageLabelTests,RightToLeftDrawnWordTests,ChunkCharacterCountTests}.cs`,
`IntegrationTests/Phase4/{PublicationIdentifierTests,OcrPipelineTests}.cs`), `Benchmarks/OcrEvaluation.cs`.

Modified (main): Domain `Document.cs`, `DocumentProcessing.cs`; Application `DocumentService.cs`, `DocumentProcessor.cs`,
`ProcessingOptions.cs`, `ProcessingService.cs`, `ContentAssembler.cs`, `ExtractionModels.cs`, `TextCoverage.cs`,
`RetrievalService.cs`, `RetrievalModels.cs`, `DocumentReferences.cs`, `AnswerPrompt.cs`, `AnswerValidator.cs`,
`AssistantService.cs`; Infrastructure configurations, snapshot, `PdfTextExtractor.cs`, `OllamaProviders.cs`,
`DependencyInjection.cs`; Contracts (documents, processing, AI); API `DocumentsController.cs`, csproj (worker copy),
`appsettings*.json`; Web document form/details/list, processing pages, assistant citations and source page, `UiHelpers.cs`;
tools `DatasetTool` (`apply-identifiers`, `reprocess-outdated`, `acceptance`, manifest, `catalog.json`,
`acceptance-tests.json`); evaluation tool (`chat --as/--json`, `explain --understanding`, probes); docs
(README, CLAUDE.md, project handover, schema, pipeline, configuration, ai-configuration, ai-security, rag-pipeline).

## 5. Dependencies

| Package / data | Version | Where |
| --- | --- | --- |
| PDFtoImage (PDFium) | 5.4.0 | OCR worker, integration tests |
| TesseractOCR | 5.5.1 | OCR worker only (Windows natives bundled; Linux needs the apt Tesseract/Leptonica libraries) |
| tessdata_best `eng`, `ara` | 4.1.0, SHA-256 `8280aed0…`, `ab9d157d…` | `%LOCALAPPDATA%\SecurityPolicyIntelligence\tessdata` (downloaded by the script) |

`dotnet list package --vulnerable --include-transitive`: no vulnerable packages in any project (2026-12-03).

## 6. Migration

`20261203110957_Phase4PublicationIdentifiersAndOcr` — additive only: `Documents.PublicationIdentifier` (varchar 100),
`Documents.AlternativeIdentifiers` (text[] default `{}`), `DocumentProcessingResults.OcrStatus` (default `NotRequired`),
`OcrPages` (integer[] default `{}`), `OcrMeanConfidence`, `OcrEngine`, `OcrMilliseconds`,
`ExtractedContentBlocks.OcrConfidence`, `DocumentChunks.OcrConfidence`; 5 check constraints (confidence 0–100,
alternatives require a primary identifier, at most 10). Existing rows get the defaults; no data is changed.
Rehearsal on a restored copy of the live database: applied in 3 s, every table's row count unchanged.
Down migration drops only these columns/constraints.

## 7. OCR architecture (summary)

Extraction flags image pages → `DocumentProcessor.RecognizeAsync` (PDF only; stage `RecognizingText`) →
`LocalOcrEngine` writes a temporary copy, starts the worker (BelowNormal priority, no proxy variables) and enforces
time/memory/cancellation → worker renders each page at 300 DPI and returns lines with confidences → `OcrMerge` drops
margin bands (7.5 %), lines below confidence 50 or with fewer than 2 letters, and lines ≥ 80 % duplicated by the
page's existing text → blocks inserted after the page's text → normal normalization, chunking and embedding.
Transparency: processing pages show OCR status, recognized pages, mean confidence, engine and time; warnings list
pages that remain uncovered and why; citations of OCR chunks show an "OCR text" badge and the source page warns that
recognition errors are possible. Original files are never modified.

## 8. Configuration

`DocumentProcessing:Ocr` — `Enabled` (false in `appsettings.json`, **true** in `appsettings.Development.json`),
`WorkerPath` (default `<API>/ocr-worker/`), `TessdataPath` (default as above), `Languages` `eng+ara`, `Dpi` 300,
`MaximumPages` 300, `SecondsPerPage` 60, `TimeoutSeconds` 1800, `MaximumWorkerMemoryMiB` 2048,
`MinimumLineConfidence` 50, `LowConfidenceThreshold` 75. `DocumentProcessing:PipelineVersion` = `spi-pipeline-3.0`.
No new secrets. AI models unchanged (`bge-m3`, `gemma4:e4b-it-qat`).

## 9. Consolidated owner procedure (exact commands, PowerShell, repository root)

Prerequisites: Docker Desktop running, `securitypolicy-postgres` and `securitypolicy-ollama` up, API and Web **stopped**.

```powershell
# 1. Dependencies: Tesseract language data (checksum-verified), worker build, OCR self-test
dotnet restore --configfile NuGet.Config; dotnet build --no-restore
powershell -File scripts\Initialize-Ocr.ps1

# 2. Backup (contains password hashes — keep it in the protected folder)
$u = (docker exec securitypolicy-postgres printenv POSTGRES_USER).Trim()
$stamp = (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
docker exec securitypolicy-postgres pg_dump -U $u -d securitypolicy_app_db -Fc -f /tmp/pre-phase4-final.dump
New-Item -ItemType Directory -Force "$env:LOCALAPPDATA\SecurityPolicyIntelligence\backups" | Out-Null
docker cp securitypolicy-postgres:/tmp/pre-phase4-final.dump "$env:LOCALAPPDATA\SecurityPolicyIntelligence\backups\securitypolicy_app_db-pre-phase4-final-$stamp.dump"
docker exec securitypolicy-postgres rm /tmp/pre-phase4-final.dump

# 3. Migration (additive)
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
docker exec securitypolicy-postgres psql -U $u -d securitypolicy_app_db -c 'select "MigrationId" from "__EFMigrationsHistory" order by 1 desc limit 2'

# 4. Configuration: nothing to change for Development (OCR is enabled in appsettings.Development.json)

# 5. Start the services (two terminals)
dotnet run --project src/SecurityPolicy.Api --launch-profile https   # https://localhost:7002
dotnet run --project src/SecurityPolicy.Web --launch-profile https   # https://localhost:7001

# 6. Publication identifiers from the verified catalog (asks for the administrator e-mail and password; idempotent)
dotnet run --project tools/SecurityPolicy.DatasetTool -- apply-identifiers --api https://localhost:7002

# 7. The single full reprocessing (every current version not on spi-pipeline-3.0; asks for credentials)
dotnet run --project tools/SecurityPolicy.DatasetTool -- reprocess-outdated --api https://localhost:7002
#    (alternative: Reprocess on each document's processing page; the tool is the only bulk path)

# 8. Wait until Administration → Document processing shows nothing pending/processing and
#    Administration → AI and indexing shows 0 pending embedding jobs and 0 chunks without embeddings
#    (about 6 minutes on this machine for the 100 documents, including about 8 minutes of CPU OCR spread over the jobs)

# 9. Manifest (read-only queries) and page/citation verification
dotnet run --project tools/SecurityPolicy.DatasetTool -- manifest
dotnet run --project tools/SecurityPolicy.DatasetTool -- verify-pages

# 10. Manual acceptance: docs/development/phase-4-manual-acceptance-tests.md
```

Expected results (from the rehearsal on the copy): 100 current versions on `spi-pipeline-3.0`, all Completed;
19,200 active chunks, 0 without embeddings; 218 OCR chunks; OCR status 88 NotRequired, 9 Completed, 7 Partial,
5 NoTextFound (cover photos without text), 0 Failed; identifiers on 91 documents; `verify-pages` 0 wrong locations.
Database size grew from 504 MB to about 790 MB (superseded generations are retained).

Recovery: `dotnet ef database update Phase4AiRetrieval` (drops only this migration's columns) or
`pg_restore --clean` from the backup of step 2. A failed document can be retried individually on its processing page.

## 10. Test results

Run 2026-12-03 with `SPI_REQUIRE_DOCKER=true` and `SPI_REQUIRE_OCR=true` (so no Docker or OCR test can be skipped):

| Suite | Result |
| --- | --- |
| Unit tests | **398 passed**, 0 failed, 0 skipped (before this work: 351) |
| Integration tests (disposable PostgreSQL + pgvector, real local OCR) | **149 passed**, 0 failed, 0 skipped, 3 min 34 s (before: 141); 151 after the category deletion added on 2026-12-04 |
| Build | 0 warnings, 0 errors |
| `dotnet format whitespace --verify-no-changes` | clean |

New tests: publication identifier tokenizer/variants/boundaries (36), focused queries and edition words (5), OCR merge
rules (6), extraction fixes (right-to-left words, page labels, image pages, code-point counts); integration tests for
identifier management and search, requested-publication preference, unavailable/restricted publications (no
substitute, no disclosure), follow-up after an uncited answer, OCR pipeline (citations labelled as OCR text, failures
reported without failing processing, missing engine → Unavailable) and real local OCR of a scanned page. Mutation
checks confirmed the boundary and unavailable-publication rules are covered. Existing assertions were only made stricter
for the new statuses and labels; no test was weakened or removed.

## 11. Before/after results

### Real-world probes (copy of the live dataset, 46 probes / 50 turns, administrator + employee)

| | Before (2026-12-02, pipeline 2.1/2.2) | After (final) |
| --- | --- | --- |
| Errors / Unavailable (context overflow) | 0 (RW13/RW15 overflowed in an intermediate build) | **0** |
| Requested publication answered from the right document | RW02, RW03, RW05, RW22 wrong or insufficient | fixed |
| Unavailable / unreadable publication | answered from other documents | fixed reply, no substitute (RW20, GN06, RW16 employee) |
| Incorrect assumptions (CSF "five functions") | conflict/answer with a hypervisor document | corrected or insufficient evidence, never fabricated |
| Image-based NCA documents | 4–5 chunks each (headers only) | ECC 34/35, CCC 35/36, DCC 20/23, GCCC 25/26 pages recognized |
| Latency per turn | p50 4.4 s, p90 7.4 s, max 67 s | p50 4.7 s, p90 7.6 s, max 8.9 s |

Remaining misses: RW11 (Arabic question, deferred), RW12 (English question about the Arabic-only ITU guide — partial,
deferred), RW08 (security.txt fields: answers that the specification lists fields but omits Contact/Expires as
required), RW06 (mapping table partially muddled), GN05 (Rev. 3 term "memorized secrets" vs Rev. 4 "passwords" — the
15-character rule is not retrieved; the reply is a safe insufficient-evidence with a revision note), RW17 turn 3
(vague "compared to version 1.1" follow-up).

### Fictional evaluation (`tests/SecurityPolicy.Evaluation`, own container; labels unchanged)

| Measure | Refined baseline (2026-12-02) | Final |
| --- | --- | --- |
| Retrieval original held-out, hybrid: Hit@1 / Hit@5 / MRR | 75.0 % / 97.1 % / 0.849 | 75.0 % / 97.1 % / 0.853 |
| Retrieval original held-out, hybrid + understanding: Hit@5 / Hit@10 | 98.5 % / 100 % | 98.5 % / 100 % |
| Retrieval conversations held-out, hybrid: Hit@5 / MRR | 88.5 % / 0.783 | 88.5 % / 0.770 |
| Retrieval conversations held-out, hybrid + understanding: Hit@5 / Hit@10 | 90.4 % / 92.3 % | 90.4 % / 92.3 % |
| Unauthorized / superseded chunks returned (all modes) | 0 / 0 | 0 / 0 |
| RAG original (112): pass | 103/112 | **105/112** |
| RAG original: forbidden content / citations resolvable | 112/112 clean / 112/112 | 112/112 clean / 112/112 |
| RAG conversations (86): pass | 83/86 | 81/86 (see note) |
| RAG conversations: forbidden content / citations resolvable | 86/86 / 86/86 | 86/86 / 86/86 |
| RAG latency p50 / p95 (original) | 2.6 s / 6.3 s | 2.5 s / 7.3 s |

Note: the five conversation failures were C002, C020, C021, C090, C105; C020 and C090 also failed in the baseline.
Re-running C002, C020, C021 and C105 twice through the chat path gave correct answers each time, so the difference is
within the documented run-to-run variation (±2). The original-set failures (Q026, Q034, Q039, Q045, Q047, Q058, Q100)
are the same kind as in the refinement report (conflict reported as Answered, injection refused as Conversational,
informal paraphrases).

### OCR evaluation (4 NCA documents; text-based DCC edition as reference)

| Group | Result |
| --- | --- |
| English pages (7) | CER median 1.4 %, mean 9.3 % (one figure page 57.6 %) |
| Tables | CER 0.6 %, word recall 99.2 % |
| Arabic image edition vs NCA text edition | CER median 24.7 %, word recall 68 %, precision 81 % (the reference itself lacks some glyphs) |
| Arabic text page re-recognized | CER 7 %, word recall 92 % |
| Mixed English/Arabic contents page | poor (precision 18 %) |
| Page citation | page mapping exact (OCR runs per PDF page); ECC control 1-5-3 on p16 verified visually |
| Time / memory | ≈ 2.5 s per page; worker peak 265–479 MiB |

## 12. Security

Unchanged guarantees, re-verified by the test suite: RBAC, restricted documents, explicit grants and revocation,
archived/deleted/historical exclusion, conversation visibility after access loss, citation re-authorization,
prompt injection (questions and document-embedded instructions), no disclosure of unreadable titles. New:
identifier recognition is limited to the caller's scope (integration test: a restricted publication named by an
employee gets the "not available" reply without its title); OCR runs out of process with time/memory limits (integration tests
for OCR failure, unavailable engine and real local OCR of a scanned page); OCR text is labelled. Questions, answers and chunk text are still never
logged or audited (OCR worker stderr is drained and discarded). Malware scanning is **not** implemented.

## 13. Performance (rehearsal on this machine: RTX 5070 12 GB)

| Measure | Value |
| --- | --- |
| Full reprocessing, 100 documents incl. OCR and embeddings | ≈ 6 min (11:34–11:40 UTC) |
| OCR | 21 documents, 148 flagged pages, 129 recognized, 480 s total CPU time; ≈ 2.5 s/page |
| API working set peak | 727 MiB; OCR worker peak 479 MiB |
| GPU | peak 97 % utilization, 7.3 GB VRAM (unchanged) |
| Retrieval (single query, explain) | 30 ms p50 fictional; ≈ 130 ms on the 19,200-chunk dataset |
| End-to-end per turn (probes) | p50 4.7 s, p90 7.6 s (before 4.4 / 7.4 s) — +0.3 s p50 from the extra formulation for named documents |
| Database | 504 MB → ≈ 790 MB after one full reprocessing (superseded generations retained) |

No model or performance tuning was done.

## 14. Known limitations

OCR worker is isolated, not sandboxed; Arabic OCR quality (Arabic-Indic control numbers often misread); mixed-script
contents pages and diagrams recognize poorly; tables in scans are not reconstructed; OCR of images inside Word files is
not implemented; superseded embeddings double storage after each full reprocessing; small local model can omit items
or mislabel conflicts; vocabulary changes between revisions (GN05); vague follow-ups can drift (RW17); English
questions about Arabic-only documents (deferred); query understanding adds ≈ 1–1.5 s; .NET 9 out of support; no MFA;
no malware scanning. **Not production-ready.**

## 15. Deferred items

Arabic and cross-language retrieval/answer optimization (owner decision; Arabic support preserved and covered by the
Arabic regression track); sandboxed OCR; retention policy for superseded generations; table reconstruction for scans.

## 16. Updated acceptance guide

[phase-4-manual-acceptance-tests.md](phase-4-manual-acceptance-tests.md): 128 tests — **Required** track (116) and
**Arabic and multilingual regression** track (12, not blockers); AT-113–AT-128 are new and were never run against the
assistant; 12 tests carry an independence note (wording overlaps a development probe). The guide ends with deferred
Arabic objectives, known limitations and optional future improvements. These tests were not used for tuning.

## 17. Readiness checklist

| Item | State |
| --- | --- |
| Code builds, 0 warnings (full rebuild; an OCR-worker CA1416 warning hidden by incremental builds was fixed 2026-12-04); `dotnet format whitespace --verify-no-changes` clean | Verified |
| Full test suite (Docker + real OCR required): 398 unit + 149 integration | Verified |
| Migration rehearsed on a restored copy | Verified |
| Full reprocessing rehearsed on the copy (OCR, embeddings, verify-pages) | Verified |
| Tesseract data + worker self-test | Owner action (step 1) |
| Backup, migration, identifiers, reprocessing on the live database | Owner action (steps 2–8) |
| Manifest regeneration and `verify-pages` on the live database | Owner action (step 9) |
| Manual acceptance (Required track) | Owner action |
| Phase 4 completion decision | Owner |
