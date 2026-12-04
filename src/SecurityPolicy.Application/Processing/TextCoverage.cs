namespace SecurityPolicy.Application.Processing;

/// <summary>
/// How much of a processed document is searchable text. A result can complete with text from only part of the document
/// (e.g. publications whose body is printed as images, with only headers as text); this classification keeps that from
/// being presented as fully successful. Based on the pages the extractor flagged as requiring OCR that OCR did not
/// recognize (pages whose text was recognized by OCR count as covered; their OCR provenance is reported separately).
/// </summary>
public static class TextCoverage
{
    /// <summary>Text was extracted from every page.</summary>
    public const string Full = "Full";

    /// <summary>Some pages are images of text (or image-only); their content is not searchable.</summary>
    public const string Partial = "Partial";

    /// <summary>At least half the pages are images of text: the document is mostly not searchable without OCR.</summary>
    public const string ImageBased = "ImageBased";

    public static string Classify(int? pageCount, int pagesRequiringOcr)
    {
        if (pagesRequiringOcr <= 0)
        {
            return Full;
        }

        return pageCount is > 0 && pagesRequiringOcr * 2 >= pageCount ? ImageBased : Partial;
    }
}
