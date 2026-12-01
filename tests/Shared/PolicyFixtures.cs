using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using PageSize = UglyToad.PdfPig.Content.PageSize;

namespace SecurityPolicy.Tests.Shared;

/// <summary>
/// Realistic, entirely fictional policy documents ("Example Org") used to evaluate structure detection, chunking
/// and citations. They mirror common real-world layouts: a title and metadata block, numbered sections, lists with
/// introductory sentences, exceptions, tables, running headers/footers, Word automatic numbering and footnotes.
/// </summary>
public static class PolicyFixtures
{
    // ------------------------------------------------------------------ PDF

    /// <summary>One flowed paragraph. Text is wrapped automatically; <see cref="PageBreakBefore"/> starts a new page.</summary>
    public sealed record FlowItem(double Size, bool Bold, string Text, bool PageBreakBefore = false);

    public static FlowItem PTitle(string text, double size = 13) => new(size, true, text);
    public static FlowItem PSection(string text) => new(12, true, text);
    public static FlowItem PSub(string text) => new(11, true, text);
    public static FlowItem PText(string text) => new(11, false, text);
    public static FlowItem PBold(string text) => new(11, true, text);

    public static FlowItem NewPage(FlowItem item) => item with { PageBreakBefore = true };

    private sealed record Placed(double Size, bool Bold, string Text, double Y);

    /// <summary>
    /// A text PDF laid out like a word-processor export: wrapped paragraphs from the top margin, automatic page
    /// breaks, an optional running header and an optional "Page n of N" footer on every page.
    /// </summary>
    public static byte[] FlowPdf(string? runningHeader, bool pageNumbers, params FlowItem[] items)
    {
        var pages = new List<List<Placed>> { new() };
        double y = 760;
        foreach (FlowItem item in items)
        {
            List<string> lines = Wrap(item.Text, (int)(470 / (item.Size * 0.52)));
            double height = lines.Count * item.Size * 1.3;
            if (item.PageBreakBefore || (y - height < 80 && pages[^1].Count > 0))
            {
                pages.Add([]);
                y = 760;
            }

            foreach (string line in lines)
            {
                pages[^1].Add(new Placed(item.Size, item.Bold, line, y));
                y -= item.Size * 1.3;
            }

            y -= item.Size * 0.9;
        }

        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        PdfDocumentBuilder.AddedFont bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        for (int i = 0; i < pages.Count; i++)
        {
            PdfPageBuilder page = builder.AddPage(PageSize.A4);
            if (runningHeader is not null)
            {
                page.AddText(runningHeader, 9, new PdfPoint(60, 805), regular);
            }

            foreach (Placed placed in pages[i])
            {
                page.AddText(placed.Text, placed.Size, new PdfPoint(60, placed.Y), placed.Bold ? bold : regular);
            }

            if (pageNumbers)
            {
                page.AddText(string.Create(CultureInfo.InvariantCulture, $"Page {i + 1} of {pages.Count}"), 9, new PdfPoint(270, 40), regular);
            }
        }

        return builder.Build();
    }

    private static List<string> Wrap(string text, int width)
    {
        var lines = new List<string>();
        var line = new StringBuilder();
        foreach (string word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > width)
            {
                lines.Add(line.ToString());
                line.Clear();
            }

            if (line.Length > 0)
            {
                line.Append(' ');
            }

            line.Append(word);
        }

        if (line.Length > 0)
        {
            lines.Add(line.ToString());
        }

        return lines;
    }

    /// <summary>Mirrors the owner's manual-test PDF: title, metadata, numbered sections, a list, an exception, an end marker, two pages.</summary>
    public static byte[] PasswordPolicyPdf() => FlowPdf("Example Org - Internal Use Only", pageNumbers: true,
        PTitle("Fictional Password Management Policy"),
        PText("Policy ID: FIC-SEC-002"),
        PText("Version: 2.0"),
        PText("Effective date: 1 March 2026"),
        PText("Owner: Fictional Information Security Office"),
        PSection("1. Purpose"),
        PText("This fictional policy defines how passwords protect accounts on Example Org systems. It applies to every employee, contractor and service account."),
        PSection("2. Password Requirements"),
        PText("All user accounts must meet the following requirements:"),
        PText("- Passwords must contain at least 14 characters."),
        PText("- Passwords must not reuse any of the last 10 passwords."),
        PText("- Passwords must not contain the user's name or user ID."),
        PSub("2.1 Multi-Factor Authentication"),
        PText("Administrator accounts must use multi-factor authentication for every sign-in. Exception: break-glass accounts stored in the sealed safe may sign in without a second factor during a declared outage."),
        NewPage(PSection("3. Password Rotation")),
        PText("Passwords must be changed every 180 days. Passwords must be changed immediately if a compromise is suspected, unless the Security Office approves a documented alternative control."),
        PSection("4. Account Lockout"),
        PText("Accounts are locked for 15 minutes after 5 failed sign-in attempts. Locked administrator accounts can only be unlocked by the service desk after identity verification."),
        PSection("5. Policy Review"),
        PText("The Security Office reviews this policy annually."),
        PBold("End of Policy"));

    /// <summary>
    /// Reproduces the owner's Phase 3 refinement findings: two metadata fields on one line ("Policy ID: … Version: …"),
    /// a second metadata line, and a bold end marker carrying the policy identifier after an em dash.
    /// </summary>
    public static byte[] ObservedPasswordPolicyPdf() => FlowPdf("Example Org - Internal Use Only", pageNumbers: true,
        PTitle("Password Management Policy", 16),
        PText("Policy ID: POL-SEC-001 Version: 1.0"),
        PText("Classification: Internal"),
        PSection("1. Purpose"),
        PText("This fictional policy defines how passwords protect Example Org accounts and systems."),
        PSection("2. Password Requirements"),
        PText("All accounts must meet the following requirements:"),
        PText("- Passwords must contain at least 14 characters."),
        PText("- Passwords must not be reused within 12 months."),
        PSection("3. Password Storage"),
        PText("Passwords must be stored only in the approved password manager. Exception: service credentials are stored in the secrets vault."),
        PSection("4. Policy Review"),
        PText("The Security Office reviews this policy every year."),
        PBold("End of Policy — POL-SEC-001")); // em dash, as in the owner's document

    /// <summary>A long standard: one section is far above the maximum chunk size and spans several pages.</summary>
    public static byte[] RemoteAccessStandardPdf()
    {
        var items = new List<FlowItem>
        {
            PTitle("Fictional Remote Access Standard", 16),
            PText("Standard ID: FIC-STD-014"),
            PText("Version: 1.3"),
            PSection("1. Scope"),
            PText("This fictional standard applies to all remote connections to Example Org networks, including connections from personal devices."),
            PSection("2. Remote Access Requirements"),
            PText("The following requirements apply to every remote session:")
        };
        for (int i = 1; i <= 36; i++)
        {
            string text = string.Create(CultureInfo.InvariantCulture,
                $"Requirement R{i:00}: remote sessions from managed device group {i} must use the approved VPN profile and multi-factor authentication, and they must terminate after {10 + (i % 5 * 5)} minutes of inactivity.");
            if (i % 6 == 0)
            {
                text += string.Create(CultureInfo.InvariantCulture, $" However, devices in group {i} may use the backup VPN gateway during a declared outage.");
            }

            items.Add(PText(text));
        }

        items.Add(PSection("3. Exceptions"));
        items.Add(PText("Exceptions to this standard require written approval from the Security Office. Approved exceptions expire after 90 days unless they are renewed."));
        return FlowPdf("Example Org - Remote Access Standard", pageNumbers: true, [.. items]);
    }

    // ------------------------------------------------------------ Arabic PDF

    /// <summary>
    /// A right-to-left PDF produced the way real generators do it: Arabic letters are shaped (presentation forms)
    /// and placed from right to left, so the content stream holds the glyphs in visual order. Requires
    /// <see cref="TestDocuments.UnicodeFontPath"/>.
    /// </summary>
    public static byte[] ArabicPolicyPdf()
    {
        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont font = builder.AddTrueTypeFont(File.ReadAllBytes(TestDocuments.UnicodeFontPath
            ?? throw new InvalidOperationException("No Unicode TrueType font is available.")));
        PdfPageBuilder page = builder.AddPage(PageSize.A4);
        (double Size, string Logical)[] lines = ArabicPdfLines;
        double y = 760;
        foreach (var (size, logical) in lines)
        {
            string visual = ArabicShaping.ToVisual(logical);
            // Right-aligned like an RTL paragraph: measure by placing once off-page is not available, so use a
            // fixed right margin with an approximate width (the extractor only relies on relative positions).
            page.AddText(visual, size, new PdfPoint(535 - (visual.Length * size * 0.45), y), font);
            y -= size * 2.4;
        }

        return builder.Build();
    }

    public static readonly (double Size, string Logical)[] ArabicPdfLines =
    [
        (16, "سياسة كلمات المرور التجريبية"),
        (13, "الغرض"),
        (11, "تحدد هذه السياسة التجريبية متطلبات كلمات المرور في المؤسسة."),
        (13, "المتطلبات"),
        (11, "يجب أن تتكون كلمة المرور من اثني عشر حرفا على الأقل."),
        (11, "يجب استخدام VPN عند الوصول عن بعد."),
        (11, "يجب تغيير كلمة المرور كل 90 يوما.")
    ];

    // ------------------------------------------------------------------ DOCX

    public enum DocxKind { Title, Heading1, Heading2, Heading3, Paragraph, List, Table }

    public sealed record DocxBlock(DocxKind Kind, string Text = "", int NumberingId = 0, int Level = 0, string[][]? Rows = null,
        bool RepeatHeaderRow = false, string? Footnote = null);

    public static DocxBlock WTitle(string text) => new(DocxKind.Title, text);
    public static DocxBlock WH1(string text) => new(DocxKind.Heading1, text);
    public static DocxBlock WH2(string text) => new(DocxKind.Heading2, text);
    public static DocxBlock WH3(string text) => new(DocxKind.Heading3, text);
    public static DocxBlock WP(string text, string? footnote = null) => new(DocxKind.Paragraph, text, Footnote: footnote);
    public static DocxBlock WList(int numberingId, string text, int level = 0) => new(DocxKind.List, text, numberingId, level);
    public static DocxBlock WTable(bool repeatHeaderRow, params string[][] rows) => new(DocxKind.Table, Rows: rows, RepeatHeaderRow: repeatHeaderRow);

    /// <summary>Numbering instances defined by <see cref="PolicyDocx"/>.</summary>
    public static class Numbering
    {
        public const int Headings = 1;      // "1.", "1.1", "1.1.1" (linked to the Heading styles when requested)
        public const int Letters = 2;       // "a)", "b)"
        public const int LettersRestart = 3; // same list definition as Letters, restarted at "a)"
        public const int Bullets = 4;       // bullet glyph (no text label)
        public const int Roman = 5;         // "(i)", "(ii)"
        public const int Decimal = 6;       // "1.", "2." (independent list)
    }

    /// <summary>
    /// A Word document built with the Open XML SDK the way Word stores it: Title/Heading styles, a numbering part
    /// (optionally linked to the heading styles), table header rows and footnotes.
    /// </summary>
    public static byte[] PolicyDocx(bool numberedHeadings, params DocxBlock[] blocks)
    {
        using var stream = new MemoryStream();
        using (WordprocessingDocument document = WordprocessingDocument.Create(stream, WordprocessingDocumentType.Document))
        {
            MainDocumentPart main = document.AddMainDocumentPart();
            main.AddNewPart<StyleDefinitionsPart>().Styles = new Styles(
                ParagraphStyle("Title", "Title", null, null),
                ParagraphStyle("Heading1", "heading 1", 0, numberedHeadings ? 0 : null),
                ParagraphStyle("Heading2", "heading 2", 1, numberedHeadings ? 1 : null),
                ParagraphStyle("Heading3", "heading 3", 2, numberedHeadings ? 2 : null),
                ParagraphStyle("ListParagraph", "List Paragraph", null, null));
            main.AddNewPart<NumberingDefinitionsPart>().Numbering = NumberingDefinitions();

            FootnotesPart? footnotes = null;
            int footnoteId = 0;
            var body = new Body();
            foreach (DocxBlock block in blocks)
            {
                if (block.Kind == DocxKind.Table)
                {
                    var table = new Table();
                    for (int r = 0; r < block.Rows!.Length; r++)
                    {
                        var row = new TableRow(block.Rows[r].Select(cell => new TableCell(new Paragraph(TextRun(cell)))).ToArray());
                        if (r == 0 && block.RepeatHeaderRow)
                        {
                            row.PrependChild(new TableRowProperties(new TableHeader()));
                        }

                        table.Append(row);
                    }

                    body.Append(table);
                    continue;
                }

                var paragraph = new Paragraph(TextRun(block.Text));
                string? style = block.Kind switch
                {
                    DocxKind.Title => "Title",
                    DocxKind.Heading1 => "Heading1",
                    DocxKind.Heading2 => "Heading2",
                    DocxKind.Heading3 => "Heading3",
                    DocxKind.List => "ListParagraph",
                    _ => null
                };
                if (style is not null)
                {
                    var properties = new ParagraphProperties(new ParagraphStyleId { Val = style });
                    if (block.Kind == DocxKind.List)
                    {
                        properties.Append(new NumberingProperties(new NumberingLevelReference { Val = block.Level },
                            new NumberingId { Val = block.NumberingId }));
                    }

                    paragraph.PrependChild(properties);
                }

                if (block.Footnote is not null)
                {
                    footnotes ??= CreateFootnotes(main);
                    footnoteId++;
                    paragraph.Append(new Run(new RunProperties(new VerticalTextAlignment { Val = VerticalPositionValues.Superscript }),
                        new FootnoteReference { Id = footnoteId }));
                    footnotes.Footnotes!.Append(new Footnote(new Paragraph(new Run(new FootnoteReferenceMark()), TextRun(" " + block.Footnote))) { Id = footnoteId });
                }

                body.Append(paragraph);
            }

            main.Document = new Document(body);
        }

        return stream.ToArray();
    }

    private static Run TextRun(string text) => new(new Text(text) { Space = SpaceProcessingModeValues.Preserve });

    private static FootnotesPart CreateFootnotes(MainDocumentPart main)
    {
        FootnotesPart part = main.AddNewPart<FootnotesPart>();
        part.Footnotes = new Footnotes(
            new Footnote(new Paragraph(new Run(new SeparatorMark()))) { Type = FootnoteEndnoteValues.Separator, Id = -1 },
            new Footnote(new Paragraph(new Run(new ContinuationSeparatorMark()))) { Type = FootnoteEndnoteValues.ContinuationSeparator, Id = 0 });
        return part;
    }

    private static Style ParagraphStyle(string id, string name, int? outline, int? headingNumberingLevel)
    {
        var properties = new StyleParagraphProperties();
        if (headingNumberingLevel is { } level)
        {
            properties.Append(new NumberingProperties(new NumberingLevelReference { Val = level }, new NumberingId { Val = Numbering.Headings }));
        }

        if (outline is { } o)
        {
            properties.Append(new OutlineLevel { Val = o });
        }

        return new Style(new StyleName { Val = name }, properties) { Type = StyleValues.Paragraph, StyleId = id };
    }

    private static DocumentFormat.OpenXml.Wordprocessing.Numbering NumberingDefinitions()
    {
        static Level Lvl(int index, NumberFormatValues format, string text, int start = 1) =>
            new(new StartNumberingValue { Val = start }, new NumberingFormat { Val = format }, new LevelText { Val = text }) { LevelIndex = index };

        return new DocumentFormat.OpenXml.Wordprocessing.Numbering(
            new AbstractNum(
                Lvl(0, NumberFormatValues.Decimal, "%1."),
                Lvl(1, NumberFormatValues.Decimal, "%1.%2"),
                Lvl(2, NumberFormatValues.Decimal, "%1.%2.%3"))
            { AbstractNumberId = 1 },
            new AbstractNum(Lvl(0, NumberFormatValues.LowerLetter, "%1)"), Lvl(1, NumberFormatValues.LowerRoman, "%2.")) { AbstractNumberId = 2 },
            new AbstractNum(Lvl(0, NumberFormatValues.Bullet, "•")) { AbstractNumberId = 3 },
            new AbstractNum(Lvl(0, NumberFormatValues.LowerRoman, "(%1)")) { AbstractNumberId = 4 },
            new AbstractNum(Lvl(0, NumberFormatValues.Decimal, "%1.")) { AbstractNumberId = 5 },
            new NumberingInstance(new AbstractNumId { Val = 1 }) { NumberID = Numbering.Headings },
            new NumberingInstance(new AbstractNumId { Val = 2 }) { NumberID = Numbering.Letters },
            new NumberingInstance(new AbstractNumId { Val = 2 },
                new LevelOverride(new StartOverrideNumberingValue { Val = 1 }) { LevelIndex = 0 })
            { NumberID = Numbering.LettersRestart },
            new NumberingInstance(new AbstractNumId { Val = 3 }) { NumberID = Numbering.Bullets },
            new NumberingInstance(new AbstractNumId { Val = 4 }) { NumberID = Numbering.Roman },
            new NumberingInstance(new AbstractNumId { Val = 5 }) { NumberID = Numbering.Decimal });
    }

    /// <summary>Mirrors the owner's manual-test DOCX: a title, metadata, short sections, a list, a table and an exception.</summary>
    public static byte[] AccessControlPolicyDocx() => PolicyDocx(false,
        WTitle("Fictional Employee Access Control Policy"),
        WP("Policy ID: FIC-SEC-005"),
        WP("Version: 1.0"),
        WP("Owner: Fictional IT Department"),
        WH1("Purpose"),
        WP("This fictional policy explains how employees receive, use and lose access to Example Org systems."),
        WH1("Scope"),
        WP("It applies to employees, contractors and interns who use Example Org systems."),
        WH1("Access Permissions"),
        WP("Access is granted on the principle of least privilege:"),
        WList(Numbering.Bullets, "Managers request access for their team members."),
        WList(Numbering.Bullets, "The IT Department grants only the access required for the role."),
        WList(Numbering.Bullets, "Access rights are reviewed every six months."),
        WTable(true, ["Role", "Access level", "Approval"], ["Employee", "Standard", "Line manager"],
            ["Contractor", "Limited", "Line manager and IT"], ["Administrator", "Privileged", "Security Office"]),
        WH1("Account Termination"),
        WP("Accounts of departing employees must be disabled within 24 hours of their last working day. Exception: accounts required for a legal hold are disabled but retained."),
        WH1("Policy Review"),
        WP("This policy is reviewed every year by the IT Department."));

    /// <summary>Word automatic numbering on headings and lists, a list restart, a large table with a repeated header row, and a footnote.</summary>
    public static byte[] DataClassificationPolicyDocx()
    {
        var rows = new List<string[]> { new[] { "Record type", "Classification", "Retention period", "Disposal method" } };
        string[] classes = ["Public", "Internal", "Confidential", "Restricted"];
        for (int i = 1; i <= 30; i++)
        {
            rows.Add([string.Create(CultureInfo.InvariantCulture, $"Fictional record type {i:00} for the operations register"), classes[i % 4],
                string.Create(CultureInfo.InvariantCulture, $"{1 + (i % 7)} years after closure"),
                i % 2 == 0 ? "Secure shredding with a disposal certificate" : "Cryptographic erasure of all copies"]);
        }

        return PolicyDocx(true,
            WTitle("Fictional Data Classification Policy"),
            WP("Policy ID: FIC-DAT-003"),
            WH1("Purpose"),
            WP("This fictional policy defines how Example Org classifies and protects information."),
            WH1("Classification Levels"),
            WP("Information is classified into one of the following levels:"),
            WList(Numbering.Letters, "Public: information approved for release."),
            WList(Numbering.Letters, "Internal: information for employees only."),
            WList(Numbering.Letters, "Confidential: information limited to named groups."),
            WH2("Handling Confidential Information"),
            WP("Confidential information must be:"),
            WList(Numbering.LettersRestart, "encrypted at rest and in transit;"),
            WList(Numbering.LettersRestart, "shared only through approved channels;"),
            WList(Numbering.LettersRestart, "labelled on every page."),
            WH2("Labelling"),
            WList(Numbering.Roman, "Documents carry the label in the header."),
            WList(Numbering.Roman, "Emails carry the label in the subject line."),
            WH1("Data Retention Schedule"),
            WP("The retention periods for each record type are listed below:"),
            WTable(true, [.. rows]),
            WH1("Exceptions"),
            WP("Exceptions are approved by the Data Protection Officer.", footnote: "The Data Protection Officer may delegate approval to a named deputy in writing."),
            WList(Numbering.Decimal, "Submit the exception request form."),
            WList(Numbering.Decimal, "Record the approval in the exceptions register."));
    }

    /// <summary>An Arabic policy (logical order, as Word stores it) with mixed Arabic-English text.</summary>
    public static byte[] ArabicPolicyDocx() => PolicyDocx(false,
        WTitle("سياسة أمن المعلومات التجريبية"),
        WP("رقم السياسة: FIC-AR-001"),
        WH1("1. الغرض"),
        WP("تحدد هذه السياسة التجريبية قواعد حماية المعلومات في المؤسسة. تنطبق على جميع الموظفين."),
        WH1("2. كلمات المرور"),
        WP("يجب أن تتكون كلمة المرور من 14 حرفا على الأقل. يجب استخدام المصادقة متعددة العوامل (MFA) لجميع حسابات VPN."),
        WP("هل يمكن مشاركة كلمة المرور؟ لا، يمنع ذلك منعا باتا."),
        WH1("3. الاستثناءات"),
        WP("تتطلب الاستثناءات موافقة مكتب أمن المعلومات (Security Office)."));
}

/// <summary>
/// Minimal Arabic contextual shaping and visual reordering for building realistic RTL test PDFs. Covers the basic
/// Arabic letters and the lam-alef ligature; enough for the fictional fixtures, not a general bidi implementation.
/// </summary>
public static class ArabicShaping
{
    // isolated, final, initial, medial (0 = form does not exist: the letter does not join to the following letter)
    private static readonly Dictionary<char, int[]> Forms = new()
    {
        ['ء'] = [0xFE80, 0, 0, 0],
        ['آ'] = [0xFE81, 0xFE82, 0, 0],
        ['أ'] = [0xFE83, 0xFE84, 0, 0],
        ['ؤ'] = [0xFE85, 0xFE86, 0, 0],
        ['إ'] = [0xFE87, 0xFE88, 0, 0],
        ['ئ'] = [0xFE89, 0xFE8A, 0xFE8B, 0xFE8C],
        ['ا'] = [0xFE8D, 0xFE8E, 0, 0],
        ['ب'] = [0xFE8F, 0xFE90, 0xFE91, 0xFE92],
        ['ة'] = [0xFE93, 0xFE94, 0, 0],
        ['ت'] = [0xFE95, 0xFE96, 0xFE97, 0xFE98],
        ['ث'] = [0xFE99, 0xFE9A, 0xFE9B, 0xFE9C],
        ['ج'] = [0xFE9D, 0xFE9E, 0xFE9F, 0xFEA0],
        ['ح'] = [0xFEA1, 0xFEA2, 0xFEA3, 0xFEA4],
        ['خ'] = [0xFEA5, 0xFEA6, 0xFEA7, 0xFEA8],
        ['د'] = [0xFEA9, 0xFEAA, 0, 0],
        ['ذ'] = [0xFEAB, 0xFEAC, 0, 0],
        ['ر'] = [0xFEAD, 0xFEAE, 0, 0],
        ['ز'] = [0xFEAF, 0xFEB0, 0, 0],
        ['س'] = [0xFEB1, 0xFEB2, 0xFEB3, 0xFEB4],
        ['ش'] = [0xFEB5, 0xFEB6, 0xFEB7, 0xFEB8],
        ['ص'] = [0xFEB9, 0xFEBA, 0xFEBB, 0xFEBC],
        ['ض'] = [0xFEBD, 0xFEBE, 0xFEBF, 0xFEC0],
        ['ط'] = [0xFEC1, 0xFEC2, 0xFEC3, 0xFEC4],
        ['ظ'] = [0xFEC5, 0xFEC6, 0xFEC7, 0xFEC8],
        ['ع'] = [0xFEC9, 0xFECA, 0xFECB, 0xFECC],
        ['غ'] = [0xFECD, 0xFECE, 0xFECF, 0xFED0],
        ['ف'] = [0xFED1, 0xFED2, 0xFED3, 0xFED4],
        ['ق'] = [0xFED5, 0xFED6, 0xFED7, 0xFED8],
        ['ك'] = [0xFED9, 0xFEDA, 0xFEDB, 0xFEDC],
        ['ل'] = [0xFEDD, 0xFEDE, 0xFEDF, 0xFEE0],
        ['م'] = [0xFEE1, 0xFEE2, 0xFEE3, 0xFEE4],
        ['ن'] = [0xFEE5, 0xFEE6, 0xFEE7, 0xFEE8],
        ['ه'] = [0xFEE9, 0xFEEA, 0xFEEB, 0xFEEC],
        ['و'] = [0xFEED, 0xFEEE, 0, 0],
        ['ى'] = [0xFEEF, 0xFEF0, 0, 0],
        ['ي'] = [0xFEF1, 0xFEF2, 0xFEF3, 0xFEF4]
    };

    private static bool IsArabic(char c) => Forms.ContainsKey(c);

    private static bool JoinsForward(char c) => Forms.TryGetValue(c, out int[]? f) && f[2] != 0;

    /// <summary>Shapes one word in logical order into presentation forms (still logical order).</summary>
    public static string Shape(string word)
    {
        var output = new StringBuilder();
        for (int i = 0; i < word.Length; i++)
        {
            char c = word[i];
            if (!IsArabic(c))
            {
                output.Append(c);
                continue;
            }

            bool joinedBefore = i > 0 && JoinsForward(word[i - 1]);
            if (c == 'ل' && i + 1 < word.Length && word[i + 1] is 'ا' or 'أ' or 'إ' or 'آ')
            {
                int baseForm = word[i + 1] switch { 'آ' => 0xFEF5, 'أ' => 0xFEF7, 'إ' => 0xFEF9, _ => 0xFEFB };
                output.Append((char)(baseForm + (joinedBefore ? 1 : 0)));
                i++;
                continue;
            }

            bool joinsAfter = JoinsForward(c) && i + 1 < word.Length && IsArabic(word[i + 1]);
            int[] forms = Forms[c];
            output.Append((char)(joinedBefore && joinsAfter ? forms[3] : joinedBefore ? forms[1] : joinsAfter ? forms[2] : forms[0]));
        }

        return output.ToString();
    }

    /// <summary>
    /// Converts a right-to-left line (logical order) into the left-to-right glyph order a renderer draws: word
    /// order reversed, Arabic words shaped and reversed, runs of left-to-right words (Latin, digits) kept in order.
    /// </summary>
    public static string ToVisual(string logical)
    {
        List<string> words = [.. logical.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        words.Reverse();
        var visual = new List<string>();
        for (int i = 0; i < words.Count;)
        {
            if (words[i].Any(IsArabic))
            {
                char[] shaped = Shape(words[i]).ToCharArray();
                Array.Reverse(shaped);
                visual.Add(new string(shaped));
                i++;
                continue;
            }

            int start = i;
            while (i < words.Count && !words[i].Any(IsArabic))
            {
                i++;
            }

            visual.AddRange(words.GetRange(start, i - start).AsEnumerable().Reverse());
        }

        return string.Join(' ', visual);
    }
}
