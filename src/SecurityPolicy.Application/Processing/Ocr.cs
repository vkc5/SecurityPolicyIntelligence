using System.Text;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Processing;

/// <summary>
/// Local OCR configuration ("DocumentProcessing:Ocr"). OCR runs only on PDF pages detected as images or images of text,
/// in a separate worker process (see docs/architecture/ocr.md). No external service is ever used.
/// </summary>
public sealed class OcrOptions
{
    /// <summary>Runs OCR on pages that need it. When false, such pages are reported as needing OCR (status Disabled).</summary>
    public bool Enabled { get; set; }

    /// <summary>Path of SecurityPolicy.OcrWorker.dll; empty = the "ocr-worker" folder next to the application.</summary>
    public string WorkerPath { get; set; } = string.Empty;

    /// <summary>Folder with the Tesseract language data (eng.traineddata, ara.traineddata); empty = %LOCALAPPDATA%/SecurityPolicyIntelligence/tessdata.</summary>
    public string TessdataPath { get; set; } = string.Empty;

    /// <summary>Tesseract languages, e.g. "eng+ara".</summary>
    public string Languages { get; set; } = "eng+ara";

    /// <summary>Rendering resolution for recognition.</summary>
    public int Dpi { get; set; } = 300;

    /// <summary>At most this many pages of one document are recognized; further pages stay reported as needing OCR.</summary>
    public int MaximumPages { get; set; } = 300;

    /// <summary>Time budget per page; the worker is stopped when the whole budget (pages × seconds + 30 s, capped by TimeoutSeconds) is used.</summary>
    public int SecondsPerPage { get; set; } = 60;

    /// <summary>Upper bound for one document's OCR run.</summary>
    public int TimeoutSeconds { get; set; } = 1800;

    /// <summary>The worker process is stopped when its working set exceeds this.</summary>
    public int MaximumWorkerMemoryMiB { get; set; } = 2048;

    /// <summary>OCR lines with a lower mean word confidence (0–100) are discarded as unreliable.</summary>
    public int MinimumLineConfidence { get; set; } = 50;

    /// <summary>Pages whose kept OCR text has a lower mean confidence are listed in a warning as low-confidence.</summary>
    public int LowConfidenceThreshold { get; set; } = 75;

    public static string DefaultTessdataPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SecurityPolicyIntelligence", "tessdata");

    public string ResolvedTessdataPath => string.IsNullOrWhiteSpace(TessdataPath) ? DefaultTessdataPath : TessdataPath;

    internal void Validate(List<string> errors)
    {
        void Range(long value, long min, long max, string key)
        {
            if (value < min || value > max)
            {
                errors.Add($"DocumentProcessing:Ocr:{key} must be between {min} and {max}.");
            }
        }

        Range(Dpi, 100, 400, nameof(Dpi));
        Range(MaximumPages, 1, 2_000, nameof(MaximumPages));
        Range(SecondsPerPage, 5, 600, nameof(SecondsPerPage));
        Range(TimeoutSeconds, 30, 7_200, nameof(TimeoutSeconds));
        Range(MaximumWorkerMemoryMiB, 256, 16_384, nameof(MaximumWorkerMemoryMiB));
        Range(MinimumLineConfidence, 0, 100, nameof(MinimumLineConfidence));
        Range(LowConfidenceThreshold, 0, 100, nameof(LowConfidenceThreshold));
        if (string.IsNullOrWhiteSpace(Languages) || Languages.Length > 40 || !Languages.All(c => char.IsAsciiLetterLower(c) || c is '+' or '_'))
        {
            errors.Add("DocumentProcessing:Ocr:Languages must be Tesseract language codes such as \"eng+ara\".");
        }
    }
}

/// <summary>One recognized line. Coordinates are fractions (0–1) of the page width and height, origin top-left.</summary>
public sealed record OcrLine(string Text, double Confidence, int Block, int Paragraph, double Left, double Top, double Right, double Bottom);

/// <summary>Recognition result of one page; <see cref="Error"/> is set (an exception type name, never document text) when the page failed.</summary>
public sealed record OcrPageResult(int Page, IReadOnlyList<OcrLine> Lines, double MeanConfidence, int Milliseconds, string? Error = null);

public enum OcrFailureKind
{
    None,
    Unavailable,
    Timeout,
    MemoryLimit,
    WorkerFailed
}

/// <summary>What the OCR engine returned for a document. Pages missing from <see cref="Pages"/> were not recognized.</summary>
public sealed record OcrEngineResult(string Engine, IReadOnlyList<OcrPageResult> Pages, OcrFailureKind Failure, int Milliseconds, long PeakMemoryMiB = 0);

/// <summary>Local OCR of selected PDF pages. Implementations must not use any network service and must honour cancellation.</summary>
public interface IOcrEngine
{
    /// <summary>Whether the engine and its language data are installed; the reason is safe to show administrators.</summary>
    (bool Available, string? Reason) CheckAvailability();

    /// <summary>Recognizes the given 1-based pages. Never throws for engine failures: they are reported in the result.</summary>
    Task<OcrEngineResult> RecognizeAsync(ReadOnlyMemory<byte> pdf, IReadOnlyList<int> pages, CancellationToken cancellationToken);
}

/// <summary>
/// Turns OCR output into content blocks next to the text read from the file. Rules (pure, deterministic):
/// <list type="bullet">
/// <item>Lines in the top and bottom 7.5 % of the page are dropped: running headers, footers and page numbers, which
/// the text extractor also treats as page furniture.</item>
/// <item>Lines below <see cref="OcrOptions.MinimumLineConfidence"/> and lines with fewer than two letters are dropped as unreliable.</item>
/// <item>Lines whose words already appear in the text read from that page are dropped, so text is never duplicated
/// (a page with a text header and an image body keeps the header once, from the file).</item>
/// <item>The remaining lines are grouped into paragraphs (Tesseract's block/paragraph numbers) and inserted after the
/// file text of the same page, with their mean confidence: OCR provenance is kept on every block.</item>
/// </list>
/// </summary>
public static class OcrMerge
{
    private const double MarginBand = 0.075;

    public sealed record Outcome(RawExtraction Extraction, OcrSummary Summary, IReadOnlyList<string> Warnings);

    /// <param name="requested">Pages sent to the engine (a prefix of the pages that need OCR when the page limit applies).</param>
    public static Outcome Merge(RawExtraction raw, IReadOnlyList<int> requested, OcrEngineResult result, OcrOptions options)
    {
        var warnings = new List<string>();
        var ocrBlocks = new Dictionary<int, List<RawBlock>>();
        var lowConfidence = new List<int>();
        var failedPages = new List<int>();
        double weighted = 0;
        long characters = 0;
        foreach (OcrPageResult page in result.Pages.Where(p => requested.Contains(p.Page)).OrderBy(p => p.Page))
        {
            if (page.Error is not null)
            {
                failedPages.Add(page.Page);
                continue;
            }

            HashSet<string> existing = Words(string.Join(" ", raw.Blocks.Where(b => b.PageNumber == page.Page).Select(b => b.Text)));
            var kept = page.Lines
                .Where(l => l.Top >= MarginBand && l.Bottom <= 1 - MarginBand)
                .Where(l => l.Confidence >= options.MinimumLineConfidence && l.Text.Count(char.IsLetter) >= 2)
                .Where(l => !IsDuplicate(l.Text, existing))
                .ToList();
            var blocks = new List<RawBlock>();
            foreach (var paragraph in kept.GroupBy(l => (l.Block, l.Paragraph)))
            {
                string text = string.Join(" ", paragraph.Select(l => l.Text.Trim())).Trim();
                if (text.Length == 0)
                {
                    continue;
                }

                double confidence = Math.Round(paragraph.Sum(l => l.Confidence * l.Text.Length) / Math.Max(1, paragraph.Sum(l => l.Text.Length)), 1);
                blocks.Add(new RawBlock(ContentBlockType.Paragraph, text, page.Page, OcrConfidence: confidence));
                weighted += confidence * text.Length;
                characters += text.Length;
            }

            if (blocks.Sum(b => b.Text.Length) >= 20)
            {
                ocrBlocks[page.Page] = blocks;
                double pageConfidence = blocks.Sum(b => b.OcrConfidence!.Value * b.Text.Length) / blocks.Sum(b => b.Text.Length);
                if (pageConfidence < options.LowConfidenceThreshold)
                {
                    lowConfidence.Add(page.Page);
                }
            }
            else
            {
                failedPages.Add(page.Page);
            }
        }

        int[] recognized = [.. ocrBlocks.Keys.Order()];
        int needed = raw.PagesWithoutText.Count;
        int notAttempted = needed - requested.Count;
        bool engineProblem = result.Failure != OcrFailureKind.None || result.Pages.Any(p => p.Error is not null) ||
                             requested.Any(p => result.Pages.All(r => r.Page != p));
        OcrStatus status = result.Failure == OcrFailureKind.Unavailable ? OcrStatus.Unavailable
            : recognized.Length == 0 ? (engineProblem ? OcrStatus.Failed : OcrStatus.NoTextFound)
            : recognized.Length == needed ? OcrStatus.Completed
            : OcrStatus.Partial;

        if (result.Failure is OcrFailureKind.Timeout or OcrFailureKind.MemoryLimit or OcrFailureKind.WorkerFailed)
        {
            warnings.Add(result.Failure switch
            {
                OcrFailureKind.Timeout => "OCR was stopped because it exceeded its time limit; pages not recognized still need OCR.",
                OcrFailureKind.MemoryLimit => "OCR was stopped because it exceeded its memory limit; pages not recognized still need OCR.",
                _ => "The OCR worker failed; pages not recognized still need OCR."
            });
        }

        if (notAttempted > 0)
        {
            warnings.Add($"Only the first {requested.Count} of {needed} pages that need OCR were recognized (limit DocumentProcessing:Ocr:MaximumPages).");
        }

        if (recognized.Length > 0)
        {
            warnings.Add($"{recognized.Length} page(s) contain text recognized by OCR (pages {Pages(recognized)}). OCR text may contain recognition errors; " +
                         "check citations of OCR text against the original page.");
        }

        if (failedPages.Count > 0)
        {
            warnings.Add($"OCR found no usable text on {failedPages.Count} page(s) (images without text, or text below the confidence threshold): {Pages(failedPages)}.");
        }

        if (lowConfidence.Count > 0)
        {
            warnings.Add($"Low OCR confidence (below {options.LowConfidenceThreshold}) on page(s) {Pages(lowConfidence)}: values and identifiers from these pages are especially unreliable.");
        }

        var lastBlockOfPage = new Dictionary<int, int>();
        for (int i = 0; i < raw.Blocks.Count; i++)
        {
            if (raw.Blocks[i].PageNumber is int p)
            {
                lastBlockOfPage[p] = i;
            }
        }

        var merged = new List<RawBlock>(raw.Blocks.Count + ocrBlocks.Values.Sum(b => b.Count));
        var pending = new SortedDictionary<int, List<RawBlock>>(ocrBlocks);
        for (int i = 0; i < raw.Blocks.Count; i++)
        {
            RawBlock block = raw.Blocks[i];
            // OCR text of earlier pages goes before the first file text of a later page.
            while (block.PageNumber is int page && pending.Count > 0 && pending.Keys.First() < page)
            {
                int earlier = pending.Keys.First();
                merged.AddRange(pending[earlier]);
                pending.Remove(earlier);
            }

            merged.Add(block);
            if (block.PageNumber is int current && lastBlockOfPage[current] == i && pending.Remove(current, out List<RawBlock>? same))
            {
                merged.AddRange(same); // after the last file block of the same page
            }
        }

        foreach (List<RawBlock> rest in pending.Values)
        {
            merged.AddRange(rest);
        }

        var summary = new OcrSummary(status, recognized, characters == 0 ? null : Math.Round(weighted / characters, 1), result.Engine,
            result.Milliseconds);
        return new Outcome(raw with { Blocks = merged }, summary, warnings);
    }

    /// <summary>Summary when no engine ran (OCR disabled or unavailable) although pages need OCR.</summary>
    public static OcrSummary NotRun(OcrStatus status) => new(status, [], null, null, null);

    private static bool IsDuplicate(string line, HashSet<string> existing)
    {
        if (existing.Count == 0)
        {
            return false;
        }

        HashSet<string> words = Words(line);
        return words.Count > 0 && words.Count(existing.Contains) >= Math.Ceiling(words.Count * 0.8);
    }

    /// <summary>Distinct words of at least three letters or digits (NFKC, lower case) for duplicate detection.</summary>
    private static HashSet<string> Words(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var current = new StringBuilder();
        foreach (char c in text.Normalize(NormalizationForm.FormKC) + " ")
        {
            if (char.IsLetterOrDigit(c))
            {
                current.Append(char.ToLowerInvariant(c));
                continue;
            }

            if (current.Length >= 3)
            {
                set.Add(current.ToString());
            }

            current.Clear();
        }

        return set;
    }

    private static string Pages(IEnumerable<int> pages)
    {
        List<int> list = [.. pages.Order()];
        return string.Join(", ", list.Take(40)) + (list.Count > 40 ? ", …" : string.Empty);
    }
}
