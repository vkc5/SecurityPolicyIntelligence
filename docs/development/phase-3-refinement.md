# Phase 3 refinement — extraction, chunking and RAG readiness (pipeline 2.0)

> Followed by pipeline 2.1 (2026-12-01): see [phase-3-production-readiness.md](phase-3-production-readiness.md).

Date: 2026-12-01. Scope: the owner's request after manual testing of Phase 3 — review and refine PDF/DOCX structure
detection, normalization, chunking, section hierarchy and citation metadata before Phase 4. No embeddings, pgvector,
external AI or chat were added. All changes are uncommitted on `main` (the owner handles Git).

Related: [chunking](../architecture/document-chunking.md) · [pipeline](../architecture/document-processing-pipeline.md) ·
[configuration](document-processing-configuration.md) · [schema](../database/schema.md) · [Phase 3 verification](phase-3-verification.md).

## 1. Method

The owner's two manual-test documents were not read (real data stays untouched). Fictional documents with the same
layout were built in code (`tests/Shared/PolicyFixtures.cs`): a 2-page PDF password policy (title, metadata lines,
numbered sections, a list, an exception, "End of Policy", running header and "Page n of N" footer), a 4-page PDF
standard with a ~2,000-token section, an Arabic PDF written the way PDF generators write right-to-left text (shaped
glyphs in visual order), an access-control DOCX (Title style, metadata, short sections, list, table), a DOCX with Word
automatic numbering, a list restart, roman numerals, a 31-row table with a repeated header row and a footnote, and
an Arabic/mixed DOCX. The 1.0 pipeline was run on them first (the "before" outputs below), then the refined one.

## 2. Issues found and root causes

| # | Issue (observed on the fixtures, matching the owner's report) | Root cause |
| --- | --- | --- |
| 1 | PDF title Level 3, numbered sections Level 1, "End of Policy" Level 3 nested under section 5; the title disappeared from every section path | Two unrelated level scales: numbered headings used numbering depth, others font-size buckets; no notion of a document title or end marker |
| 2 | First PDF chunk = header + title + metadata + Purpose (+ more), cited only as "Page 1" or the title | Sections were merged while the open chunk was < 20 % of the target (100 tokens), so short sections accumulated; the citation used only the section of the chunk's first segment |
| 3 | DOCX chunk "Access Permissions + Account Termination + Policy Review" cited only "Access Permissions" | Same merge rule and single-section citation |
| 4 | DOCX title and sections both Level 1 | Word `Title` style mapped to Level 1 like `Heading 1`, so the first section replaced the title in the path |
| 5 | "Page 1 of 2" and the running header inserted inside section 2.1 and into chunk text | No page-furniture handling |
| 6 | PDF metadata lines run together ("Policy ID: … Version: 2.0 Effective date: …") | All lines of a layout block were joined with spaces |
| 7 | **Arabic text from realistic PDFs reversed** ("سياسة" → "ةسايس") | PdfPig returns glyphs in drawing (visual) order; the old test only covered unrealistic logical-order PDFs |
| 8 | Word automatic numbering ("1.", "2.1", "a)") missing; footnotes dropped | Numbering and footnotes parts were not read |
| 9 | Large table split without its header; one chunk mixed "2.1/2.2" with the "Data Retention" table, cited as "Handling Confidential Information" | No table header concept; boundaries chosen only by size; single-section citation |
| 10 | Overlap could carry text of one section into the next section's chunk | Overlap was limited only at heading breaks, not at size-based splits inside merged sections |
| 11 | Warning text showed ", 2026" instead of "…" for more than 50 OCR pages | Earlier tooling turned a `…` escape into the digits "2026" (fixed) |

## 3. Improvements (pipeline `spi-pipeline-2.0`)

- **PDF structure:** title detection; one level scale (title 1, numbering depth, typography of numbered headings);
  "Label: value" lines, end markers and bold requirement sentences are never headings; hard line breaks kept; page
  numbers removed and repeated running headers/footers removed after their first occurrence; right-to-left lines
  restored to reading order (mixed Arabic–English and digits included).
- **DOCX structure:** Title style is the root; automatic numbering reconstructed (decimal, letters, roman,
  multi-level, legal, continuation, restart); table header rows flagged; footnotes/endnotes placed after their
  paragraph with "[n]" markers.
- **Assembly:** declared identifier and version detected from front matter (stored separately from the system
  version); title can never be outranked; end markers styled as headings become text.
- **Chunking:** section boundaries respected; fragments (< `ChunkMinimumTokens`, default 12) merged; related
  subsections merged when they fit; unrelated top-level sections never combined to fill the target; front matter
  separate; keep-together groups (small tables, introduction + first item); no boundary before qualifiers; overlap
  only inside a section; tiny final section joins the previous chunk. Target/maximum/overlap unchanged (500/800/80).
- **Citations:** `DocumentChunk.Structure` (jsonb) lists every covered section and table with exact offsets, pages or
  paragraphs, parent-section extent and the overlap boundary; the chunk's `SectionHeading` is now the primary section
  (most new text); references name every section; `SectionReference` cites one section.
- **Contextual embeddings (design + builder, no embeddings):** `EmbeddingInput` header (title, declared identifier,
  category, system version with declared version as a qualifier, section path, table columns) + unchanged chunk text,
  computed on demand, with a hash for staleness detection. Shown to administrators as "Embedding context".
- **Parent-child readiness:** section extents in the structure + `RetrievalQueries.SectionBlocks`; no new table.
- **Compatibility:** pipeline version bumped; 1.0 results remain valid and served; "Older pipeline" indicators;
  explicit "Reprocess batch" (audited `processing.backfill_scheduled` with `mode=reprocess_outdated`).

### Decisions and trade-offs

- *Conservative structure detection.* A title is assumed only when it clearly stands out; bold text that reads as a
  requirement stays a paragraph. Repeated headers keep their first occurrence rather than vanishing (a classification
  marking is not lost); only pure page numbers are dropped. Missing structure falls back to the 1.0 behaviour.
- *Small, precise chunks over filled ones.* Short distinct sections (30–60 tokens) now become their own chunks. With
  the context header they embed with their document and section; merging them hurt citation precision. Fragments
  below ~one short sentence are still merged. This is a judgement for retrieval precision, not a measured gain.
- *Front matter as its own chunk.* Metadata answers questions such as "Who owns the policy?" and must not be cited as
  a section.
- *No duplication.* Structure is a compact jsonb per chunk; parent text and embedding input are derived from stored
  blocks/documents, never stored again. Chunk text and offsets remain the single source of truth.
- *Simplified bidi.* RTL restoration orders words by position and keeps left-to-right runs; it is not a full Unicode
  bidi implementation (see limitations).
- *Numbering labels are added to the text.* They are what readers see and cite ("Section 2.1"); unsupported formats
  produce no label rather than a guessed one.

## 4. Before and after (fixtures, default options 500/800/80)

**PDF password policy** (owner's PDF layout) — before: 19 blocks, 4 chunks; after: 16 blocks, 6 chunks.

| Before (1.0) | After (2.0) |
| --- | --- |
| C0 "Page 1" — header, title, metadata, 1. Purpose | C0 "Page 1, Front matter" — header (kept once), title, metadata lines |
| C1 "Pages 1–2, Section “2. Password Requirements”" — 2, 2.1, *"Page 1 of 2"*, *running header* | C1 "Page 1, Section “1. Purpose”" |
| C2 "Page 2, Section “3. Password Rotation”" — sections 3 **and 4** | C2 "Page 1, Sections “2. Password Requirements”, “2.1 Multi-Factor Authentication”" (exception kept with its rule) |
| C3 "Page 2, Section “5. Policy Review”" — 5, End of Policy, *"Page 2 of 2"* | C3 "Page 2, Section “3. Password Rotation”" · C4 "Page 2, Section “4. Account Lockout”" · C5 "Page 2, Section “5. Policy Review”" (with "End of Policy") |

Heading levels before → after: title 3 → 1, "1. Purpose"… 1 → 2, "2.1 …" 2 → 3, "End of Policy" heading → paragraph.
Detected metadata: title, `FIC-SEC-002`, declared version `2.0`.

**DOCX access control** (owner's DOCX layout) — before: 2 chunks; after: 6 chunks.

| Before (1.0) | After (2.0) |
| --- | --- |
| C0 "Section “Fictional Employee Access Control Policy”, Paragraphs 1–13" — title, metadata, Purpose, Scope, Access Permissions, table | "Front matter, Paragraphs 1–4" · "Section “Purpose”, Paragraphs 5–6" · "Section “Scope”, Paragraphs 7–8" · "Section “Access Permissions”, Paragraphs 9–13, Table 1, Rows 1–4" |
| C1 "Section “Account Termination”, Paragraphs 14–17" — Termination **and Policy Review** | "Section “Account Termination”, Paragraphs 14–15" · "Section “Policy Review”, Paragraphs 16–17" |

**DOCX data classification** — before: 5 chunks, no numbering, footnote lost, C1 "Section “Handling Confidential
Information”, Paragraphs 10–19" mixed 2.1, 2.2, the next top-level section and table rows 1–10; table chunks without
headers. After: 7 chunks — "Sections “2. Classification Levels”, “2.1 Handling Confidential Information”, “2.2
Labelling”, Paragraphs 5–17"; "Section “3. Data Retention Schedule”, Paragraphs 18–19, Table 1, Rows 1–13", then
"Table 1, Rows 12–24" and "Rows 23–31" whose metadata and embedding context carry "Record type | Classification |
Retention period | Disposal method"; "Section “4. Exceptions”, Paragraphs 20–23" with "Footnote 1: …".

**Long PDF standard** — before: 7 chunks, the first covering header, title, metadata, Scope and R01–R06 as "Page 1";
after: 8 chunks — front matter, "1. Scope", five chunks of "2. Remote Access Requirements" (pages 1–4), "3. Exceptions".

**Arabic PDF** — before: every Arabic word reversed (e.g. "ةيبيرجتلا رورملا تاملك ةسايس"); after: "سياسة كلمات المرور
التجريبية", "يجب استخدام VPN عند الوصول عن بعد.", "يجب تغيير كلمة المرور كل 90 يوما." — title detected, sections
"الغرض" and "المتطلبات" cited separately.

Embedding context example (password policy, chunk for section 3):

```text
Document: Fictional Password Management Policy
Document identifier: FIC-SEC-002
Category: Information Security
Version: 1 (the document states version 2.0)
Section: 3. Password Rotation
```

### Long-section overlap verification

In the 4-page standard, "2. Remote Access Requirements" (~2,050 estimated tokens) is split into 5 chunks of
414–493 tokens. Each continuation chunk starts with exactly one whole requirement repeated from the previous chunk
(185–272 characters, ≤ 80 estimated tokens) and never with a fragment; the first chunk of the section and the
"3. Exceptions" chunk have no overlap; the introduction "The following requirements apply…" is in the same chunk as
R01; no "However, …" qualifier starts a chunk. The same properties are asserted for four option sets in unit tests.

## 5. Database and migration

`20261201101432_Phase3RefinementStructure` (additive): `DocumentChunks.Structure jsonb NULL`,
`ExtractedContentBlocks.IsTableHeader boolean NOT NULL DEFAULT false`, `DocumentProcessingResults.DetectedTitle`,
`DeclaredIdentifier`, `DeclaredVersion` (nullable). Applied to `securitypolicy_app_db` on 2026-12-01 after a
`pg_dump` backup (scratchpad file `securitypolicy_app_db-before-phase3-refinement.dump`, verified with `pg_restore -l`):
row counts identical before/after (2 users, 4 documents, 5 versions, 7 jobs, 4 results, 8 chunks, 64 audit rows),
existing chunks keep `Structure = NULL`, no job created, no pending model changes; `securitypolicy_db` untouched.

## 6. Automated tests

`$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build` — **161 unit + 106 integration = 267 passed, 0 failed, 0
skipped** (before the refinement: 116 + 102). Build 0 warnings/0 errors; `dotnet format whitespace` clean; no
vulnerable packages.

New: 45 unit tests (`Phase3/RefinementTests.cs`: PDF structure 11, DOCX structure 5, Word numbering 1, assembler 4,
chunking 18 — 10 facts plus theories over 5 fixtures and 3 option sets with full invariants, citation/embedding 5, options 1),
4 integration tests (`Phase3/ProcessingRefinementTests.cs`: DOCX end to end with jsonb round-trip, parent-section
query and embedding header; 1.0 → 2.0 compatibility and explicit reprocess; Arabic DOCX; employee access denied).
Changed existing assertions (intended behaviour changes): a "3.2" heading under a detected title is Level 3 (was 2);
the Unicode PDF test now draws Arabic in visual order like real PDFs (the old one drew it in an order no renderer
uses); two integration tests now expect front matter as its own chunk and per-section references; one test reads
the pipeline version from the constant.

## 7. Runtime verification

Disposable PostgreSQL 17 container, temporary storage/keys, `Email:Enabled=false`, no User Secrets, fictional
administrator; API (worker on) and MVC from the build output. 6 fictional documents uploaded and processed (0.02–0.41 s
each). 64/65 checks passed in the scripted run; the one failure was the check itself (it looked for literal curly
quotes, which Razor HTML-encodes) and the corrected page checks passed 6/6. Verified: exact chunk offsets/hashes, no
content loss, ≤ 800 tokens, every chunk cites every section it contains, context header separate from text, PDF levels/
end marker/page furniture/metadata, long-section overlap, Arabic PDF order, DOCX citations/table header/numbering/
footnote/large table, simulated 1.0 generation served and reported as outdated, nothing reprocessed automatically,
"Reprocess batch" through the MVC form → generation 2 with pipeline 2.0, generation 1 unchanged, DB invariants (one
active result per version, every 2.0 chunk has a structure object). Logs: 0 errors, no document text, no password.
Headless Chrome (1440/820/390 px), 18 page renders of the processing pages: no console errors, no CSP violations, no
horizontal overflow; screenshots reviewed (one label refined: front matter before the title is labelled as such).
Real environment after migration: API/MVC `https` profiles healthy, worker started, 0 errors, no jobs created.
All started processes stopped; disposable container removed; `securitypolicy-postgres` kept running.

## 8. Remaining limitations

- Structure detection is heuristic. Unverified: real PDFs from specific generators, multi-column and complex table
  layouts (PDF tables are text lines without cells), scanned PDFs (no OCR), vertical text, forms/annotations.
- RTL handling is a simplified bidi: neutral punctuation between runs of different direction can be misplaced;
  Hebrew is handled like Arabic but untested.
- Word: page headers/footers, comments, text in shapes outside paragraphs and unsupported numbering formats are not
  extracted; numbering assumes Word's default continuation rules (`lvlRestart` and some legacy settings ignored).
- Running headers on only some pages, or footers containing changing text other than numbers, are kept.
- Token counts are estimates; chunk sizes not yet tuned on measured retrieval quality.
- No empirical claim about answer accuracy is made: the evaluation in [document-chunking.md](../architecture/document-chunking.md#evaluation-still-required-phase-4)
  is required in Phase 4.
- The owner's existing documents keep pipeline 1.0 results until reprocessed (explicit action).
- Earlier Phase 3 limitations still apply (in-process parsers, no malware scanning, .NET 9 support, no MFA, …).

## 9. Manual acceptance steps

1. Build and run as usual (Visual Studio, `https` profiles for SecurityPolicy.Api and SecurityPolicy.Web). The
   migration is already applied to `securitypolicy_app_db`; elsewhere run
   `$env:ASPNETCORE_ENVIRONMENT='Development'; dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api`.
2. Administration → Document processing: the figures are unchanged; the new card text says how many current
   versions were "processed with an older pipeline", and rows show "Older pipeline". Nothing has been reprocessed.
3. Reprocess: either open a version and choose **Reprocess**, or use **Reprocess batch** (current versions only).
   Confirm the dialog; use Refresh until generation 2 is Completed.
4. Password Management Policy v2 → **Text and blocks**: title Level 1, numbered sections Level 2, "End of Policy" a
   Paragraph, no "Page n of N" blocks. **Chunks**: each chunk lists the sections it covers (primary marked in red), the
   reference names every section, "Embedding context" shows document, identifier, category and versions.
5. Employee Access Control Policy → **Chunks**: "Access Permissions", "Account Termination" and "Policy Review" are
   separate; the table chunk shows "includes the column header row". **Details**: detected title / declared
   identifier / declared version appear in the active result.
6. Optional: upload a fictional Word document with automatic numbering, a table with a header row and a footnote,
   and a fictional Arabic PDF exported from Word; check numbering labels, "Column headers", the footnote after its
   paragraph and readable Arabic.
7. Generation history: on the version's details page the previous generation remains listed; its chunks (URL
   `…/Chunks/{versionId}?generation=1`) are unchanged and show "Covered sections are recorded from pipeline 2.0".
8. Sign in as an employee: processing pages remain unavailable; the document page still shows only "Search readiness".
9. When satisfied, delete the scratchpad backups (they contain password hashes).

## 10. Phase 4 readiness assessment

Ready structurally: access-filtered retrieval of current, active chunks; exact, verifiable chunk text and offsets;
per-section citations with pages/paragraphs/table rows; primary section per chunk; parent-section expansion without
duplicated storage; a deterministic context header for contextual embeddings with a staleness hash; pipeline
versioning with explicit reprocessing. Still to do in Phase 4: pgvector/embedding storage keyed by chunk id + input
hash, the model's real tokenizer (re-check the 800 maximum), the labelled retrieval evaluation, prompt-injection
handling of document text (including headings), access re-checks when serving citations, and a decision on reprocessing
existing documents with pipeline 2.0 before indexing them.
