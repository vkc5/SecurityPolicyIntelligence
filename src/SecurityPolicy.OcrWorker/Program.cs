using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using PDFtoImage;
using TesseractOCR;
using TesseractOCR.Enums;

// The worker runs only on the desktop/server platforms PDFium and Tesseract support (also checked at start-up in Main).
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]
[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]
[assembly: System.Runtime.Versioning.SupportedOSPlatform("macos")]

namespace SecurityPolicy.OcrWorker;

/// <summary>
/// Out-of-process OCR worker. Reads one <see cref="OcrRequest"/> (JSON) from stdin, renders only the requested pages of
/// the PDF with PDFium and recognizes them with Tesseract 5 (local language data; no network), and writes one
/// <see cref="OcrResponse"/> (JSON) to stdout. The parent process enforces the overall timeout and memory limit and kills
/// this process when they are exceeded; a failure on one page is reported for that page and the next page continues.
/// Document text is never written to stderr or logs.
/// </summary>
public static class Program
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static int Main()
    {
        if (!(OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()))
        {
            Console.Error.WriteLine("OCR is supported on Windows, Linux and macOS only.");
            return 3;
        }

        OcrRequest? request;
        try
        {
            using var input = new StreamReader(Console.OpenStandardInput(), new System.Text.UTF8Encoding(false));
            request = JsonSerializer.Deserialize<OcrRequest>(input.ReadToEnd(), Json);
        }
        catch (JsonException)
        {
            request = null;
        }

        if (request is null || !File.Exists(request.PdfPath) || request.Pages.Count == 0 || request.Pages.Count > 2000 ||
            !Directory.Exists(request.TessdataPath) || request.Dpi is < 72 or > 600)
        {
            Console.Error.WriteLine("Invalid OCR request.");
            return 2;
        }

        var response = new OcrResponse { Engine = EngineDescription() };
        byte[] pdf = File.ReadAllBytes(request.PdfPath);
        using var engine = new Engine(request.TessdataPath, request.Languages, EngineMode.LstmOnly);
        engine.SetVariable("debug_file", OperatingSystem.IsWindows() ? "NUL" : "/dev/null"); // no diagnostics to the console
        foreach (int number in request.Pages.Distinct().Order())
        {
            var watch = Stopwatch.StartNew();
            try
            {
                using var png = new MemoryStream();
                Conversion.SavePng(png, pdf, number - 1, null, new RenderOptions(Dpi: request.Dpi, WithAnnotations: false, WithFormFill: false));
                using var image = TesseractOCR.Pix.Image.LoadFromMemory(png.ToArray());
                using TesseractOCR.Page page = engine.Process(image, PageSegMode.Auto);
                response.Pages.Add(new OcrPage
                {
                    Page = number,
                    WidthPixels = image.Width,
                    HeightPixels = image.Height,
                    Lines = Lines(page.TsvText),
                    MeanConfidence = Math.Round(page.MeanConfidence * 100, 1),
                    Milliseconds = (int)watch.ElapsedMilliseconds
                });
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                // Only the exception type: messages from native parsers are not shown.
                response.Pages.Add(new OcrPage { Page = number, Error = exception.GetType().Name, Milliseconds = (int)watch.ElapsedMilliseconds });
            }
        }

        response.PeakWorkingSetMiB = Process.GetCurrentProcess().PeakWorkingSet64 / 1024 / 1024;
        // UTF-8 bytes straight to stdout: the console code page would corrupt Arabic text and typographic quotes.
        using Stream output = Console.OpenStandardOutput();
        JsonSerializer.Serialize(output, response, Json);
        return 0;
    }

    /// <summary>
    /// Groups Tesseract's word-level TSV (level 5 rows) into lines, keeping block and paragraph numbers, the line's
    /// bounding box in pixels and the mean word confidence. Words come in Tesseract's reading order for the line.
    /// </summary>
    internal static List<OcrLine> Lines(string? tsv)
    {
        var lines = new List<OcrLine>();
        if (string.IsNullOrEmpty(tsv))
        {
            return lines;
        }

        OcrLine? current = null;
        var confidences = new List<double>();
        (int Block, int Paragraph, int Line) key = (-1, -1, -1);
        foreach (string row in tsv.Split('\n'))
        {
            string[] f = row.TrimEnd('\r').Split('\t');
            if (f.Length < 12 || f[0] != "5" || string.IsNullOrWhiteSpace(f[11]))
            {
                continue;
            }

            int block = Int(f[2]), paragraph = Int(f[3]), line = Int(f[4]);
            int left = Int(f[6]), top = Int(f[7]), width = Int(f[8]), height = Int(f[9]);
            double confidence = double.TryParse(f[10], NumberStyles.Float, CultureInfo.InvariantCulture, out double c) ? c : -1;
            if (current is null || key != (block, paragraph, line))
            {
                Finish();
                key = (block, paragraph, line);
                current = new OcrLine { Block = block, Paragraph = paragraph, Left = left, Top = top, Right = left + width, Bottom = top + height };
            }

            current.Text = current.Text.Length == 0 ? f[11] : current.Text + " " + f[11];
            current.Left = Math.Min(current.Left, left);
            current.Top = Math.Min(current.Top, top);
            current.Right = Math.Max(current.Right, left + width);
            current.Bottom = Math.Max(current.Bottom, top + height);
            if (confidence >= 0)
            {
                confidences.Add(confidence);
            }
        }

        Finish();
        return lines;

        void Finish()
        {
            if (current is not null && current.Text.Length > 0)
            {
                current.Confidence = confidences.Count == 0 ? 0 : Math.Round(confidences.Average(), 1);
                lines.Add(current);
            }

            confidences.Clear();
            current = null;
        }
    }

    private static int Int(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) ? n : 0;

    private static string EngineDescription()
    {
        string wrapper = typeof(Engine).Assembly.GetName().Version?.ToString(3) ?? "unknown";
        return $"Tesseract 5 (TesseractOCR {wrapper}) with PDFium rendering";
    }
}

public sealed class OcrRequest
{
    public string PdfPath { get; set; } = string.Empty;
    public List<int> Pages { get; set; } = [];
    public string TessdataPath { get; set; } = string.Empty;
    public string Languages { get; set; } = "eng+ara";
    public int Dpi { get; set; } = 300;
}

public sealed class OcrResponse
{
    public string Engine { get; set; } = string.Empty;
    public List<OcrPage> Pages { get; set; } = [];
    public long PeakWorkingSetMiB { get; set; }
}

public sealed class OcrPage
{
    public int Page { get; set; }
    public int WidthPixels { get; set; }
    public int HeightPixels { get; set; }
    public double MeanConfidence { get; set; }
    public int Milliseconds { get; set; }
    public string? Error { get; set; }
    public List<OcrLine> Lines { get; set; } = [];
}

public sealed class OcrLine
{
    public string Text { get; set; } = string.Empty;
    public double Confidence { get; set; }
    public int Block { get; set; }
    public int Paragraph { get; set; }
    public int Left { get; set; }
    public int Top { get; set; }
    public int Right { get; set; }
    public int Bottom { get; set; }
}
