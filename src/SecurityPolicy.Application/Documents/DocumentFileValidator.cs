using System.IO.Compression;
using System.Text;

namespace SecurityPolicy.Application.Documents;

public sealed record FileValidationResult(bool IsValid, string? CanonicalContentType, string? SafeFileName, string? Error)
{
    public static FileValidationResult Invalid(string error) => new(false, null, null, error);
}

public static class SupportedFileTypes
{
    public const string PdfContentType = "application/pdf";
    public const string DocxContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    public static readonly IReadOnlyDictionary<string, string> CanonicalByExtension =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = PdfContentType,
            [".docx"] = DocxContentType
        };

    /// <summary>Declared types accepted per extension. Generic binary is tolerated because content is verified.</summary>
    private static readonly IReadOnlyDictionary<string, string[]> AcceptedDeclaredTypes =
        new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            [".pdf"] = [PdfContentType, "application/x-pdf", "application/octet-stream"],
            [".docx"] = [DocxContentType, "application/octet-stream", "application/zip"]
        };

    public static bool IsDeclaredTypeAcceptable(string extension, string? declared)
    {
        if (string.IsNullOrWhiteSpace(declared))
        {
            return true;
        }

        string mediaType = declared.Split(';')[0].Trim();
        return AcceptedDeclaredTypes.TryGetValue(extension, out string[]? accepted) &&
            accepted.Contains(mediaType, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Structural validation of uploaded PDF and DOCX files. This verifies file signatures and
/// package structure; it is not malware scanning.
/// </summary>
public static class DocumentFileValidator
{
    private const int MaxZipEntries = 2000;
    private const long MaxTotalUncompressedBytes = 250L * 1024 * 1024;
    private const int MaxCompressionRatio = 150;
    private const int MaxContentTypesBytes = 1024 * 1024;
    private const string WordMainContentType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml";

    public static FileValidationResult Validate(Stream content, string? originalFileName, string? declaredContentType)
    {
        string safeName = FileNameSanitizer.Sanitize(originalFileName);
        string extension = Path.GetExtension(safeName).ToLowerInvariant();
        if (!SupportedFileTypes.CanonicalByExtension.TryGetValue(extension, out string? canonical))
        {
            return FileValidationResult.Invalid("Only PDF (.pdf) and Word (.docx) files are supported.");
        }

        if (!SupportedFileTypes.IsDeclaredTypeAcceptable(extension, declaredContentType))
        {
            return FileValidationResult.Invalid("The file type reported by the browser does not match the file extension.");
        }

        if (!content.CanSeek || content.Length == 0)
        {
            return FileValidationResult.Invalid("The file is empty.");
        }

        content.Position = 0;
        string? error = extension == ".pdf" ? ValidatePdf(content) : ValidateDocx(content);
        content.Position = 0;
        return error is null
            ? new FileValidationResult(true, canonical, safeName, null)
            : FileValidationResult.Invalid(error);
    }

    private static string? ValidatePdf(Stream content)
    {
        Span<byte> header = stackalloc byte[8];
        if (content.Length < 64 || content.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length)
        {
            return "The file is not a valid PDF document.";
        }

        // "%PDF-" followed by a version digit.
        if (!header[..5].SequenceEqual("%PDF-"u8) || header[5] is < (byte)'1' or > (byte)'2')
        {
            return "The file content is not a PDF document.";
        }

        int tailLength = (int)Math.Min(2048, content.Length);
        content.Seek(-tailLength, SeekOrigin.End);
        byte[] tail = new byte[tailLength];
        content.ReadExactly(tail);
        if (tail.AsSpan().IndexOf("%%EOF"u8) < 0)
        {
            return "The PDF document is incomplete or damaged (no end-of-file marker).";
        }

        return null;
    }

    private static string? ValidateDocx(Stream content)
    {
        Span<byte> signature = stackalloc byte[4];
        if (content.ReadAtLeast(signature, 4, throwOnEndOfStream: false) < 4 || !signature.SequenceEqual("PK\u0003\u0004"u8))
        {
            return "The file content is not a Word (.docx) document.";
        }

        content.Position = 0;
        try
        {
            using var archive = new ZipArchive(content, ZipArchiveMode.Read, leaveOpen: true);
            if (archive.Entries.Count is 0 or > MaxZipEntries)
            {
                return "The Word document package has an unexpected structure.";
            }

            long totalUncompressed = 0;
            bool hasDocument = false;
            ZipArchiveEntry? contentTypes = null;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string name = entry.FullName;
                if (name.StartsWith('/') || name.Contains('\\') || name.Split('/').Contains(".."))
                {
                    return "The Word document package contains unsafe entry names.";
                }

                if (name.EndsWith("vbaProject.bin", StringComparison.OrdinalIgnoreCase))
                {
                    return "Macro-enabled Word documents are not accepted.";
                }

                totalUncompressed += entry.Length;
                if (totalUncompressed > MaxTotalUncompressedBytes ||
                    (entry.Length > 1024 * 1024 && entry.CompressedLength > 0 && entry.Length / entry.CompressedLength > MaxCompressionRatio))
                {
                    return "The Word document package expands to an unsafe size.";
                }

                hasDocument |= name.Equals("word/document.xml", StringComparison.OrdinalIgnoreCase);
                if (name.Equals("[Content_Types].xml", StringComparison.Ordinal))
                {
                    contentTypes = entry;
                }
            }

            if (!hasDocument || contentTypes is null || contentTypes.Length is 0 or > MaxContentTypesBytes)
            {
                return "The file is not a valid Word (.docx) document.";
            }

            using Stream typesStream = contentTypes.Open();
            using var reader = new StreamReader(typesStream, Encoding.UTF8);
            char[] buffer = new char[MaxContentTypesBytes];
            int read = reader.ReadBlock(buffer, 0, buffer.Length);
            string types = new(buffer, 0, read);
            if (types.Contains("macroEnabled", StringComparison.OrdinalIgnoreCase))
            {
                return "Macro-enabled Word documents are not accepted.";
            }

            return types.Contains(WordMainContentType, StringComparison.Ordinal)
                ? null
                : "The file is not a Word (.docx) document.";
        }
        catch (InvalidDataException)
        {
            return "The Word document package is damaged.";
        }
    }
}

public static class FileNameSanitizer
{
    private const int MaxLength = 200;
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    /// <summary>
    /// Produces a display/download name only. It is never used to build a storage path; stored files
    /// use random server-generated identifiers.
    /// </summary>
    public static string Sanitize(string? fileName)
    {
        string name = (fileName ?? string.Empty).Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];

        var builder = new StringBuilder(name.Length);
        foreach (char c in name.Normalize(NormalizationForm.FormC))
        {
            if (char.IsControl(c) || c is '<' or '>' or ':' or '"' or '|' or '?' or '*' or '/' or '\\' ||
                char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.Format)
            {
                builder.Append('_');
            }
            else
            {
                builder.Append(char.IsWhiteSpace(c) ? ' ' : c);
            }
        }

        name = string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)).TrimEnd('.', ' ');
        string extension = Path.GetExtension(name).ToLowerInvariant();
        string stem = Path.GetFileNameWithoutExtension(name).Trim('.', ' ');
        if (extension.Length > 10)
        {
            extension = string.Empty;
        }

        if (stem.Length == 0)
        {
            stem = "document";
        }

        if (ReservedNames.Contains(stem))
        {
            stem = "_" + stem;
        }

        int maxStem = MaxLength - extension.Length;
        if (stem.Length > maxStem)
        {
            stem = stem[..maxStem].TrimEnd('.', ' ');
        }

        return stem + extension;
    }
}
