# Normalization, chunking and citation metadata (Phase 3, pipeline 2.0)

Implementation: `SecurityPolicy.Application/Processing/TextNormalizer.cs`, `ContentAssembler.cs`, `StructureRules.cs`,
`DocumentChunker.cs`, `CitationFormatter` / `RetrievalQueries` (`ProcessingAbstractions.cs`), `EmbeddingInput.cs`.
Pure, deterministic functions with unit tests; no AI and no external calls. The Phase 3 refinement (pipeline 2.0)
changed chunk boundaries and added per-chunk structure; the evaluation is in
[phase-3-refinement.md](../development/phase-3-refinement.md).

## Normalization (`TextNormalizer`)

The goal is retrieval-ready text without changing meaning. It never translates, summarizes, reorders, deduplicates
or removes words, numbers, dates, identifiers, section numbers, negations or punctuation.

1. CRLF, CR, NEL, U+2028 and U+2029 → LF; tab → space.
2. Removed: control characters (except LF), soft hyphen, zero-width space, word joiner, BOM, and bidirectional
   embedding/override/isolate controls (U+202A–202E, U+2066–2069, which can disguise text). Kept: ZWJ/ZWNJ and
   LRM/RLM/ALM (meaningful in Arabic/Persian).
3. Unicode **NFC**. NFKC only for presentation forms: Latin ligatures U+FB00–FB06 ("ﬁ" → "fi") and Arabic
   presentation forms U+FB50–FDFF, U+FE70–FEFE (e.g. lam-alef ligature → لا). Superscripts, full-width forms etc. kept.
3a. Dot leaders (≥ 5 dots, optionally spaced, as in contents pages and forms) → a single "…" (2.1): they are layout,
   and each dot would otherwise count as a token. Three- or four-dot ellipses are kept.
4. Other space separators (no-break, thin…) → space; per line, runs of spaces collapse and edges are trimmed.
5. ≥ 3 line breaks → one blank line (paragraph boundary kept); result trimmed; whitespace-only → empty.

Headings and table rows are normalized inline (line breaks → spaces). Hyphenation across PDF line breaks is **not**
undone (it cannot be distinguished from real hyphens such as "self-service").

## Token estimate (`TokenEstimator`)

Counts are **estimates**, labelled as such in the UI and API, not a specific model's tokenizer: each run of
letters/digits/marks counts ⌈len/4⌉ for Latin script and digits, ⌈len/2.5⌉ for other scripts (Arabic tokenizes more
densely); each other non-space symbol (punctuation, emoji as one surrogate pair) counts 1. For English prose this is
roughly within ±25 % of common BPE tokenizers. Phase 4 must re-count with the actual embedding model's tokenizer.

## Structure the chunker relies on (`ContentAssembler`)

- **Heading paths start at the document title** when one is detected (PDF title typography, Word `Title` style, or a
  single top-level heading above deeper ones); nothing outranks the title. `RootDepth` = 1 with a title, else 0.
- **Front matter** = blocks whose heading path is no deeper than the title (title, "Policy ID / Version / Owner"
  lines, a running header kept once): document metadata, not a policy section.
- Each block knows its owning heading (`SectionBlockIndex`) and the block indexes of its heading path. End markers
  ("End of Policy") are text in the last section, never a section.

## Chunking (`DocumentChunker`)

Options: target **500**, maximum **800**, overlap **80**, minimum **12** estimated tokens (configurable; validated so
that maximum ≥ target, overlap ≤ target / 2, minimum ≤ target / 2). The three original values were kept: the fixtures
show they are not what caused the observed problems (sections were combined because of the merge rule, not the size)
and no retrieval measurements exist yet to justify other values. Phase 4 should tune them with the evaluation below.

1. **Segments.** Paragraphs and list items are split into sentences (boundary after `. ! ? ؟ …`, optionally followed
   by closing quotes/brackets, then whitespace; or a line break — so "3.2" and "e.g.x" are not split). Headings and
   table rows stay whole. A segment above the maximum is split at whitespace; a single over-long "word" at text-element
   boundaries (never inside a surrogate pair or combining sequence). Each segment knows whether it is a **qualifier**
   (starts with "Exception", "However", "unless", "provided that", "Note", "باستثناء", "ما لم", …) and its
   **keep-together group**: all rows of a table that fits the target; an introductory paragraph ending with ":" plus
   the list or table it introduces (whole list if it fits the target, otherwise at least its first item).
2. **Section boundaries.** At every heading the open chunk ends, *unless*
   - it holds less than `MinimumTokens` of text (headings excluded) — a fragment such as a bare heading or a one-line
     section is merged forward; or
   - the heading opens a **subsection of the same top-level section** as the chunk ("2.1" or "2.2" after content of
     "2") and that subsection's own text still fits the target — related subsections such as rules and their
     exceptions stay together.

   Unrelated top-level sections are therefore **not** combined just to fill the target (the 1.0 behaviour that
   produced "Access Permissions + Account Termination + Policy Review" in one chunk). Front matter with text is a
   chunk of its own (a bare title leads the first section instead). This is not "one heading = one chunk": fragments
   merge, related subsections merge, long sections split.
3. **Long content.** When adding a segment would exceed the target, the chunk ends at the best boundary: the latest
   **section heading**; else the latest **block** boundary leaving ≥ half the target; else the latest **sentence**
   boundary leaving ≥ half the target; else the latest permitted boundary leaving ≥ `MinimumTokens`; else before the
   new segment. Boundaries inside a keep-together group, right before a qualifier, or right after a heading are not
   used. A heading never ends a chunk.
4. **Overlap.** A chunk that continues the same section starts with whole trailing sentences/rows of the previous
   chunk, up to the overlap budget (a sentence longer than the budget is not split for overlap). **No overlap across
   sections**: none before a heading, and only segments owned by the same section are repeated. Overlap is dropped if it
   would push the next chunk over the maximum.
5. **Tiny tail.** A final chunk with less than `MinimumTokens` of text joins the previous chunk when the result fits the
   target (both sections are cited).
6. **Guarantees** (unit-tested on every fixture and on four option sets): deterministic; no empty chunks; sequential
   `ChunkIndex`; every chunk ≤ maximum; every non-whitespace character covered (no content loss);
   `Text == normalizedText[StartOffset..EndOffset]`; SHA-256 `ContentHash`; every section with new text in a chunk is
   listed in its structure; overlap never crosses a section.

## Citation metadata per chunk

Columns (unchanged since 1.0):

| Field | Meaning |
| --- | --- |
| `DocumentId`, `DocumentVersionId`, `ResultId`, `Generation`, `PipelineVersion` | Exact provenance (composite FKs keep document/version/result consistent) |
| `ChunkIndex`, `StartOffset`, `EndOffset`, `ContentHash` | Position and SHA-256 in the normalized text of that result |
| `FirstBlockIndex`, `LastBlockIndex` | Source blocks (contiguous range) |
| `StartPage`, `EndPage` | PDF only: min/max page of the covered blocks; null for DOCX |
| `FirstParagraphIndex`, `LastParagraphIndex` | DOCX only: body-paragraph ordinals of the covered blocks |
| `SectionHeading`, `HeadingPath` | **Primary section** (2.0): the covered section with the most new text. In 1.0: the section of the first new segment |
| `EstimatedTokenCount`, `CharacterCount` | Estimate and exact UTF-16 length |

`Structure` (jsonb, pipeline 2.0+; null for 1.0 chunks) — `ChunkStructure`:

| Field | Meaning |
| --- | --- |
| `contentStartOffset` | Start of the chunk's own content; `[StartOffset, contentStartOffset)` is overlap repeated from the previous chunk (cite it there) |
| `primarySectionIndex` | Index of the primary section in `sections` |
| `sections[]` | Every section the chunk covers, in reading order: `headingPath`, `headingLevel`, `headingBlockIndex`, exact `startOffset`/`endOffset` of the part in this chunk, `firstBlockIndex`/`lastBlockIndex`, pages (PDF), paragraph range (DOCX), `estimatedTokens`, `isFrontMatter`, `isOverlapOnly`, plus the whole section's extent `sectionEndBlockIndex` and `sectionEstimatedTokens` (parent context) |
| `tables[]` | Rows of each table the chunk covers: `tableIndex`, `firstRowIndex`/`lastRowIndex`, the column header row (`headerRowIndex`, `headerText`) and `headerInChunk` |

`CitationFormatter.SourceReference` names **every** section with new text (never only the first): "Page 1, Sections
“2. Password Requirements”, “2.1 Multi-Factor Authentication”"; "Section “Access Permissions”, Paragraphs 9–13,
Table 1, Rows 1–4"; "Front matter, Paragraphs 1–4"; more than three sections → "… and N more". A span that contains
only a heading (e.g. the bare title) is not named when other sections are. `CitationFormatter.SectionReference(section)`
gives the reference for one section — what an answer should cite when that section supports it. Chunks without
structure (pipeline 1.0) keep the single-section form. Only locations that were actually extracted are used.

## Tables and lists

Each DOCX table row stays one block ("cell | cell | cell") so rows keep their columns. A table that fits the target
stays in one chunk; a larger table is split between rows, each chunk's structure carries the table's header row
(`headerText`), and the embedding context repeats it ("Table 1 columns: Record type | Classification | …") whenever
the header row is not inside the chunk — the source text itself is never altered. List items stay separate blocks
with their reconstructed numbering ("a)", "(ii)", "2.1"), share the section path of their introduction, and an
introduction ending with ":" is kept with (at least) its first item. PDF tables are extracted as text lines (no cell
structure); list markers typed in PDFs ("-", "•", "a)") are kept.

## Contextual embedding input (`EmbeddingInput`, for Phase 4)

The chunk text is the source of truth for citations and is never changed. The text to embed is built on demand:

```text
Document: <system title>
Document identifier: <declared identifier, when detected>
Category: <category>
Version: <system version> (the document states version <declared version>)
Section: <section path without the title>          (or "Sections: a; b" for multi-section chunks)
Table 1 columns: <header row>                       (only when the header row is not in the chunk)

<chunk text, exactly as stored>
```

It is computed from the stored chunk, its result (declared metadata) and the document (title, category, system
version), so nothing is duplicated in the database. The system-managed version is always the authoritative
"Version"; a version stated inside the document is shown only as a qualifier. Phase 4 should store
`EmbeddingInput.Hash(input)` with each vector and re-embed when it changes (document renamed or recategorised,
reprocessed). The administrator chunk preview shows this header ("Embedding context") for verification. Heading text
comes from the document and is untrusted: Phase 4 must treat it like chunk text (prompt-injection input).

## Parent-child retrieval readiness

No extra table is needed. Each covered section records `headingBlockIndex` and `sectionEndBlockIndex`, so the whole
parent section (including subsections) is the block range `[headingBlockIndex, sectionEndBlockIndex)` of the same
result, with `sectionEstimatedTokens` to decide whether it fits a prompt. `RetrievalQueries.SectionBlocks(db, chunk,
section)` returns those blocks in order (index `ResultId, BlockIndex`); the chunk must come from
`RetrievableChunks`, which applies the access policy. Recommended Phase 4 use: retrieve precise chunks, then expand
to the primary section when it is small (e.g. ≤ 1,500 tokens) or to neighbouring chunks of the same section
otherwise; de-duplicate overlap with `contentStartOffset`.

## Tables of contents (2.1)

Contents pages are kept (their headings are real text) but `StructureRules.IsTableOfContentsEntry` and
`TableOfContentsShare(text)` recognise normalized entries ("2.1 Scope … 7"). Phase 4 should down-rank chunks made
mostly of contents lines; without a "Contents" heading they are attributed to the preceding section.

## Evaluation still required (Phase 4)

These changes improve **structural** readiness (verified with fixtures); they do not prove better answers. Before
tuning further, Phase 4 should build a labelled question set over fictional and approved policies (questions →
expected section), and measure recall@k / MRR of section-level retrieval, citation precision (cited section actually
supports the answer), with the real embedding model's tokenizer, comparing chunk sizes (e.g. 300/500/800), with and
without the context header, and with/without parent expansion.
