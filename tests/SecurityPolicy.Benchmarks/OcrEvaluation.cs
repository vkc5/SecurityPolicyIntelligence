using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using SecurityPolicy.Application.Processing;
using SecurityPolicy.Infrastructure.Processing;

namespace SecurityPolicy.Benchmarks;

/// <summary>
/// OCR quality against references (not against OCR confidence). Usage:
/// <c>--ocr-eval &lt;dataset files folder&gt; --reference &lt;text-based DCC pdf&gt; --worker &lt;SecurityPolicy.OcrWorker.dll&gt; --out &lt;report.md&gt;</c>.
/// <list type="bullet">
/// <item>Arabic: every page of the image-based NCA DCC-1:2022 edition is recognized and compared with the same page of
/// NCA's text-based edition of the same publication (text read by the application's extractor).</item>
/// <item>English, tables and mixed text: pages that have a text layer are rendered, recognized and compared with their
/// own text layer.</item>
/// </list>
/// Metrics after normalization (NFKC, lower case, Arabic diacritics/tatweel removed, alef/yeh/teh-marbuta variants
/// unified, punctuation removed, whitespace collapsed): character error rate (Levenshtein / reference length) and word
/// recall/precision (multisets of words of two or more characters). The OCR side drops lines in the top and bottom 7.5 %
/// and lines below the configured confidence, exactly as the pipeline does; the reference side is the extractor's
/// output, which also removes running headers and footers.
/// </summary>
internal static class OcrEvaluation
{
    private sealed record Case(string Group, string File, int Page, string Note, string? ReferenceFile = null, int? ReferencePage = null);

    private static readonly Case[] Cases =
    [
        new("English", "sp800-53r5.pdf", 66, "control catalogue (AC-7)"),
        new("English", "sp800-63b-4.pdf", 25, "numbered requirements"),
        new("English", "rfc9325.pdf", 6, "RFC (monospaced layout)"),
        new("English", "csf2.pdf", 8, "framework prose"),
        new("English", "fips199.pdf", 6, "standard"),
        new("English", "sp800-207.pdf", 15, "numbered tenets"),
        new("English", "nca-gecc.pdf", 7, "NCA English guide"),
        new("Table", "cvss31.pdf", 16, "severity table"),
        new("Table", "cisa-ssvc.pdf", 3, "decision table"),
        new("Mixed", "nca-ecc2-ar.pdf", 5, "contents page, Arabic with English terms"),
        new("Arabic (text page)", "itu-ncs-guide-ar.pdf", 22, "Arabic text page re-recognized")
    ];

    public static int Run(string folder, string reference, string worker, string output)
    {
        var options = new OcrOptions();
        string tessdata = options.ResolvedTessdataPath;
        var rows = new List<string>();
        var summary = new Dictionary<string, List<(double Cer, double Recall, double Precision, int Ms)>>();
        var measuring = new ExtractionLimits(10_000, 200_000, 20_000_000, 10_000, 1024L * 1024 * 1024);

        // Arabic: image edition (dataset) against the text edition (reference), page by page.
        int pages = UglyToad.PdfPig.PdfDocument.Open(Path.Combine(folder, "nca-dcc-ar.pdf")).NumberOfPages;
        Dictionary<int, string> referenceText = PageTexts(reference, measuring);
        Response dcc = Recognize(worker, Path.Combine(folder, "nca-dcc-ar.pdf"), [.. Enumerable.Range(1, pages)], tessdata, "eng+ara");
        foreach (Page page in dcc.Pages)
        {
            string hypothesis = Kept(page, options);
            string expected = referenceText.GetValueOrDefault(page.Number) ?? string.Empty;
            if (Normalize(expected).Length < 50)
            {
                continue; // cover or image-only page in the reference edition too
            }

            Add("Arabic (image edition vs text edition)", $"nca-dcc-ar p{page.Number}", expected, hypothesis, page.Milliseconds, "DCC-1:2022");
        }

        foreach (Case c in Cases)
        {
            string file = Path.Combine(folder, c.File);
            string expected = PageTexts(file, measuring).GetValueOrDefault(c.Page) ?? string.Empty;
            Response response = Recognize(worker, file, [c.Page], tessdata, c.Group == "English" || c.Group == "Table" ? "eng" : "eng+ara");
            Add(c.Group, $"{Path.GetFileNameWithoutExtension(c.File)} p{c.Page}", expected, Kept(response.Pages[0], options), response.Pages[0].Milliseconds, c.Note);
        }

        var md = new StringBuilder();
        md.AppendLine("# OCR evaluation (local Tesseract 5, tessdata_best 4.1.0, 300 DPI)");
        md.AppendLine();
        md.AppendLine($"Generated {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC. CER = character error rate (lower is better); recall/precision over words.");
        md.AppendLine();
        md.AppendLine("| Group | Pages | Mean CER | Median CER | Word recall | Word precision | Mean ms/page |");
        md.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: |");
        foreach ((string group, var list) in summary)
        {
            double[] cers = [.. list.Select(l => l.Cer).Order()];
            md.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"| {group} | {list.Count} | {list.Average(l => l.Cer):P1} | {cers[cers.Length / 2]:P1} | {list.Average(l => l.Recall):P1} | {list.Average(l => l.Precision):P1} | {list.Average(l => l.Ms):F0} |"));
        }

        md.AppendLine();
        md.AppendLine("| Page | Note | Reference chars | CER | Word recall | Word precision | ms |");
        md.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: |");
        rows.ForEach(r => md.AppendLine(r));
        md.AppendLine();
        md.AppendLine($"Worker peak working set (Arabic run, {pages} pages): {dcc.PeakWorkingSetMiB} MiB.");
        File.WriteAllText(output, md.ToString());
        Console.WriteLine(md.ToString());
        return 0;

        void Add(string group, string label, string expected, string hypothesis, int ms, string note)
        {
            string e = Normalize(expected), h = Normalize(hypothesis);
            double cer = e.Length == 0 ? 1 : Math.Min(1, Levenshtein(e, h) / (double)e.Length);
            (double recall, double precision) = WordOverlap(e, h);
            (summary.TryGetValue(group, out var list) ? list : summary[group] = []).Add((cer, recall, precision, ms));
            rows.Add(string.Create(CultureInfo.InvariantCulture, $"| {label} | {note} | {e.Length} | {cer:P1} | {recall:P1} | {precision:P1} | {ms} |"));
        }
    }

    /// <summary>The application's extractor output per page (furniture removed, Arabic reading order restored).</summary>
    private static Dictionary<int, string> PageTexts(string file, ExtractionLimits limits)
    {
        RawExtraction raw = new PdfTextExtractor().Extract(File.ReadAllBytes(file), limits, CancellationToken.None);
        return raw.Blocks.Where(b => b.PageNumber is not null).GroupBy(b => b.PageNumber!.Value)
            .ToDictionary(g => g.Key, g => string.Join("\n", g.Select(b => b.Text)));
    }

    /// <summary>The OCR text the pipeline would keep: lines outside the margin bands at or above the confidence threshold.</summary>
    private static string Kept(Page page, OcrOptions options) =>
        string.Join("\n", page.Lines.Where(l => page.HeightPixels > 0 && l.Top / (double)page.HeightPixels >= 0.075 &&
                                               l.Bottom / (double)page.HeightPixels <= 0.925 && l.Confidence >= options.MinimumLineConfidence)
            .Select(l => l.Text));

    internal static string Normalize(string text)
    {
        var builder = new StringBuilder(text.Length);
        bool space = true;
        foreach (char raw in text.Normalize(NormalizationForm.FormKC).ToLowerInvariant())
        {
            char c = raw switch
            {
                'أ' or 'إ' or 'آ' or 'ٱ' => 'ا',
                'ى' => 'ي',
                'ة' => 'ه',
                _ => raw
            };
            if (c == 'ـ' || (c >= 'ً' && c <= 'ٟ') || c == 'ٰ')
            {
                continue;
            }

            if (char.IsLetterOrDigit(c))
            {
                builder.Append(char.IsDigit(c) ? (char)('0' + (int)char.GetNumericValue(c)) : c);
                space = false;
            }
            else if (!space)
            {
                builder.Append(' ');
                space = true;
            }
        }

        return builder.ToString().Trim();
    }

    private static (double Recall, double Precision) WordOverlap(string expected, string hypothesis)
    {
        Dictionary<string, int> Count(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 2)
            .GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
        Dictionary<string, int> e = Count(expected), h = Count(hypothesis);
        int common = e.Sum(kv => Math.Min(kv.Value, h.GetValueOrDefault(kv.Key)));
        int eTotal = e.Values.Sum(), hTotal = h.Values.Sum();
        return (eTotal == 0 ? 0 : common / (double)eTotal, hTotal == 0 ? 0 : common / (double)hTotal);
    }

    private static int Levenshtein(string a, string b)
    {
        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (int i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    private sealed class Response
    {
        public List<Page> Pages { get; set; } = [];
        public long PeakWorkingSetMiB { get; set; }
    }

    private sealed class Page
    {
        [System.Text.Json.Serialization.JsonPropertyName("page")]
        public int Number { get; set; }
        public int HeightPixels { get; set; }
        public int Milliseconds { get; set; }
        public List<Line> Lines { get; set; } = [];
    }

    private sealed class Line
    {
        public string Text { get; set; } = string.Empty;
        public double Confidence { get; set; }
        public int Top { get; set; }
        public int Bottom { get; set; }
    }

    private static Response Recognize(string worker, string pdf, int[] pages, string tessdata, string languages)
    {
        string exe = Path.ChangeExtension(worker, OperatingSystem.IsWindows() ? ".exe" : null)!;
        var start = new ProcessStartInfo(File.Exists(exe) ? exe : "dotnet", File.Exists(exe) ? string.Empty : $"\"{worker}\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false)
        };
        using Process process = Process.Start(start)!;
        process.StandardInput.Write(JsonSerializer.Serialize(new { pdfPath = pdf, pages, tessdataPath = tessdata, languages, dpi = 300 }));
        process.StandardInput.Close();
        string json = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return JsonSerializer.Deserialize<Response>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    }
}
