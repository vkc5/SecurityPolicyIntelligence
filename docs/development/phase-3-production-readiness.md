# Phase 3 — observed fixes and production-scale readiness (pipeline 2.1)

Date: 2026-12-01. Follows [phase-3-refinement.md](phase-3-refinement.md) (pipeline 2.0). Scope: the two issues the owner
found in manual testing, an assessment against enterprise security frameworks, and a repeatable benchmark
([document-processing-benchmark.md](document-processing-benchmark.md)). No embeddings, AI or external AI services were
added; no real organisational document was read. All changes are uncommitted (the owner handles Git).

## 1. The two observed issues

| Issue | Confirmed root cause | Fix |
| --- | --- | --- |
| `End of Policy — POL-SEC-001` became a Level 2 heading and a separate section in chunk 3 | `StructureRules.IsEndMarker` only allowed punctuation after "End of Policy"; the identifier made the match fail, so the bold line passed the heading test and opened a section | The marker may carry a trailing reference (after —, –, -, :, \|, (, or a space) **if the reference contains a digit** (identifier or version). Arabic `نهاية السياسة …` included. "End of Policy Review", "End-user devices", "End of Year Procedures", sentences mentioning "end" stay unaffected (tested) |
| `Policy ID: POL-SEC-001 Version: 1.0` gave no identifier or version; embedding context lacked them | Identifier and version patterns were anchored to a whole line (`^label: value$`), so two fields on one line matched neither. In addition, PDF lines of similar width ("Policy ID … / Classification …") were joined with a space | Fields are found anywhere on a line that **starts with a short label (≤ 4 words) and a colon**; the identifier must be one token with a digit, the version a number; consecutive "Label: value" PDF lines keep their line break; metadata tables with several label/value pairs per row are read. Sentences ("This policy replaces document ID: OLD-1 …", "Users must apply version 2.1 …") and body text after the first section are never used (tested) |

Before → after, with the owner's exact strings in a fictional PDF (`PolicyFixtures.ObservedPasswordPolicyPdf`):

| | Before (2.0) | After (2.1) |
| --- | --- | --- |
| End marker block | `Heading L3, path […] > 2. Password Requirements > End of Policy — POL-SEC-001` | `Paragraph`, text unchanged, in section "4. Policy Review"; no section or citation named after it |
| Metadata block | `Policy ID: POL-SEC-001 Version: 1.0 Classification: Internal` (one line) | `Policy ID: POL-SEC-001 Version: 1.0` / `Classification: Internal` (two lines) |
| Detected | title only | title, `POL-SEC-001`, declared version `1.0` |
| Embedding context (system version 2, category Security) | `Document … / Category: Security / Version: 2 / Section …` | `Document: Password Management Policy` / `Document identifier: POL-SEC-001` / `Category: Security` / `Version: 2 (the document states version 1.0)` / `Section: 2. Password Requirements` — exactly the expected text (asserted end to end in an integration test) |

## 2. Assessment method

Nothing was assumed from small documents passing. Two kinds of evidence were used:

- **Public documents** (U.S. Government works, legally free to use): NIST SP 800-53 Rev. 5 (492 pages: control catalogue,
  control identifiers and enhancements, cross-references, appendices, tables, vertical margin notices) and NIST CSF 2.0
  (32 pages: appendices, subcategory identifiers, contents page). Downloaded once into a scratch folder, never stored
  in the repository or sent anywhere. ISO/IEC 27001 and PCI DSS are licensed and were **not** used; their structural
  traits are reproduced in fictional generators instead.
- **Fictional generators with ground truth** (`tests/Shared/EnterpriseFixtures.cs`): a control catalogue (IDs drawn
  apart from titles, enumerated statements, discussions, related-control cross-references, enhancements with
  exceptions, bullets drawn apart from items, chapter-specific running headers, a vertical margin notice, a contents
  page), an ISMS standard (clauses to three levels, cross-references, a 40-sentence clause, Annex A with "A.5.1"
  numbering), a two-column page, a multi-page PDF table with repeated header rows, and a Word requirements matrix
  (automatic numbering, applicability notes, a large table). Every body sentence is recorded with its expected section;
  `CorpusEvaluator` measures recall, duplication, citation accuracy and chunk invariants.

## 3. Problems found on real documents and how they were fixed

Measured on NIST SP 800-53 / CSF with the pipeline at the start of this work, then after the fixes:

| Problem (observed) | Root cause | Fix (2.1) |
| --- | --- | --- |
| "1.2", "IA-1" in separate blocks; headings "TARGET AUDIENCE", "POLICY AND PROCEDURES" without their numbers; the number ended the previous section's text | Generators draw the number/identifier as separate text; the layout analyser makes it a separate block (sometimes out of reading order) | Marker-only lines/blocks (section numbers, annex clauses "A.5.1", control IDs "AC-2", "IA-5(1)", enumerators "a." "(c)", bullets) are joined to the nearest text on **the same baseline** to their right — by position, not reading order. → "1.2 TARGET AUDIENCE", "AC-2 ACCOUNT MANAGEMENT" |
| Bullet glyph "•" as its own block; stacked bullets "• •" separated from items | Same; bullets of a list grouped into one block, items into another | Line-level attachment splits the item block at each bulleted line → one `• item` list item per bullet (CSF: 163 list items) |
| Vertical notice "This publication is available free of charge…" kept on all 492 pages | Furniture detection only looked at top/bottom margins | Left/right 10 % margins included; repeated margin text removed after its first occurrence |
| "CHAPTER ONE"-style running headers kept | Repetition threshold required half of all pages | Margin text repeated on ≥ 3 pages (or half the pages) is a running header; the first occurrence is kept |
| Errata table header cells DATE / TYPE / REVISION / PAGE detected as headings on every page | Bold short cells pass the heading test | ≥ 3 heading-like blocks on one baseline are table header cells, not headings (2 are kept: two-column headings) |
| Control headings drifted from Level 4 to Level 6 through the catalogue | Unnumbered heading level derived from the previous heading each time | Each heading typography gets one level on first use (stable: all 600+ controls Level 5) |
| Title split ("The NIST Cybersecurity" / "Framework (CSF) 2.0") | Title set on two blocks | Following blocks in the title's typography directly below it are joined to the title |
| Contents pages: hundreds of "." tokens, chunk attributed to the previous section | Dot leaders count one token per dot | Dot leaders (≥ 5 dots, optionally spaced) normalized to "…"; `StructureRules.IsTableOfContentsEntry` / `TableOfContentsShare` identify contents lines for Phase 4 ranking |
| PDF tables read column by column ("Record class R001 Record class R002 …") — rows lost (found with the fixture) | The segmenter returns one block per column | Conservative row reconstruction: ≥ 3 consecutive baselines with ≥ 3 separate cells (or 2 short cells) and blocks fully inside the region → `TableRow` "a \| b \| c", header row detected, continued across pages; prose columns never qualify |
| Annex numbering "A.5.1" and "Annex A/Appendix B" not treated as numbered levels | Section-number pattern was digits only | Annex clause numbers and annex/appendix headings set levels (Annex 2, A.5 → 3, A.5.1 → 4 under the title) |

NIST SP 800-53 before → after: headings 1,044 → 696 (spurious table-cell and enumerator headings removed, numbers
attached), blocks 10,857 → 9,471, chunks 1,206 → 1,158; repeated margin lines removed 1,824 → 2,414 (measured right after
the side-margin fix, which also removed the vertical notice); 1,116 list items now carry their bullet (before, every
bullet glyph was a separate block). CSF: title complete, chunks 60 → 56 (dot leaders), 163 list items.

## 4. Supported document characteristics

| Characteristic | Status | Evidence |
| --- | --- | --- |
| Deeply nested numbered clauses (1 → 1.1 → 1.1.1, 6.1.2) | Supported | ISMS fixture levels; NIST "3.1" families; citations 100 % |
| Annexes / appendices, annex clause numbers (A.5.1) | Supported | ISMS fixture hierarchy `Title > Annex A > A.5 > A.5.1` |
| Control identifiers (AC-2, IA-5(1)), enhancements | Supported (IDs joined to titles, stable level); enhancements are list items of their control | NIST SP 800-53, catalogue fixture |
| Cross-references ("see 6.1.2", "Related Controls: AC-3") | Kept verbatim; **not resolved into links** | fixtures; Phase 4 can resolve |
| Long sections (> 800 tokens) | Supported: split inside the section with overlap; no overlap across sections | 40-sentence clause; NIST |
| Requirements with exceptions/qualifiers | Supported: no boundary before "Exception", "However", "unless", "Applicability notes" sentences that start with qualifiers | fixtures, unit tests |
| Word tables, multi-page with repeated header | Supported: rows with cells, header carried in metadata/embedding context | Word matrix 1,200 rows |
| PDF tables (single-line cells), multi-page | Supported conservatively (row reconstruction) | 150-row fixture: 150/150 rows, one table over 7 pages |
| PDF tables with wrapped multi-line cells, merged cells, ruled tables | **Partial**: wrapped lines end the reconstructed table; the remaining text stays readable but row association can be lost | design limit |
| Two-column pages | Supported for regular columns | fixture 24/24; PdfPig reading order |
| Complex layouts (sidebars, callouts, multi-column with spanning figures, vertical text inside the body) | **Not guaranteed** | needs layout-aware parsing |
| Repeated headers/footers, page numbers, side-margin notices | Supported (first occurrence kept) | NIST, fixtures |
| Arabic and mixed Arabic-English | Supported for DOCX and visual-order PDFs with simple bidi | earlier tests; simplified bidi limitation remains |
| Scanned / image-only pages | Detected only (RequiresOcr / pages listed) — **no OCR** | benchmark failure group |
| Large documents | 492 pages / 1.4 M characters in ~3.6 s; limits: 1,000 pages, 2 M characters, 20,000 blocks, 25 MiB, 60 s | benchmark |
| Large collections | Durable queue, bounded concurrency, verified recovery; storage ≈ 8.3 bytes per character | benchmark |
| Versioning and generations | Unchanged guarantees; reprocessing deterministic (8/8 identical) | benchmark, integration tests |

## 5. Chunking and RAG readiness (settings unchanged: 500 / 800 / 80 / 12)

No evidence justified changing the sizes: on every measured corpus the p90 chunk is ≤ 500 estimated tokens, no chunk
is below the minimum, the maximum (800) is never reached (largest 571), and section boundaries — not sizes — explain
chunk counts. Verified:

- **No content loss:** 0 uncovered characters in every Stage A document; 67,900/67,900 ground-truth sentences in the
  stored text (benchmark), each sentence present once.
- **Exact offsets and hashes:** 0 of 7,668 stored chunks failed re-verification; reprocessing byte-identical.
- **Unrelated sections not merged / small sections retrievable:** owner fixtures (6 chunks, one per section), catalogue
  (controls cited individually), citation accuracy 100 % on 3,670 ground-truth sentences in Stage A.
- **Exceptions with their requirements:** qualifier tests; "Exception: …" and "However, …" sentences stay in the chunk
  of their requirement in all fixtures.
- **Table column context:** Word and PDF tables keep header text in every chunk's structure and embedding context.
- **Parent-section references:** `ChunkSection.HeadingBlockIndex/SectionEndBlockIndex` asserted against the block
  hierarchy in every invariant check.
- **Embedding context with document metadata:** integration test asserts the owner's exact expected header.
- **Only authorized, current, active content is retrievable:** unchanged `RetrievalQueries.RetrievableChunks`
  (access policy + current version + active result), covered by existing integration tests.

Still required for Phase 4 (not claimed here): the embedding model's tokenizer (re-check the 800 maximum), measured
retrieval quality (recall@k, citation precision) on a labelled question set, down-ranking of contents-page chunks, and
prompt-injection handling of document text including headings.

## 6. Compatibility

Pipeline `spi-pipeline-2.1` (extraction and normalization changed; no schema change, no migration). Results of 1.0/2.0
remain valid historical records and stay retrievable; they show "Older pipeline" and are reprocessed only on request
(per version or "Reprocess batch"). The owner's database was not modified in this round.

## 7. Tests

`$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build` → **215 unit + 107 integration = 322 passed, 0 failed, 0 skipped**
(before this round: 161 + 106). Build 0 warnings; `dotnet format whitespace` clean.

New: `ObservedIssuesTests` (exact strings: end marker with identifier, inline metadata, expected embedding context, 15
accepted / 8 rejected end-marker variants, 16 metadata layouts incl. negatives, metadata tables); `EnterpriseDocumentTests`
(ground-truth recall/citation on 5 enterprise fixtures, identifiers/numbers/bullets/stable levels, running headers and
margin notices, annex hierarchy, long clause, two-column order, PDF table rows across pages, Word matrix, dot leaders,
same-line-only marker joining); integration test `ObservedEndMarkerAndInlineMetadataAreHandledEndToEnd` (category
"Security", system version 2). Changed assertions: three integration assertions now read the pipeline version from the
constant instead of the literal "2.0"; one unit assertion expects "spi-pipeline-2.1".

## 8. Remaining limitations

- **OCR**: scanned pages are detected, not read.
- **Layout-aware parsing**: tables with wrapped/merged cells, sidebars, call-outs and mixed column layouts can lose row
  association or reading order; figures and charts are ignored; PDF footnotes appear where the layout puts them.
- **Heuristics**: titles, heading levels and running headers are inferred; a running header that appears on only two
  pages of a long document is kept; two bold cells on one line are treated as headings (two-column support).
- **Contents pages** are kept (attributed to the preceding section when they have no heading); Phase 4 should down-rank
  them with `TableOfContentsShare`.
- **Cross-references** are text, not links.
- **Tokens** are estimates; the embedding model's tokenizer may count differently.
- **Arabic PDFs**: simplified bidi (punctuation between mixed-direction runs may be misplaced).
- **Memory**: PdfPig allocates ~7 MB per page transiently; several very large PDFs at once raise peak memory.
- Not verified: other real framework PDFs and generators, multi-instance workers, network-attached PostgreSQL.

## 9. Recommendations for large-scale ingestion

1. Reprocess existing documents explicitly with "Reprocess batch" (batches of 25–50) after reviewing a few results.
2. Keep `MaximumConcurrentJobs` at 2 for a shared API host; for bulk ingestion use 4 (measured ~1.6× throughput,
   +~80–140 MiB) or a dedicated worker instance — the queue already supports several instances (SKIP LOCKED leases).
3. Estimate storage at ~8–10 bytes per extracted character (≈ 7–8 KB per chunk), plus superseded generations: add a
   retention policy for superseded generations before collections grow large.
4. Watch `ExtractionTimeoutSeconds` (60 s) against your largest PDFs: 492 pages took ~3.6 s here; slower servers or
   complex layouts may need more.
5. Run the benchmark on the target server with a representative, authorized sample before production, and isolate the
   parsers (separate process/container) for untrusted uploads.
6. Prefer DOCX or tagged PDFs from the policy owners: structure (headings, numbering, tables) is exact in DOCX and only
   inferred in PDFs.
7. Plan OCR (with confidence and review) for scanned documents before they are indexed.

## 10. Manual acceptance steps

1. Run the solution as usual (no migration needed this round).
2. Administration → Document processing: your documents show "Older pipeline" (2.0). Reprocess "Password Management
   Policy v2" (Reprocess on its version, or "Reprocess batch").
3. **Text and blocks**: `End of Policy — POL-SEC-001` is a Paragraph (no heading level) in the last section; the
   metadata lines are on separate lines.
4. **Details**: Declared identifier `POL-SEC-001`, declared version `1.0`, and the system version shown separately.
5. **Chunks**: no section or citation named "End of Policy"; open "Embedding context" for the "2. Password
   Requirements" chunk — it shows Document, Document identifier POL-SEC-001, Category, `Version: 2 (the document states
   version 1.0)` and the section.
6. Reprocess the Employee Access Control Policy: the six separate chunks are unchanged.
7. Optional: run the benchmark (`docs/development/document-processing-benchmark.md`); compare with the results there.

## 11. Phase 4 readiness

Ready: verified extraction of real framework-scale PDFs within limits, exact and reproducible chunks with section/table
citations, document metadata for contextual embeddings, durable and recoverable processing at measured throughput.
Before production retrieval: OCR decision, layout-aware parsing for complex tables if such documents are in scope,
tokenizer-specific sizing, retrieval evaluation, contents-page down-ranking, and parser isolation.
