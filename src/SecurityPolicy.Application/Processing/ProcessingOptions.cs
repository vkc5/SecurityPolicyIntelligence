using Microsoft.Extensions.Options;

namespace SecurityPolicy.Application.Processing;

/// <summary>
/// Document-processing configuration (section "DocumentProcessing"). Defaults are development values chosen so
/// every accepted upload (≤ 10 MiB) can be processed within bounded time and memory; see
/// docs/development/document-processing-configuration.md for the rationale of each value.
/// </summary>
public sealed class DocumentProcessingOptions
{
    public const string SectionName = "DocumentProcessing";

    /// <summary>Runs the background worker. When false, uploads still create durable Pending jobs.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Creates a processing job automatically for every new upload and version.</summary>
    public bool ScheduleOnUpload { get; set; } = true;

    public int PollIntervalSeconds { get; set; } = 5;
    public int MaximumConcurrentJobs { get; set; } = 2;
    public int MaximumAttempts { get; set; } = 3;
    public int RetryDelaySeconds { get; set; } = 30;
    public int LeaseDurationSeconds { get; set; } = 120;
    public int ExtractionTimeoutSeconds { get; set; } = 60;
    public long MaximumFileBytes { get; set; } = 25L * 1024 * 1024;
    public int MaximumExtractedCharacters { get; set; } = 2_000_000;
    public int MaximumPdfPages { get; set; } = 1_000;
    public int MaximumContentBlocks { get; set; } = 20_000;
    public int MaximumArchiveEntries { get; set; } = 1_000;
    public long MaximumDecompressedBytes { get; set; } = 100L * 1024 * 1024;
    public int ChunkTargetTokens { get; set; } = 500;
    public int ChunkMaximumTokens { get; set; } = 800;
    public int ChunkOverlapTokens { get; set; } = 80;

    /// <summary>Sections with less text than this (estimated tokens) are merged with a neighbour instead of becoming a fragment.</summary>
    public int ChunkMinimumTokens { get; set; } = 12;
    public int BackfillMaximumBatchSize { get; set; } = 500;

    /// <summary>Local OCR of image pages (section "DocumentProcessing:Ocr").</summary>
    public OcrOptions Ocr { get; set; } = new();

    /// <summary>Identifies the extraction/normalization/chunking algorithm; stored on every job, result and chunk.</summary>
    public string PipelineVersion { get; set; } = CurrentPipelineVersion;

    /// <summary>
    /// 2.0: structure-aware extraction (PDF title/levels, page furniture, right-to-left order; Word numbering,
    /// table headers, footnotes), section-aware chunking and per-chunk section/table citation metadata.
    /// 2.1: end-of-document markers with identifiers ("End of Policy — POL-1") are text, not headings; several
    /// metadata fields on one line ("Policy ID: X Version: 1.0") and consecutive PDF "Label: value" lines are recognised.
    /// 2.2: PDF words drawn right to left by the generator (URLs, references, italic titles in RFC PDFs) are put back in
    /// visual order instead of being stored reversed.
    /// 2.3: PDF pages whose content is images of text (little body text after headers/footers are removed, substantial
    /// image coverage or many image fragments) are recorded as requiring OCR, so results report partial text coverage.
    /// (2.3 was never used to publish results: it was superseded by 3.0 before the dataset was reprocessed.)
    /// 3.0: local OCR (Tesseract, out-of-process) of pages that need it, merged next to the file text with OCR provenance
    /// and confidence on blocks and chunks; 2.3's image-page detection and margin page labels are included.
    /// </summary>
    public const string CurrentPipelineVersion = "spi-pipeline-3.0";

    public TimeSpan PollInterval => TimeSpan.FromSeconds(PollIntervalSeconds);
    public TimeSpan LeaseDuration => TimeSpan.FromSeconds(LeaseDurationSeconds);
    public TimeSpan ExtractionTimeout => TimeSpan.FromSeconds(ExtractionTimeoutSeconds);

    /// <summary>Linear back-off: attempt n waits n × RetryDelaySeconds (bounded by MaximumAttempts).</summary>
    public TimeSpan RetryDelayFor(int attempt) => TimeSpan.FromSeconds((long)RetryDelaySeconds * Math.Max(1, attempt));

    public ExtractionLimits ExtractionLimits => new(MaximumPdfPages, MaximumContentBlocks, MaximumExtractedCharacters,
        MaximumArchiveEntries, MaximumDecompressedBytes);

    public ChunkingOptions Chunking => new(ChunkTargetTokens, ChunkMaximumTokens, ChunkOverlapTokens, ChunkMinimumTokens);
}

/// <summary>Rejects values that could cause unbounded processing, infinite loops or invalid chunk sizes.</summary>
public sealed class DocumentProcessingOptionsValidator : IValidateOptions<DocumentProcessingOptions>
{
    public ValidateOptionsResult Validate(string? name, DocumentProcessingOptions o)
    {
        var errors = new List<string>();
        void Range(long value, long min, long max, string key)
        {
            if (value < min || value > max)
            {
                errors.Add($"DocumentProcessing:{key} must be between {min} and {max}.");
            }
        }

        Range(o.PollIntervalSeconds, 1, 300, nameof(o.PollIntervalSeconds));
        Range(o.MaximumConcurrentJobs, 1, 8, nameof(o.MaximumConcurrentJobs));
        Range(o.MaximumAttempts, 1, 10, nameof(o.MaximumAttempts));
        Range(o.RetryDelaySeconds, 1, 3600, nameof(o.RetryDelaySeconds));
        Range(o.LeaseDurationSeconds, 15, 3600, nameof(o.LeaseDurationSeconds));
        Range(o.ExtractionTimeoutSeconds, 1, 1800, nameof(o.ExtractionTimeoutSeconds));
        Range(o.MaximumFileBytes, 1024, 200L * 1024 * 1024, nameof(o.MaximumFileBytes));
        Range(o.MaximumExtractedCharacters, 1_000, 20_000_000, nameof(o.MaximumExtractedCharacters));
        Range(o.MaximumPdfPages, 1, 10_000, nameof(o.MaximumPdfPages));
        Range(o.MaximumContentBlocks, 10, 200_000, nameof(o.MaximumContentBlocks));
        Range(o.MaximumArchiveEntries, 10, 10_000, nameof(o.MaximumArchiveEntries));
        Range(o.MaximumDecompressedBytes, 1024 * 1024, 1024L * 1024 * 1024, nameof(o.MaximumDecompressedBytes));
        Range(o.ChunkTargetTokens, 50, 4_000, nameof(o.ChunkTargetTokens));
        Range(o.ChunkMaximumTokens, 50, 8_000, nameof(o.ChunkMaximumTokens));
        Range(o.ChunkOverlapTokens, 0, 1_000, nameof(o.ChunkOverlapTokens));
        Range(o.ChunkMinimumTokens, 0, 500, nameof(o.ChunkMinimumTokens));
        Range(o.BackfillMaximumBatchSize, 1, 5_000, nameof(o.BackfillMaximumBatchSize));

        if (o.ChunkMaximumTokens < o.ChunkTargetTokens)
        {
            errors.Add("DocumentProcessing:ChunkMaximumTokens must be at least ChunkTargetTokens.");
        }

        if (o.ChunkOverlapTokens * 2 > o.ChunkTargetTokens)
        {
            errors.Add("DocumentProcessing:ChunkOverlapTokens must be at most half of ChunkTargetTokens.");
        }

        if (o.ChunkMinimumTokens * 2 > o.ChunkTargetTokens)
        {
            errors.Add("DocumentProcessing:ChunkMinimumTokens must be at most half of ChunkTargetTokens.");
        }

        if (o.LeaseDurationSeconds < 15 || o.LeaseDurationSeconds < o.PollIntervalSeconds)
        {
            errors.Add("DocumentProcessing:LeaseDurationSeconds must be at least 15 seconds and at least PollIntervalSeconds.");
        }

        o.Ocr.Validate(errors);

        if (string.IsNullOrWhiteSpace(o.PipelineVersion) || o.PipelineVersion.Length > 40)
        {
            errors.Add("DocumentProcessing:PipelineVersion is required (at most 40 characters).");
        }

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
