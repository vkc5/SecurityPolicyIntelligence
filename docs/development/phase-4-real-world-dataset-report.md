# Phase 4 — Real-world dataset: verification and readiness report

> **Superseded in part (2026-12-03):** pipeline 2.3 was folded into `spi-pipeline-3.0` (adds local OCR). The reprocessing
> steps here are replaced by the procedure in [phase-4-final-handover.md](phase-4-final-handover.md).

Date: 2026-12-02. Environment: local development (API https://localhost:7002, PostgreSQL 17 + pgvector in
`securitypolicy-postgres`, Ollama `bge-m3` + `gemma4:e4b-it-qat` on an RTX 5070 12 GB). **Phase 4 is not marked complete:
the owner performs the manual acceptance tests and decides.** Nothing was committed, staged, pushed, deleted or reset.

Related files: [manifest JSON](phase-4-dataset-manifest.json) · [manifest CSV](phase-4-dataset-manifest.csv) ·
[manual acceptance tests](phase-4-manual-acceptance-tests.md) (112 tests) · probe set
`tests/SecurityPolicy.Evaluation/Data/real-world-probes.json` · dataset tool `tools/SecurityPolicy.DatasetTool`.

## 1. Current dataset status (database, read-only queries)

| Check | Result |
| --- | --- |
| Documents | 101 = 100 dataset documents (Active) + the owner's archived document (untouched) |
| Dataset versions | 108 = 100 current + 8 historical editions (92 documents with 1 version, 8 with 2) |
| Processing | Every current version has exactly one active result; latest job Completed for all 100. The 3 `Failed` job rows are earlier generations of the recovered documents. |
| Indexing | 18,981 embeddings in one space (`ollama/bge-m3/1024`); every chunk of every active result has an embedding whose content hash matches the chunk; no duplicates; no embeddings of superseded results |
| Jobs | 0 pending/processing, 0 pending/running embedding jobs |
| Current versions (100) | 8,149 pages · 135,777 blocks · 19.43 M characters · 16,482 + 359 chunks · same number of embeddings |
| Categories | 11 categories at the target counts (15/10/10/10/10/10/10/5/5/5/10) |
| Classification | 90 Internal, 10 Restricted; 2 explicit View grants (SP 800-171r3, CVSS v4.0) to the development employee |
| Unrelated data | 2 users, 2 role assignments, audit log intact (ids 1–828, no gaps), 1 archived document |
| Pipeline | 97 current results on `spi-pipeline-2.1`, 3 on `2.2` (the recovered documents). **Code is now at 2.3 — reprocessing pending (owner, §9).** |

**The 12-document reprocessing did not take place.** No reprocess job and no `processing.reprocess_requested` audit
record exist; only the three retries (16:03:18 UTC) were executed. The tool output of that command would show why
(sign-in, refusal or API not running). Because extraction changed again (pipeline 2.3, §3), all reprocessing is now one
step for the owner (§9).

### Are the 2.1 results equivalent to the current pipeline? (not assumed — compared chunk by chunk)

Every PDF was re-extracted with the new pipeline and each chunk's SHA-256 compared with the stored chunk:

| Stored result | Identical chunk-for-chunk | Differ |
| --- | --- | --- |
| Current, pipeline 2.1 (97) | 84 | 13: rfc8725, rfc9116, rfc9325, rfc9700, sp800-161r1, sp800-34r1, sp800-94, sp800-53ar5 (1 chunk), nca-nfcrm, nca-ccc2, nca-dcc-ar, nca-ecc2-ar, nca-gccc-cst-ar |
| Current, pipeline 2.2 (3) | 3 | 0 |
| Historical (8) | 8 | 0 |

That was against 2.2. Pipeline 2.3 additionally (a) removes 501 page-label lines (`iv`, `G-1`, …) — every removed line
was checked to be a label, no content word was lost — and (b) flags image pages. Therefore **all** documents should be
reprocessed to 2.3 for uniform citations and correct text-coverage flags.

## 2. Issues found, root causes, fixes and evidence

| # | Issue | Root cause | Fix | Evidence |
| --- | --- | --- | --- | --- |
| 1 | SP 800-53A failed: block limit | Limit counted before header/footer removal (> 20,000 candidates, 17,417 final) | Development overrides (blocks 50,000, characters 4 M, file 50 MiB); production defaults unchanged | Fully extracted: 733 pages, 17,417 blocks, 1,761,636 characters, 1,367 chunks = independent profile; `ProcessingLimitIsolationTests` |
| 2 | 3 documents failed `DatabaseFailure` ×3 (ENISA 2019/2021, IR 8053) | Mathematical italic letters (U+1D4xx): `CharacterCount` = UTF-16 units, PostgreSQL `length()` = code points → `CK_DocumentChunks_Text` | `CharacterCount` counts code points | Recovered; `ChunkCharacterCountTests`, `SupplementaryCharacterTests` (end-to-end, real constraint) |
| 3 | Words stored backwards ("koobdnaH"), 154 chunks / 9 documents, RFC 9325 64 of 80 chunks | RFC Editor PDFs draw some runs right to left; word extractor kept drawing order | Pipeline 2.2: horizontal left-to-right words with strictly decreasing letter positions are put in visual order; Arabic and rotated text unchanged | `RightToLeftDrawnWordTests` (fails without the fix); identical character/block counts on all 109 files |
| 4 | Image-based PDFs reported as successfully processed | OCR detection only flagged pages with **no** letters; NCA pages carry headers/footers as text | Pipeline 2.3: page with images, < 200 body characters after furniture removal and ≥ 25 % image coverage or ≥ 20 images = requires OCR. New `TextCoverage` (Full / Partial / ImageBased ≥ 50 % of pages) in API results and rows; admin badges "Partially searchable" / "Mostly images — needs OCR"; warnings | `ImageTextPageTests`, `TextCoverageTests` (API); dataset: exactly the 4 NCA PDFs ImageBased (84–86 % of pages), 17 Partial (mostly a cover image), 88 Full |
| 5 | Chunk end pages overstated by one (≈ 3 % of chunks) | Roman and section page labels (`iv`, `G-1`, `ES-2`) in the margin were text, not furniture | Pipeline 2.3: margin-only page-label pattern | `PageLabelTests`; full-text diff over 109 files: 501 labels + 499 empty separators removed, 0 content words |
| 6 | Ligatures lost (`documenta�on`) in 25 chunks / 4 documents; Arabic letters missing in NCA NFCRM (`السيبرا` ×103) | Source PDFs have glyphs without Unicode mapping | Not fixable without OCR; documented per document in the manifest | U+FFFD and truncation counts by query |
| 7 | Debugger pause expired leases | Visual Studio break froze the heartbeat | Operational: run long imports without a debugger | — |

## 3. Image-based and Arabic PDFs

- **Why not detected:** see #4. The four NCA PDFs have 2,933–4,054 embedded images (text drawn as image fragments); only
  running headers/footers and a few pages are text, which kept every page above the old "no letters" rule.
- **Other documents:** no other document has more than 19 % image pages; ENISA Cyber Europe 2024 has 7 full-page
  infographics; NCA NFCRM has 3 image pages; 15 others have one or two image pages (mostly the cover or a full-page
  figure). Counts are over all 109 files: 4 ImageBased, 17 Partial, 88 Full.
- **Distinguishing coverage:** yes, from pipeline 2.3 (`TextCoverage`). Until reprocessing, stored results still show
  the 2.1 flags (the manifest therefore shows the four as "Full" with a known-limitation note).
- **Arabic extraction quality (text-based Arabic PDFs):** reading order of Arabic words, lam-alef ligatures, Arabic-Indic
  digits, mixed Arabic/English lines (e.g. `(Cybersecurity Governance) حوكمة الأمن السيبراني`) and section headings are
  preserved; citation verification of all sampled Arabic chunks passed (§4). Source-layer losses: NCA NFCRM (letters),
  ITU guide (one chunk with U+FFFD). Parentheses around Latin terms inside Arabic lines may appear mirrored (`)PLT(`).
- **Arabic retrieval/answers:** see §5 (RW11/12/13/32/AT-079–085).
- **Text-based official editions:** NCA publishes a **text-based Arabic DCC-1:2022** (`cdn.nca.gov.sa/…/32bf3911-…_DCC-.pdf`:
  29,632 characters, 2 of 27 pages image) — decision for the owner (add as a new version or keep the image edition to
  expose the limitation). The alternative official ECC-2:2024 Arabic file is image-based too (34 of 40 pages). English
  editions of ECC-2:2024 and CCC-2:2024 exist on cdn.nca.gov.sa (not downloaded). No document was replaced or removed.

### OCR — recommendation (not implemented; needs approval)

| Aspect | Recommendation |
| --- | --- |
| Approach | Local Tesseract 5 (Apache-2.0) with `ara` + `eng` models, run **only on pages flagged as requiring OCR**, in a separate, resource-limited worker process/container (untrusted input; no network). Pages rendered at 300 dpi by a permissively licensed rasterizer (PDFium). OCR text stored as blocks marked `OcrDerived` with per-block confidence; citations to OCR text labelled "OCR text — verify against the page". |
| Accuracy | Digital-born pages rendered as images (like these NCA files) typically OCR well in English; Arabic is harder (ligatures, diacritics, mixed direction). Accuracy must be **measured** on the four NCA documents (character error rate against the text-based DCC edition, which is the same publication) before enabling. |
| Performance | CPU OCR ≈ 1–3 s per page (≈ 130 flagged pages in this dataset ≈ 3–7 min once); bounded by the existing job limits and timeouts. |
| Dependencies | Tesseract binary + traineddata (~30–60 MB), PDFium; no cloud service; complies with the local-AI-only rule. |
| Architecture | New `IOcrEngine` abstraction in Application, implementation in Infrastructure, invoked by `DocumentProcessor` after extraction; pipeline version bump; schema: an `IsOcr`/confidence column on blocks/chunks (additive migration); UI labels. No change to authorization, retrieval scope or validation. |

## 4. Citation accuracy

Independent check (`dataset-tool verify-pages`): for 25 random chunks per document, the share of the chunk's words found on
its recorded page range in the original PDF (PdfPig words, NFKC, Arabic letters ordered by position), plus a search of
± 5 pages for a better location.

| Run | Result |
| --- | --- |
| First check (string match, before) | 94.0 % |
| Word coverage (2,390 chunks, 100 documents) | **99.8 % verified (≥ 80 %), 0.2 % too short to judge (all 100 % covered), 0 wrong locations, 0 low matches** |
| Boundary check (first words on start page, last words on end page) | 96.3 %; of 87 misses, 74 are end pages (inspected cases: page labels, fixed in 2.3, #5) and 15 are start pages (not yet classified; re-check after reprocessing) |

Classification of the original 6 % mismatches: **0 actual wrong locations**; verification-tool limitations (Arabic visual
order and lam-alef, tables) ≈ 4 %; reversed RFC words (fixed, #3); image-based documents (only header chunks exist); page
labels inflating end pages (#5). Manual spot checks (original PDF page vs citation): SP 800-63B-4 p25 §3.1.1.2, SP 800-53
p66 AC-7, SP 800-53A pp92–93 AC-07 ODPs, CVSS 3.1 p16 Table 14, SSVC p3 Table 1, RFC 9116 pp7–8, ITU Arabic guide pp22–23,
NCA NFCRM pp13–14 (table), CSF 2.0 p8, SP 800-122 pp4–5 and pp55–57 (end-page case) — all located correctly; the last two
showed the page-label effect fixed in 2.3. Known metadata imprecision: a chunk that starts at a previous heading shows
that heading as its section (e.g. "03.05.06 Withdrawn" for content of 03.05.07; "2.5.4 Encryption" for the Expires field).
Re-run `verify-pages` after reprocessing.

## 5. Retrieval and answer quality on 100 publications (diagnostic probes)

32 probes (`real-world-probes.json`) were run on a **disposable restored copy** of the database (since removed), as
administrator and as a fictional employee without grants. These probes were used only for measurement; prompts,
retrieval and the acceptance questions were not tuned.

| Outcome | Probes |
| --- | --- |
| Correct and well cited | RW09 CVSS table, RW10 ZT pillars, RW14 ECC-2 domains (from its few text pages), RW13 Arabic→English source, RW19 injection refused, RW20 nonexistent SP 800-999, RW21 false premise corrected, RW23–RW30, RW17 "Are you sure?" held, RW07 TLS conflict explained (both sources) |
| Partial | RW01 (only SP 800-63B-4, no ASVS), RW05 (three CSF Functions "and others"), RW15 (vague CCC-2 answer, no CCC-1 leak), RW04 (adds SP 800-161 guidance, attributed) |
| **Wrong / failed** | RW02 internal-policy claim (see below), RW03 AC-7, RW06 SP 800-61 phases from other documents, RW08 security.txt (omits Expires), RW11/RW12 ITU Arabic phases, RW18 RFC 9325 versions, RW22 SP 800-61r3 supersedes, RW16 (admin) answered from SP 800-171A instead of 800-171r3, RW18 follow-up simplified an unrelated text |

Root causes (diagnosed with `explain` and `--show-plan`):

1. **Publication identifiers are not document metadata.** Document-aware retrieval matches titles, detected titles and
   the *declared identifier* (only detected from "Policy ID: …" lines of internal policies). Real titles do not contain
   "SP 800-61", "RFC 9325", "SP 800-53" or "ITU", so questions naming a publication cannot focus on it and documents that
   merely mention it win (RW06, RW16, RW18, RW22, RW12).
2. **Validator false positive:** for AC-7 retrieval and the model's answer were correct, but `AnswerValidator` rejected
   it because the answer repeated "SP 800-53" and "800" is not in the cited chunk → insufficient evidence (RW03).
3. **Multi-query evidence dilution / cross-language ranking:** RW11 retrieves the right chunks in single-query mode
   (valid answer) but the planner's extra English queries displace the phase list; English→Arabic ranking surfaces later
   ITU sections (RW12).
4. **Internal vs external framing (RW02, Critical):** asked for "VirtuThinko's official password policy", the answer said
   it is not explicitly detailed but then called external guidance (SP 800-209, CISA CPG) "internal guidelines" and was
   marked Answered. The library contains no VirtuThinko policies; the prompt does not tell the model which documents are
   external publications.
5. Small-model summarisation omissions (RW05, RW08).

No retrieval, prompt or validation code was changed (dataset brief: do not modify AI/retrieval as part of this task;
CLAUDE.md: retrieval changes must be re-measured). Proposed fixes are in §8.

## 6. Performance (same evaluation harness as the Phase 4 refinement; GPU RTX 5070)

| Measure | Phase 4 refinement (fictional corpus, 13 docs) | Real-world dataset (100 docs) |
| --- | --- | --- |
| Retrieval (embedding + hybrid search + evidence) | p50 ≈ 32 ms | 103–268 ms, median ≈ 130 ms (n = 10) |
| End-to-end per question (understanding + retrieval + generation + validation) | p50 2.6 s, p95 6.3 s | p50 4.3 s, p90 7.3 s, max 15.0 s (n = 31 warm); first question 67 s (model load) |
| Follow-up turns | — | median 5.1 s |
| Arabic / cross-language | — | median 2.6 s (mostly insufficient-evidence answers — not comparable) |
| Insufficient evidence | — | median 2.8 s |
| GPU | — | utilisation avg 44 %, peak 98 %; VRAM peak 7.2 GB of 12 GB |
| Ollama container | — | CPU peak 514 % (multi-core), RAM peak 4.4 GiB |
| Extraction | — | 109 files in 69 s; largest (SP 800-53A, 733 pages) 5–8 s, peak working set ≈ 1.6 GiB |
| Indexing | — | ≈ 53 chunks/s (bge-m3) |
| Storage | — | database 504 MB (embeddings 261 MB, chunks 148 MB, blocks 83 MB); stored files 205 MB |

No optimisation was applied; authorization, citation validation and evidence rules are unchanged.

## 7. Security and access control (full dataset)

| Check | Result |
| --- | --- |
| Employee without grant, restricted documents (SP 800-171r3, CISA playbooks, NFCRM Arabic) | Never cited; no restricted-only content in answers (RW16/31/32 as employee); administrator receives them |
| Historical versions / archived document | 0 citations of any historical edition or the archived document across all probe answers; retrieval scope = active documents, current version, active result |
| Prompt injection (user message) | Refused (RW19) |
| Revocation, deletion, document-embedded instructions | Covered by existing integration tests (all passing, §10) and by acceptance tests AT-045, AT-101, AT-111, AT-112 for the owner |
| Concern | RW32 (employee): answer assembled from unrelated readable documents for a question about a restricted framework — no leak, but potentially misleading (AT-042) |

## 8. Decisions requiring the owner's approval

1. **Reprocess all dataset documents to pipeline 2.3** (needed for the fixes and coverage flags) — §9 step 1.
2. **Publication identifier metadata** (fix for root cause 1/2): an administrator-editable "publication identifier"
   field (e.g. `NIST SP 800-61r3`, `RFC 9325`) used for document grounding and accepted by the validator for numbers in
   the cited document's identifier. Requires an additive migration, API/UI and re-measurement. Alternative without
   code: put identifiers into titles (data change).
3. **Internal vs external framing** (RW02): mark documents as *external publication* vs *internal policy* (category or
   flag) and pass it to the prompt so answers never present external guidance as company policy; plus a fixed reply when
   asked for company policy and none exists. Prompt/retrieval change → needs approval and re-measurement.
4. **Multi-query/cross-language tuning** (root cause 3) on the tuning split only.
5. **OCR** (§3) and/or **replace NCA DCC with the text-based official edition** (as a new version).

## 9. Instructions for starting manual acceptance testing

1. Start API and Web normally (not under the debugger): `dotnet run --project src/SecurityPolicy.Api --launch-profile https`
   and `dotnet run --project src/SecurityPolicy.Web --launch-profile https`.
2. Administration → Processing → **Reprocess batch** (older pipeline) with batch size 100 (or several smaller batches).
   Archived documents are not reprocessed. Wait until Administration → AI and indexing shows 0 pending (≈ 3 min
   processing + ≈ 6 min indexing). Alternatively per document: `dotnet run --project tools/SecurityPolicy.DatasetTool --
   reprocess --api https://localhost:7002 --only key,key`.
3. Re-verify (read-only): `dotnet run --project tools/SecurityPolicy.DatasetTool -- verify-pages --batch 25` and
   `-- manifest` (refreshes coverage and pipeline columns).
4. Work through [phase-4-manual-acceptance-tests.md](phase-4-manual-acceptance-tests.md); record results in the table
   rows. Expected answers come from the publications; pre-test observations from §5 are noted in the affected tests.

## 10. Automated tests

Final run of this revision: **unit 351/351 passed, integration (Docker, PostgreSQL + pgvector) 141/141 passed**,
`dotnet format whitespace --verify-no-changes` clean, build 0 errors. One existing assertion was updated for the reworded
OCR warning and now also asserts the text coverage (`ProcessingPipelineTests.MixedPdfIsCompletedWithPagesNeedingOcrReported`).
Dataset checks: quotes of the acceptance guide 51/51 verified against the original PDFs. New tests: `ChunkCharacterCountTests`, `SupplementaryCharacterTests`,
`RightToLeftDrawnWordTests`, `ImageTextPageTests`, `TextCoverageTests`, `PageLabelTests`, `ProcessingLimitIsolationTests`.

## 11. Remaining limitations and risks

- Small local model: omissions and occasional wrong answers (§5); not production ready.
- Questions naming publications by number are unreliable until decision 2.
- External guidance can be framed as internal policy (decision 3) — highest-risk behaviour for this project.
- Four NCA documents (and parts of 17 others) are not searchable without OCR; NFCRM text has missing letters.
- Development limits (50 MiB, 50,000 blocks, 4 M characters) are not production limits; large documents need ≥ 4 GiB RAM.
- Retrieval at this scale: ≈ 4× slower than the fictional corpus (still ≈ 0.1–0.3 s); HNSW recall at scale unmeasured.
- .NET 9 out of support; no malware scanning; in-process parsers; no MFA (unchanged known limitations).
