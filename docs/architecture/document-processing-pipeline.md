# Document-processing pipeline (Phase 3)

Phase 3 turns each stored PDF/DOCX **document version** into normalized, structured, citation-ready content in
PostgreSQL. It does not implement search, embeddings, AI or OCR; it provides the data those later phases need.

Related: [processing-job-queue.md](processing-job-queue.md) · [document-chunking.md](document-chunking.md) ·
[configuration](../development/document-processing-configuration.md) · [schema](../database/schema.md) ·
[verification](../development/phase-3-verification.md).

## Flow

```mermaid
flowchart LR
    U[Upload / new version<br/>DocumentService] -->|same transaction| J[(DocumentProcessingJobs<br/>Pending)]
    A[Admin: schedule / retry /<br/>reprocess / backfill] --> J
    W[DocumentProcessingWorker<br/>API host] -->|atomic claim, lease| J
    W --> P[DocumentProcessor<br/>Application]
    P --> S[Private storage<br/>read + SHA-256 check]
    P --> X[Extractor<br/>PdfPig / Open XML SDK]
    X --> N[ContentAssembler<br/>normalize + headings + offsets]
    N --> C[DocumentChunker]
    C --> T[(Publish in one transaction:<br/>result + blocks + chunks + job Completed)]
```

| Stage (stored on the job) | What happens | Failure categories |
| --- | --- | --- |
| Validating | Load the version, refuse files above `MaximumFileBytes`, read the file through `IDocumentStorage` (never a client path), recompute SHA-256 and compare with the upload checksum | `FileNotFound`, `ProcessingLimitExceeded`, `IntegrityCheckFailed`, `StorageFailure` |
| Extracting | Pick the extractor by the version's canonical content type; run it on a worker thread with a timeout and the job's cancellation token | `UnsupportedFormat`, `InvalidDocument`, `PasswordProtected`, `ProcessingLimitExceeded`, `ExtractionTimeout` |
| Normalizing | `TextNormalizer` per block, heading hierarchy, block indexes and offsets (`ContentAssembler`) | `ProcessingLimitExceeded`; no text → `RequiresOcr` (PDF) or `NoExtractableText` (DOCX) |
| Chunking | Structure-aware chunks (`DocumentChunker`) | — |
| Persisting | Lock the job row, re-check the lease, supersede the previous active result, insert the new result, blocks and chunks, mark the job Completed — one transaction | `DatabaseFailure` (retried) |
| Completed | Audit `processing.completed` | |

Upload requests never wait for extraction: the HTTP request only inserts the Pending job (in the same unit of work
as the version row) and wakes the worker with an in-process signal. Long work happens in the background worker.

## Project responsibilities

| Project | Phase 3 code |
| --- | --- |
| Domain (`Processing/DocumentProcessing.cs`) | `DocumentProcessingJob` state machine, `DocumentProcessingResult`, `ExtractedContentBlock`, `DocumentChunk`, statuses, stages, triggers, failure codes |
| Application (`Processing/`) | Options + validator, extraction model and `IDocumentTextExtractor`, `TextNormalizer`, `TokenEstimator`, `ContentAssembler`, `StructureRules`, `DocumentChunker`, `CitationFormatter`, `EmbeddingInput`, `RetrievalQueries` (Phase 4 hooks), `IProcessingJobQueue`, `DocumentProcessor` (orchestration), `ProcessingService` (admin use cases, previews, employee availability) |
| Infrastructure (`Processing/`, configurations, migration) | `PdfTextExtractor`, `DocxTextExtractor`, `WordNumbering`, `ProcessingJobQueue` (SQL), `ProcessingSignal`, `DocumentProcessingWorker`, EF configurations |
| Api | `ProcessingController`, `GET documents/{id}/availability`, worker hosting (`AddDocumentProcessingWorker`) and configuration |
| Contracts (`Processing/`) | DTOs; `DocumentSummaryResponse.ProcessingStatus` and `AdminDashboardResponse.Processing` (optional, added at the end) |
| Web | Admin `ProcessingController` and views, `_ProcessingActions` partial, API client methods, dashboard/document page integration |

## Extraction

### PDF — PdfPig 0.1.16 (Apache-2.0)

- Opens the file from memory with lenient parsing; **encrypted PDFs are refused** (`PasswordProtected`), even when no
  user password is required, so owner restrictions are never bypassed.
- Per page: letters → words (`NearestNeighbourWordExtractor`) → blocks (`DocstrumBoundingBoxes`) → reading order
  (`UnsupervisedReadingOrderDetector`). Wrapped lines of a block are joined with spaces; a line break is kept before
  a list marker and after a line that ends well short of the block width (a hard break, e.g. "Policy ID: …" /
  "Version: …" metadata lines). Blocks are split where font size changes by > 15 % or weight changes.
- **Right-to-left text (pipeline 2.0):** PDF generators draw Arabic/Hebrew glyphs left to right in *visual* order,
  which PdfPig returns reversed. For every line containing right-to-left letters, letters of RTL words are read by
  descending x position, words are ordered by the line's base direction (majority script), and runs of left-to-right
  words (Latin, digits such as "VPN", "90") keep their own order. Presentation-form glyphs are folded by NFKC during
  normalization. Lines without RTL letters are unchanged. Warning added when used.
- **Page furniture (2.0):** text in the top/bottom 7.5 % of the page that is pagination ("12", "Page 3 of 9",
  "- 3 -", "صفحة 3 من 9") is removed; text there that repeats (digits ignored) on ≥ 2 pages and ≥ half of the pages
  with text is a running header/footer — its **first occurrence is kept** (so a classification marking is not lost),
  later repeats are removed. Counts are reported in a warning. Single-page margin text is never removed.
- Every block keeps its **1-based page number**. Page count limit: `MaximumPdfPages`.
- **Headings (heuristic):** short (≤ 150 chars, ≤ 3 lines), no terminal `. , ; :`, and font ≥ 1.15 × the median body
  size, or bold at body size on a single line of ≤ 12 words that does not read as a requirement (no "must", "shall",
  "should", "required", "يجب" …). Never headings: list items, "Label: value" lines, end markers ("End of Policy").
- **Title and levels (2.0):** the title is an unnumbered heading among the first blocks of the first page, before any
  numbered heading, strictly larger than every other heading (or as large, when the document numbers its sections).
  One level scale: title = 1; a numbered heading's level = numbering depth ("3" → 2, "3.2" → 3 under a title);
  an unnumbered heading takes the level of numbered headings with the same typography, else its typography rank, else
  sibling/child of the previous heading. Without a recognisable title, no title is assumed (conservative).
- **Layout markers (2.1):** blocks or lines that are only a section number ("1.2", "A.5.1"), a control identifier
  ("AC-2", "IA-5(1)"), an enumerator ("a.", "(c)") or a bullet are joined, by position, to the nearest text on the same
  baseline to their right ("1.2 TARGET AUDIENCE", "• item"); a block is split at each bulleted line so every item is its
  own list item. Lines on one baseline are always joined with a space.
- **More page furniture (2.1):** the left/right 10 % margins count as margins (vertical notices), and margin text
  repeated on ≥ 3 pages is a running header even when it changes per chapter.
- **Headings (2.1):** three or more heading-like blocks on one baseline are table header cells; each heading typography
  keeps one level throughout the document; blocks in the title typography directly below the title complete it;
  "Annex A" / "Appendix B" and "A.5.1" numbering set levels.
- **Tables (2.1):** conservative row reconstruction — ≥ 3 consecutive baselines with ≥ 3 horizontally separate cells (or
  2 cells ≤ 30 characters), all involved blocks inside the region → `TableRow` blocks "a | b | c" with `TableIndex`/
  `RowIndex`, a bold first row as header, continued across pages when the column count matches. Wrapped multi-line
  cells end a table; prose columns never qualify.
- Pages with images but no text are reported in `PagesRequiringOcr`. No text at all → job `RequiresOcr`
  (terminal, never retried). Mixed documents are Completed with a warning listing the pages.
- Verified with fictional PDFs: titles/metadata/numbered sections/end markers (the owner's manual-test layout),
  running headers and "Page n of N" footers over 2–4 pages, a 4-page standard with a 2,000-token section, bold
  requirement lines and labels, Latin accents, and Arabic/mixed Arabic-English lines drawn in visual order with
  shaped glyphs (embedded TrueType font). **Not verified:** real-world PDFs from specific generators, multi-column and
  complex table layouts, vertical text, PDF forms/annotations, RTL documents whose lines mix several direction runs
  with neutral punctuation between them (the simplified bidi handling may misplace such punctuation).

### DOCX — DocumentFormat.OpenXml 3.5.1 (MIT)

- Before parsing, the ZIP package is checked: entry count (`MaximumArchiveEntries`), total uncompressed size
  (`MaximumDecompressedBytes`), compression ratio (> 200:1 for entries > 1 MiB) and entry names (no `..`, absolute
  or backslash paths). The upload validator (Phase 2) already rejects macro-enabled packages.
- Opened read-only with `MaxCharactersInPart`; the SDK's XML readers prohibit DTDs, so **external entities are never
  resolved** (a DOCTYPE fails the job as `InvalidDocument`). Only the main document, styles, numbering, footnotes and
  endnotes parts are read; external relationships (hyperlinks, linked images), embedded objects, macros,
  headers/footers and comments are never followed, fetched or executed (verified with a listening socket that
  receives no connection).
- Body walked in order: paragraphs, tables, content controls (`sdt`). Headings come from outline level or `Heading N`
  styles (following `basedOn`); paragraphs with numbering are list items; tables produce one **TableRow** block per
  row (`cell | cell`), nested tables are flattened into their cell (warning). Text boxes are appended to their
  paragraph. Deleted revisions and field codes are excluded.
- **Title (2.0):** the first paragraph in the `Title` style is the document title (Level 1, `IsDocumentTitle`); all
  other headings move one level down so the title is the root of every heading path.
- **Automatic numbering (2.0):** `WordNumbering` reconstructs the labels Word shows ("1.", "2.1", "a)", "(iv)",
  "Article 5") from the numbering part, in document order: decimal (also zero-padded), upper/lower letter
  (a … z, aa, bb), upper/lower roman, multi-level templates, legal numbering, continuation across instances of one
  list and restarts (`startOverride`), numbering inherited from heading styles. The label is prefixed to the text.
  Bullets add no text; unsupported formats (ordinal words, CJK, …) add no label (warning) rather than a wrong one.
- **Table headers (2.0):** rows with Word's "repeat as header row" flag are `IsTableHeader`; without the flag, the
  first row counts only when it reads like column labels (≥ 2 non-empty cells, ≤ 60 chars, no digits, no final
  period) — so "Policy ID | FIC-1" metadata tables are not mistaken for headers.
- **Footnotes and endnotes (2.0):** a reference becomes "[n]" in the text and the note follows the referencing
  paragraph (or table row) as a Paragraph block "Footnote n: …" / "Endnote n: …" (no `ParagraphIndex`: it is not a
  body paragraph). Separator notes are ignored. Page headers/footers remain excluded (warning).
- Structural references instead of pages (DOCX has no fixed pages): `ParagraphIndex` = 1-based ordinal of
  **non-empty body paragraphs** (headings and list items included, table cells excluded); `TableIndex`/`RowIndex`
  1-based. **Page numbers are never invented.**

### Front matter and declared metadata (both formats, 2.0)

`ContentAssembler` treats the title as the root (also when it is the only top-level heading followed by deeper
ones), never lets a later heading outrank it, turns end markers styled as headings into text, and reads the
**declared identifier** ("Policy ID: …", "Document number | DOC-1", "رقم السياسة: …"; must contain a digit) and
**declared version** ("Version: 2.0", "Rev. 3", "الإصدار: 1.2") only from front matter (before the first section). They
are stored on the result (`DetectedTitle`, `DeclaredIdentifier`, `DeclaredVersion`) and are **distinct from the
system-managed version** (`DocumentVersions.VersionNumber`), which stays authoritative for retrieval and citations.

## Normalized document text and offsets

`ContentAssembler` normalizes each block (rules in `TextNormalizer`; summary in [document-chunking.md](document-chunking.md)),
drops blocks that become empty, and builds the **normalized document text**: all block texts in `BlockIndex` order
joined with `"\n\n"`. All `StartOffset`/`EndOffset` values (blocks and chunks) are zero-based UTF-16 positions in this
text — **not** byte offsets in the original file. The text is not stored separately; it is rebuilt exactly from the
blocks, so every chunk is verifiable: `chunk.Text == text[StartOffset..EndOffset]` and `ContentHash = SHA-256(chunk.Text)`.

Limits are enforced as failures (`ProcessingLimitExceeded`), never by truncation: nothing is published.

## Versions, generations and retrieval

- Processing is per **document version**. A new upload or new version automatically gets generation 1 of its own job
  (`Upload` / `NewVersion`). Earlier versions keep their own results.
- Each job carries a **generation** (1, 2, …) per version; retry and reprocess create the next generation as a new
  job. At most one result per version is **active** (filtered unique index). Publishing generation *n* supersedes
  *n − 1* in the same transaction; a failed reprocess leaves the previous result active.
- Archived documents keep their results but cannot be scheduled; employees never see them (access policy).
- **Phase 4 rule** (`RetrievalQueries.RetrievableChunks`): retrieve only chunks of the *active* result of the
  document's *current* version, for documents passing `DocumentAccessPolicy.FilterReadable` (archived excluded).
  A current version that is still processing or failed therefore contributes no chunks; old content is never presented
  as the new version. Citations: document title + version number + `CitationFormatter.SourceReference` (pages and
  section for PDF; section and paragraph range for DOCX), re-checked with `DocumentAccessPolicy.Evaluate`. From
  pipeline 2.0 each chunk also lists every section it covers (`DocumentChunk.Structure`), so an answer can cite the
  one section that supports it (`CitationFormatter.SectionReference`); see [document-chunking.md](document-chunking.md).

### Pipeline versions

| Version | Introduced | Content |
| --- | --- | --- |
| `spi-pipeline-1.0` | Phase 3 | Extraction, normalization, heading-aware chunking; chunk citation = first section only |
| `spi-pipeline-2.0` | Phase 3 refinement | PDF title/levels, end markers, metadata lines, page furniture, right-to-left order; Word title, automatic numbering, table headers, footnotes; declared metadata; section-aware chunking; per-chunk section/table structure; minimum section size |
| `spi-pipeline-2.1` | Production readiness | End markers with identifiers are text; several metadata fields per line; PDF: markers (section numbers, control IDs, enumerators, bullets) joined to their text on the same baseline, side-margin and chapter running headers, table header cells not headings, stable heading levels, split titles joined, annex numbering, table row reconstruction; dot leaders normalized. See [production readiness](../development/phase-3-production-readiness.md) |
| `spi-pipeline-2.2` | Real-world dataset (2026-12-02) | PDF words that the generator draws letter by letter from right to left (URLs, references, italic titles in RFC Editor PDFs; some NIST reference lists) are put back in visual order instead of being stored reversed. Horizontal left-to-right words only; right-to-left script words and rotated text are unchanged. Character and block counts are identical on the 109-file dataset. Chunk `CharacterCount` now counts Unicode code points (no pipeline change: same text and offsets). |
| `spi-pipeline-2.3` | Real-world dataset (2026-12-02) | Pages whose content is images of text (images present, < 200 body characters after headers/footers are removed, ≥ 25 % image coverage or ≥ 20 images) are recorded as requiring OCR; results report `TextCoverage` (Full / Partial / ImageBased when ≥ 50 % of pages need OCR) in the API and admin UI. Margin page labels such as roman numerals (`iv`) and section-prefixed labels (`G-1`, `ES-2`) are page furniture, so chunk end pages are no longer overstated. See [real-world dataset report](../development/phase-4-real-world-dataset-report.md). |

Every job, result and chunk stores the version that produced it. Results of an earlier version remain **valid
historical records** and stay retrievable (their chunks simply have no `Structure`). They are only reprocessed when
an administrator asks — per version (Reprocess) or in bounded batches (Document processing → "Reprocess batch",
`POST /api/v1/processing/backfill` with `reprocessOutdated: true`); the previous generation stays active until the
new one succeeds. The summary reports `outdatedResults`; rows and results show "Older pipeline".

## Security boundaries

Documents are untrusted input: no client paths (storage identifiers only, never exposed by the API), checksum
verification, size/page/block/character/archive limits, extraction timeout, no DTD/XXE, no external fetches, no
execution of content, no LLM or external service, sanitized failure messages (parser exception messages are never
stored or logged — they can quote content), no document text in logs or audit metadata (tested). Extracted text is
rendered by Razor HTML encoding only. **Extraction is not malware scanning.** Parsers run in-process: a parser that
ignores cancellation keeps its thread until it returns even though the job is failed at the timeout; production
deployments should isolate parsing (separate process/container with CPU/memory limits). See
[security-design.md](../security/security-design.md).
