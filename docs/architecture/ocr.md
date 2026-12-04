# Local OCR (Phase 4, pipeline `spi-pipeline-3.0`)

Pages of a PDF that are images (scans) or images of text are recognized locally and their text is added to the
document's content with **OCR provenance**. No external OCR API or cloud service is used; nothing leaves the machine.

## Components

| Component | Layer | Role |
| --- | --- | --- |
| `PdfTextExtractor` | Infrastructure | Reads the text layer and flags pages that need OCR: pages with images and no text, and pages with images, fewer than 200 body characters (after running headers/footers are removed) and ≥ 25 % image coverage or ≥ 20 images. |
| `IOcrEngine` | Application | Abstraction: `CheckAvailability()`, `RecognizeAsync(pdf, pages)`; never throws for engine failures. |
| `LocalOcrEngine` | Infrastructure | Runs the worker as a **separate process** per document: temporary input file (always deleted), time budget (pages × `SecondsPerPage` + 30 s, capped by `TimeoutSeconds`), memory limit (working set polled every 0.5 s; process tree killed above `MaximumWorkerMemoryMiB`), below-normal priority, cancellation kills the process tree, proxy variables removed, stderr never logged. |
| `SecurityPolicy.OcrWorker` | separate executable | Renders only the requested pages with **PDFium** (NuGet `PDFtoImage`) at `Dpi` and recognizes them with **Tesseract 5** (NuGet `TesseractOCR` 5.5.1, LSTM engine, `eng+ara`). Reads one JSON request on stdin, writes one JSON response on stdout (lines with text, mean word confidence, block/paragraph numbers and pixel boxes). A failure on one page is reported for that page. |
| `OcrMerge` | Application | Pure rules that turn OCR lines into content blocks (below). |
| `DocumentProcessor` | Application | Stage `RecognizingText` between extraction and normalization; records `OcrSummary` on the result. |

## Workflow

1. Extraction (unchanged) → `PagesWithoutText` (pages needing OCR).
2. OCR disabled → status `Disabled`; engine or language data missing → `Unavailable` (warning). Otherwise the first
   `MaximumPages` flagged pages are sent to the worker.
3. `OcrMerge`:
   - drops lines in the top and bottom 7.5 % of the page (running headers, footers, page numbers — the same band the
     text extractor treats as page furniture);
   - drops lines below `MinimumLineConfidence` (default 50) and lines with fewer than two letters (noise);
   - drops lines whose words (≥ 80 %) already appear in the text read from the same page — **no duplicated content**
     (a page with a text header and an image body keeps the header once, from the file);
   - groups the remaining lines into paragraphs (Tesseract block/paragraph), inserted **after the file text of the same
     page**, each block carrying `OcrConfidence` (mean word confidence, 0–100).
4. Normalization, chunking, embedding and retrieval are unchanged. A chunk's `OcrConfidence` is the lowest confidence of
   the OCR blocks it contains (null = text read from the file).
5. Status: `Completed` (every flagged page recognized), `Partial`, `Failed` (no usable text), `Disabled`, `Unavailable`,
   `NotRequired`. OCR never fails a processing job; a PDF that has no text at all even after OCR still ends as
   `RequiresOcr` with a reason.

## Transparency

- **Result**: `OcrStatus`, `OcrPages`, `OcrMeanConfidence`, `OcrEngine`, `OcrMilliseconds`; `PagesRequiringOcr` keeps the
  detection. `TextCoverage` counts only pages still without text after OCR. Warnings list recognized pages, pages
  without usable text, pages with low confidence (< `LowConfidenceThreshold`, default 75), time/memory stops and the
  page limit.
- **Administration → Processing**: badge "Includes OCR text"; details show OCR status, pages, mean confidence (labelled
  as an indicator, not a guarantee), engine and duration.
- **Citations**: a citation of an OCR-derived chunk shows an "OCR text" badge and "verify against the original page";
  the source page shows the lowest confidence, the PDF page and the link to the original file.
- **Generation**: evidence from OCR is marked `ocr_text: true`; the prompt tells the model that such text may contain
  recognition errors, not to state numbers, identifiers or quotations from it unless clearly legible, and to say when a
  value comes from OCR. The answer validator applies unchanged (every value must appear in the cited text).

## Configuration (`DocumentProcessing:Ocr`)

| Setting | Default | Development | Range |
| --- | --- | --- | --- |
| `Enabled` | `false` | `true` | |
| `WorkerPath` | `ocr-worker/SecurityPolicy.OcrWorker.dll` next to the API | | |
| `TessdataPath` | `%LOCALAPPDATA%/SecurityPolicyIntelligence/tessdata` | | |
| `Languages` | `eng+ara` | | Tesseract codes |
| `Dpi` | 300 | | 100–400 |
| `MaximumPages` | 300 | | 1–2 000 |
| `SecondsPerPage` | 60 | | 5–600 |
| `TimeoutSeconds` | 1 800 | | 30–7 200 |
| `MaximumWorkerMemoryMiB` | 2 048 | | 256–16 384 |
| `MinimumLineConfidence` | 50 | | 0–100 |
| `LowConfidenceThreshold` | 75 | | 0–100 |

Setup: `scripts/Initialize-Ocr.ps1` downloads `eng.traineddata` and `ara.traineddata` (tessdata_best 4.1.0, Apache-2.0,
SHA-256 pinned), builds the worker and runs the real-engine self-test.

## Choice of engine

Tesseract 5 (LSTM) with PDFium rendering was chosen over alternatives: it is local, open source (Apache-2.0 / BSD),
supports Arabic and English with official trained data, runs on CPU without a GPU (the GPU stays free for the language
models), and is available for .NET as a NuGet package that bundles the Windows native libraries (no system installer).
Rejected: Windows.Media.Ocr (Windows-only, language packs required); PaddleOCR/ONNX (large models, more integration
work, Arabic models less mature); a vision LLM in Ollama (no word-level confidence, may paraphrase or hallucinate text,
competes for the GPU); OCRmyPDF (rewrites the PDF, Python/Ghostscript dependencies). The worker uses `TesseractOCR`
5.5.1 because later versions depend on .NET 10 packages (the project stays on net9.0).

## Isolation and limits

PDF parsing for rendering and recognition are native code and the input is untrusted, so both run only in the worker
process, which holds no credentials, no database connection and no network configuration, and is killed on timeout,
memory excess or cancellation. **Limitations:** process isolation is not a sandbox (no seccomp/AppContainer, the
process runs as the API's user and could in principle open network connections); in production run the worker in a
locked-down container or sandbox. On Linux, install `libtesseract5`/`libleptonica` (the package bundles Windows
libraries only).

## Limitations

- OCR text can be wrong; confidence is an indicator only. Arabic-Indic control numbers (e.g. "٢-٣-١") are often
  misread; mixed English/Arabic lines can contain stray Latin fragments.
- Tables, columns and headings in scanned pages are not reconstructed (paragraph blocks only); citations of OCR text
  point to the page, not to a section.
- Only PDFs; images inside Word documents are not recognized.
- Rendering at 300 DPI takes ≈ 4–5 s per page on CPU (see the real-world dataset report).
