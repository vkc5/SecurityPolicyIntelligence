using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Processing;

/// <summary>Hard limits applied by every extractor. Exceeding one fails the job; content is never silently truncated.</summary>
public sealed record ExtractionLimits(
    int MaximumPages,
    int MaximumBlocks,
    int MaximumCharacters,
    int MaximumArchiveEntries,
    long MaximumDecompressedBytes);

/// <summary>
/// One structural unit as reported by an extractor, before normalization. Only metadata the extractor can
/// determine reliably is set: DOCX blocks never have page numbers; PDF blocks have no paragraph/table indexes.
/// <see cref="IsDocumentTitle"/> marks the heading that names the whole document (Word "Title" style, or the
/// title typography of a PDF's first page); the extractor then levels the section headings below it.
/// <see cref="OcrConfidence"/> is set only for text recognized by OCR (mean word confidence 0–100).
/// </summary>
public sealed record RawBlock(
    ContentBlockType Type,
    string Text,
    int? PageNumber = null,
    int? HeadingLevel = null,
    int? ParagraphIndex = null,
    int? TableIndex = null,
    int? RowIndex = null,
    bool IsTableHeader = false,
    bool IsDocumentTitle = false,
    double? OcrConfidence = null);

public sealed record RawExtraction(
    string Engine,
    string EngineVersion,
    int? PageCount,
    IReadOnlyList<RawBlock> Blocks,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<int> PagesWithoutText,
    bool HasImagesWithoutText);

/// <summary>
/// Extracts text and structure from an untrusted document held in memory. Implementations must not execute
/// content, resolve external entities, fetch external resources or follow external relationships, and must honour
/// the limits and the cancellation token.
/// </summary>
public interface IDocumentTextExtractor
{
    bool CanExtract(string contentType);

    RawExtraction Extract(ReadOnlyMemory<byte> content, ExtractionLimits limits, CancellationToken cancellationToken);
}

/// <summary>A classified, sanitized extraction failure. The message is safe to show administrators.</summary>
public sealed class DocumentExtractionException(ProcessingFailureCode code, string safeMessage, Exception? inner = null)
    : Exception(safeMessage, inner)
{
    public ProcessingFailureCode Code { get; } = code;
    public string SafeMessage { get; } = safeMessage;
}
