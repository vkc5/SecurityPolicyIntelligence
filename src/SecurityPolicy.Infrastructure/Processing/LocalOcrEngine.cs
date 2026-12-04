using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Processing;

namespace SecurityPolicy.Infrastructure.Processing;

/// <summary>
/// Local OCR through the out-of-process worker (SecurityPolicy.OcrWorker: PDFium rendering + Tesseract 5). Untrusted PDF
/// bytes are parsed by native code only inside that short-lived child process, which this class runs with a time limit,
/// a memory limit (working set polled; the process tree is killed when exceeded), below-normal priority and cancellation.
/// The PDF is handed over as a temporary file that is always deleted; the worker's stderr is never logged (it could
/// contain document text). No network service is used.
/// </summary>
internal sealed class LocalOcrEngine(IOptions<DocumentProcessingOptions> options, ILogger<LocalOcrEngine> logger) : IOcrEngine
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly TimeSpan MemoryPollInterval = TimeSpan.FromMilliseconds(500);

    public (bool Available, string? Reason) CheckAvailability()
    {
        OcrOptions settings = options.Value.Ocr;
        string? worker = WorkerPath(settings);
        if (worker is null)
        {
            return (false, "the OCR worker (SecurityPolicy.OcrWorker) was not found; build the solution or set DocumentProcessing:Ocr:WorkerPath");
        }

        string data = settings.ResolvedTessdataPath;
        string[] missing = [.. settings.Languages.Split('+', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !File.Exists(Path.Combine(data, l + ".traineddata")))];
        return missing.Length == 0
            ? (true, null)
            : (false, $"Tesseract language data missing ({string.Join(", ", missing.Select(m => m + ".traineddata"))}); run scripts/Initialize-Ocr.ps1");
    }

    public async Task<OcrEngineResult> RecognizeAsync(ReadOnlyMemory<byte> pdf, IReadOnlyList<int> pages, CancellationToken cancellationToken)
    {
        OcrOptions settings = options.Value.Ocr;
        var watch = Stopwatch.StartNew();
        string? worker = WorkerPath(settings);
        if (worker is null || pages.Count == 0)
        {
            return new OcrEngineResult("Tesseract", [], worker is null ? OcrFailureKind.Unavailable : OcrFailureKind.None, 0);
        }

        string file = Path.Combine(Path.GetTempPath(), "spi-ocr-" + Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            await File.WriteAllBytesAsync(file, pdf.ToArray(), cancellationToken);
            string request = JsonSerializer.Serialize(new
            {
                pdfPath = file,
                pages,
                tessdataPath = settings.ResolvedTessdataPath,
                languages = settings.Languages,
                dpi = settings.Dpi
            });
            TimeSpan budget = TimeSpan.FromSeconds(Math.Min(settings.TimeoutSeconds, (long)pages.Count * settings.SecondsPerPage + 30));
            (string? output, OcrFailureKind failure, long peak) = await RunAsync(worker, request, budget, settings.MaximumWorkerMemoryMiB, cancellationToken);
            if (output is null)
            {
                return new OcrEngineResult("Tesseract", [], failure, (int)watch.ElapsedMilliseconds, peak);
            }

            WorkerResponse? response;
            try
            {
                response = JsonSerializer.Deserialize<WorkerResponse>(output, Json);
            }
            catch (JsonException)
            {
                response = null;
            }

            if (response is null)
            {
                return new OcrEngineResult("Tesseract", [], OcrFailureKind.WorkerFailed, (int)watch.ElapsedMilliseconds, peak);
            }

            List<OcrPageResult> results = [.. response.Pages.Select(p => new OcrPageResult(p.Page,
                p.WidthPixels <= 0 || p.HeightPixels <= 0
                    ? []
                    : [.. p.Lines.Select(l => new OcrLine(l.Text, l.Confidence, l.Block, l.Paragraph,
                        (double)l.Left / p.WidthPixels, (double)l.Top / p.HeightPixels, (double)l.Right / p.WidthPixels, (double)l.Bottom / p.HeightPixels))],
                p.MeanConfidence, p.Milliseconds, p.Error))];
            return new OcrEngineResult(Truncate(response.Engine), results, failure, (int)watch.ElapsedMilliseconds,
                Math.Max(peak, response.PeakWorkingSetMiB));
        }
        finally
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
                logger.LogWarning("A temporary OCR input file could not be deleted.");
            }
        }
    }

    private async Task<(string? Output, OcrFailureKind Failure, long PeakMiB)> RunAsync(string worker, string request, TimeSpan budget,
        int memoryLimitMiB, CancellationToken cancellationToken)
    {
        ProcessStartInfo start = StartInfo(worker);
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            logger.LogError("The OCR worker could not be started ({ExceptionType}).", exception.GetType().Name);
            return (null, OcrFailureKind.WorkerFailed, 0);
        }

        try
        {
            process.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            // Not every host allows changing priority; the limits below still apply.
        }

        await process.StandardInput.WriteAsync(request);
        process.StandardInput.Close();
        Task<string> output = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        Task discardErrors = process.StandardError.ReadToEndAsync(CancellationToken.None); // drained, never logged

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(budget);
        long peak = 0;
        OcrFailureKind failure = OcrFailureKind.None;
        try
        {
            while (!process.HasExited)
            {
                try
                {
                    await process.WaitForExitAsync(timeout.Token).WaitAsync(MemoryPollInterval, timeout.Token);
                }
                catch (TimeoutException)
                {
                    // poll interval elapsed
                }

                if (process.HasExited)
                {
                    break;
                }

                process.Refresh();
                long workingSet = process.WorkingSet64 / 1024 / 1024;
                peak = Math.Max(peak, workingSet);
                if (workingSet > memoryLimitMiB)
                {
                    failure = OcrFailureKind.MemoryLimit;
                    Kill(process);
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            failure = OcrFailureKind.Timeout;
        }

        await process.WaitForExitAsync(CancellationToken.None);
        string text = await output;
        await discardErrors;
        if (failure != OcrFailureKind.None)
        {
            logger.LogWarning("The OCR worker was stopped ({Failure}, peak {PeakMiB} MiB).", failure, peak);
            return (null, failure, peak);
        }

        if (process.ExitCode != 0)
        {
            logger.LogWarning("The OCR worker exited with code {ExitCode}.", process.ExitCode);
            return (null, OcrFailureKind.WorkerFailed, peak);
        }

        return (text, OcrFailureKind.None, peak);
    }

    private static ProcessStartInfo StartInfo(string worker)
    {
        // Prefer the worker's own launcher next to its dll; otherwise run the dll with the dotnet host.
        string directory = Path.GetDirectoryName(worker)!;
        string apphost = Path.Combine(directory, Path.GetFileNameWithoutExtension(worker) + (OperatingSystem.IsWindows() ? ".exe" : string.Empty));
        ProcessStartInfo start = File.Exists(apphost) ? new ProcessStartInfo(apphost) : new ProcessStartInfo(DotnetHost(), $"\"{worker}\"");
        start.RedirectStandardInput = true;
        start.RedirectStandardOutput = true;
        start.RedirectStandardError = true;
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.WorkingDirectory = directory;
        start.StandardOutputEncoding = new UTF8Encoding(false);
        start.StandardInputEncoding = new UTF8Encoding(false);
        // The worker needs no network; proxy settings are not passed on.
        foreach (string name in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" })
        {
            start.Environment.Remove(name);
        }

        return start;
    }

    private static string DotnetHost()
    {
        string? current = Environment.ProcessPath;
        if (current is not null && Path.GetFileNameWithoutExtension(current).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return current;
        }

        return Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host && File.Exists(host) ? host : "dotnet";
    }

    private static string? WorkerPath(OcrOptions settings)
    {
        string path = string.IsNullOrWhiteSpace(settings.WorkerPath)
            ? Path.Combine(AppContext.BaseDirectory, "ocr-worker", "SecurityPolicy.OcrWorker.dll")
            : Path.GetFullPath(settings.WorkerPath);
        return File.Exists(path) ? path : null;
    }

    private void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning("The OCR worker could not be stopped ({ExceptionType}).", exception.GetType().Name);
        }
    }

    private static string Truncate(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "Tesseract" : value.Length <= 100 ? value : value[..100];

    private sealed class WorkerResponse
    {
        public string? Engine { get; set; }
        public List<WorkerPage> Pages { get; set; } = [];
        public long PeakWorkingSetMiB { get; set; }
    }

    private sealed class WorkerPage
    {
        public int Page { get; set; }
        public int WidthPixels { get; set; }
        public int HeightPixels { get; set; }
        public double MeanConfidence { get; set; }
        public int Milliseconds { get; set; }
        public string? Error { get; set; }
        public List<WorkerLine> Lines { get; set; } = [];
    }

    private sealed class WorkerLine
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
}
