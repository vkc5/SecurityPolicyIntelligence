using System.Globalization;
using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using PageSize = UglyToad.PdfPig.Content.PageSize;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace SecurityPolicy.Tests.Shared;

/// <summary>A paragraph drawn on a PDF page: one or more lines with one font size and weight.</summary>
public sealed record PdfParagraph(double Size, bool Bold, params string[] Lines);

/// <summary>
/// Fictional, generated-in-memory test documents for Phase 3. Nothing here is real company material.
/// </summary>
public static class TestDocuments
{
    // 1×1 transparent PNG (used to make image-only "scanned" pages).
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PchI7wAAAABJRU5ErkJggg==");

    public static PdfParagraph H1(string text) => new(20, true, text);
    public static PdfParagraph H2(string text) => new(15, true, text);
    public static PdfParagraph Body(params string[] lines) => new(11, false, lines);

    /// <summary>A text PDF: each element of <paramref name="pages"/> is one page of paragraphs.</summary>
    public static byte[] Pdf(params PdfParagraph[][] pages)
    {
        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        PdfDocumentBuilder.AddedFont bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        foreach (PdfParagraph[] page in pages)
        {
            PdfPageBuilder pageBuilder = builder.AddPage(PageSize.A4);
            double y = 790;
            foreach (PdfParagraph paragraph in page)
            {
                foreach (string line in paragraph.Lines)
                {
                    pageBuilder.AddText(line, paragraph.Size, new PdfPoint(60, y), paragraph.Bold ? bold : regular);
                    y -= paragraph.Size * 1.25;
                }

                y -= paragraph.Size * 1.6;
            }
        }

        return builder.Build();
    }

    /// <summary>Path of a TrueType font with Latin-1 and Arabic glyphs on this machine (Windows Arial), or null.</summary>
    public static string? UnicodeFontPath =>
        new[] { Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf"), "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf" }
            .FirstOrDefault(File.Exists);

    /// <summary>A one-page PDF with lines drawn in an embedded TrueType font (supports characters beyond the standard fonts).</summary>
    public static byte[] UnicodePdf(params string[] lines)
    {
        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont font = builder.AddTrueTypeFont(File.ReadAllBytes(UnicodeFontPath
            ?? throw new InvalidOperationException("No Unicode TrueType font is available.")));
        PdfPageBuilder page = builder.AddPage(PageSize.A4);
        double y = 780;
        foreach (string line in lines)
        {
            page.AddText(line, 12, new PdfPoint(60, y), font);
            y -= 30;
        }

        return builder.Build();
    }

    /// <summary>A PDF whose pages contain only an image (a stand-in for a scanned document).</summary>
    public static byte[] ImageOnlyPdf(int pages = 1)
    {
        var builder = new PdfDocumentBuilder();
        for (int i = 0; i < pages; i++)
        {
            builder.AddPage(PageSize.A4).AddPng(Png, new PdfRectangle(50, 50, 500, 700));
        }

        return builder.Build();
    }

    /// <summary>
    /// A publication whose body is printed as images: page 1 is text with a small logo; the following pages carry only a
    /// running header and footer as text, and their body is one large image (page 2) or many image fragments (page 3).
    /// Page 4 is ordinary text. (Real-world pattern: NCA Arabic publications.)
    /// </summary>
    public static byte[] ImageBodyPdf()
    {
        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        const string body = "Fictional Agency staff must lock their screens when away. Removable media must be encrypted. " +
                            "Visitors must be escorted at all times inside the operations centre and sign the visitor register.";
        void Text(PdfPageBuilder page, int number, params string[] lines)
        {
            page.AddText("Fictional Agency Cybersecurity Controls", 9, new PdfPoint(60, 815), regular);
            for (int i = 0; i < lines.Length; i++)
            {
                page.AddText(lines[i], 11, new PdfPoint(60, 760 - (i * 16)), regular);
            }

            page.AddText(number.ToString(CultureInfo.InvariantCulture), 9, new PdfPoint(290, 20), regular);
        }

        PdfPageBuilder first = builder.AddPage(PageSize.A4);
        first.AddPng(Png, new PdfRectangle(480, 770, 530, 800)); // small logo
        Text(first, 1, body[..96], body[96..]);

        PdfPageBuilder scanned = builder.AddPage(PageSize.A4);
        scanned.AddPng(Png, new PdfRectangle(50, 100, 545, 740)); // the body as one picture
        Text(scanned, 2);

        PdfPageBuilder fragments = builder.AddPage(PageSize.A4);
        for (int i = 0; i < 30; i++)
        {
            fragments.AddPng(Png, new PdfRectangle(60 + (i % 10 * 45), 600 - (i / 10 * 30), 100 + (i % 10 * 45), 620 - (i / 10 * 30)));
        }

        Text(fragments, 3);

        Text(builder.AddPage(PageSize.A4), 4, body[..96], body[96..]);
        return builder.Build();
    }

    /// <summary>Page 1 has text, page 2 only an image: a mixed document.</summary>
    public static byte[] MixedPdf(string text)
    {
        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        builder.AddPage(PageSize.A4).AddText(text, 11, new PdfPoint(60, 780), regular);
        builder.AddPage(PageSize.A4).AddPng(Png, new PdfRectangle(50, 50, 500, 700));
        return builder.Build();
    }

    /// <summary>
    /// A PDF with a standard-security-handler /Encrypt dictionary whose password checks cannot be satisfied: a
    /// password-protected document. (Hand-assembled; the content itself is irrelevant.)
    /// </summary>
    public static byte[] EncryptedPdf()
    {
        string hex32 = string.Concat(Enumerable.Repeat("8F", 32));
        string[] objects =
        [
            "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n",
            "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n",
            "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>\nendobj\n",
            $"4 0 obj\n<< /Filter /Standard /V 1 /R 2 /O <{hex32}> /U <{hex32}> /P -44 >>\nendobj\n"
        ];
        var body = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        foreach (string obj in objects)
        {
            offsets.Add(body.Length);
            body.Append(obj);
        }

        int xref = body.Length;
        body.Append("xref\n0 5\n0000000000 65535 f \n");
        foreach (int offset in offsets)
        {
            body.Append(offset.ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        }

        string id = string.Concat(Enumerable.Repeat("0A", 16));
        body.Append(CultureInfo.InvariantCulture, $"trailer\n<< /Size 5 /Root 1 0 R /Encrypt 4 0 R /ID [<{id}> <{id}>] >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.ASCII.GetBytes(body.ToString());
    }

    /// <summary>Passes the upload signature check (header and EOF marker) but is not a parseable PDF.</summary>
    public static byte[] CorruptPdf() =>
        Encoding.ASCII.GetBytes("%PDF-1.7\n" + new string('#', 200) + "\nthis is not a pdf object graph\n%%EOF\n");

    public enum DocxPart { Heading1, Heading2, Paragraph, Bullet, Table }

    public sealed record DocxItem(DocxPart Kind, string Text, string[][]? Rows = null);

    public static DocxItem DH1(string text) => new(DocxPart.Heading1, text);
    public static DocxItem DH2(string text) => new(DocxPart.Heading2, text);
    public static DocxItem DP(string text) => new(DocxPart.Paragraph, text);
    public static DocxItem DBullet(string text) => new(DocxPart.Bullet, text);
    public static DocxItem DTable(params string[][] rows) => new(DocxPart.Table, string.Empty, rows);

    /// <summary>A real Word document built with the Open XML SDK: heading styles, list numbering, tables.</summary>
    public static byte[] Docx(params DocxItem[] items)
    {
        using var stream = new MemoryStream();
        using (WordprocessingDocument document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            MainDocumentPart main = document.AddMainDocumentPart();
            StyleDefinitionsPart styles = main.AddNewPart<StyleDefinitionsPart>();
            styles.Styles = new Styles(
                HeadingStyle("Heading1", "heading 1", 0),
                HeadingStyle("Heading2", "heading 2", 1),
                new Style(new StyleName { Val = "List Paragraph" }) { Type = StyleValues.Paragraph, StyleId = "ListParagraph" });
            var body = new Body();
            foreach (DocxItem item in items)
            {
                switch (item.Kind)
                {
                    case DocxPart.Table:
                        var table = new Table();
                        foreach (string[] row in item.Rows!)
                        {
                            table.Append(new TableRow(row.Select(cell => new TableCell(new Paragraph(new Run(new Text(cell) { Space = SpaceProcessingModeValues.Preserve })))).ToArray()));
                        }

                        body.Append(table);
                        break;
                    default:
                        var paragraph = new Paragraph(new Run(new Text(item.Text) { Space = SpaceProcessingModeValues.Preserve }));
                        string? style = item.Kind switch { DocxPart.Heading1 => "Heading1", DocxPart.Heading2 => "Heading2", DocxPart.Bullet => "ListParagraph", _ => null };
                        if (style is not null)
                        {
                            var properties = new ParagraphProperties(new ParagraphStyleId { Val = style });
                            if (item.Kind == DocxPart.Bullet)
                            {
                                properties.Append(new NumberingProperties(new NumberingLevelReference { Val = 0 }, new NumberingId { Val = 1 }));
                            }

                            paragraph.PrependChild(properties);
                        }

                        body.Append(paragraph);
                        break;
                }
            }

            main.Document = new Document(body);
        }

        return stream.ToArray();
    }

    /// <summary>A minimal hand-written package whose document.xml is supplied verbatim (for XXE/structure tests).</summary>
    public static byte[] RawDocx(string documentXml, int extraEntries = 0, int paddingBytes = 0)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(zip, "[Content_Types].xml",
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/></Types>");
            Write(zip, "_rels/.rels",
                "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/></Relationships>");
            Write(zip, "word/document.xml", documentXml);
            for (int i = 0; i < extraEntries; i++)
            {
                Write(zip, $"word/media/extra{i}.xml", "<x/>");
            }

            if (paddingBytes > 0)
            {
                using Stream entry = zip.CreateEntry("word/media/padding.bin", CompressionLevel.SmallestSize).Open();
                byte[] zeros = new byte[1024 * 1024];
                for (int written = 0; written < paddingBytes; written += zeros.Length)
                {
                    entry.Write(zeros, 0, Math.Min(zeros.Length, paddingBytes - written));
                }
            }
        }

        return buffer.ToArray();
    }

    public static string WordXml(string bodyXml) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?><w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" +
        bodyXml + "</w:body></w:document>";

    private static Style HeadingStyle(string id, string name, int outline) =>
        new(new StyleName { Val = name }, new StyleParagraphProperties(new OutlineLevel { Val = outline }))
        {
            Type = StyleValues.Paragraph,
            StyleId = id
        };

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
