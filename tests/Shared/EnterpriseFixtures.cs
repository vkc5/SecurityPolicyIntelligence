using System.Globalization;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using PageSize = UglyToad.PdfPig.Content.PageSize;

namespace SecurityPolicy.Tests.Shared;

/// <summary>A generated document plus its ground truth: every body sentence and the heading of the section it belongs to.</summary>
public sealed record GeneratedDocument(string Name, string ContentType, byte[] Content, IReadOnlyList<(string Sentence, string Section)> Truth);

/// <summary>
/// Fictional documents with the structure of large enterprise security frameworks (control catalogues like
/// NIST SP 800-53, management-system standards like ISO/IEC 27001 with Annex A, requirement matrices like PCI DSS).
/// No text is copied from those publications; everything is generated. Layout traits observed in real framework PDFs
/// are reproduced: identifiers and section numbers drawn as separate text beside headings, bullets drawn apart from
/// their text, enumerated items, running headers that change per chapter, vertical text in the side margin, a table of
/// contents with dot leaders, cross-references, qualifiers, two-column pages and multi-page tables.
/// </summary>
public static class EnterpriseFixtures
{
    public const string PdfType = "application/pdf";
    public const string DocxType = "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

    private static readonly string[] Families = ["AC", "AU", "CM", "IA", "IR", "MP", "PE", "SC", "SI", "SR", "RA", "PL"];
    private static readonly string[] FamilyNames =
        ["ACCESS CONTROL", "AUDIT AND ACCOUNTABILITY", "CONFIGURATION MANAGEMENT", "IDENTIFICATION AND AUTHENTICATION",
         "INCIDENT RESPONSE", "MEDIA PROTECTION", "PHYSICAL PROTECTION", "SYSTEM PROTECTION", "SYSTEM INTEGRITY",
         "SUPPLY CHAIN", "RISK ASSESSMENT", "PLANNING"];
    private static readonly string[] Topics =
        ["ACCOUNT REVIEW", "SESSION LIMITS", "LOG RETENTION", "BASELINE SETTINGS", "AUTHENTICATOR STRENGTH", "RESPONSE TESTING",
         "MEDIA SANITIZATION", "VISITOR ESCORTS", "BOUNDARY FILTERING", "PATCH VERIFICATION", "SUPPLIER REVIEW", "THREAT MODELLING"];

    // ------------------------------------------------------------------ positioned PDF layout

    /// <summary>One text run at a fixed x position; runs of one <see cref="Row"/> share a baseline.</summary>
    public sealed record Run(double X, string Text, double Size = 10, bool Bold = false);

    public sealed record Row(IReadOnlyList<Run> Runs, double SpaceAfter = 4, bool PageBreakBefore = false);

    private static Row Line(string text, double size = 10, bool bold = false, double x = 72, double after = 4) => new([new Run(x, text, size, bold)], after);

    private static IEnumerable<Row> Paragraph(string text, double size = 10, double x = 72, int width = 92)
    {
        var words = text.Split(' ');
        var line = new System.Text.StringBuilder();
        var rows = new List<Row>();
        foreach (string word in words)
        {
            if (line.Length > 0 && line.Length + word.Length + 1 > width)
            {
                rows.Add(Line(line.ToString(), size, x: x, after: 2));
                line.Clear();
            }

            line.Append(line.Length > 0 ? " " : string.Empty).Append(word);
        }

        rows.Add(Line(line.ToString(), size, x: x, after: 8));
        return rows;
    }

    /// <summary>
    /// Lays out rows top to bottom with page breaks, a running header that names the current chapter, a "Page n"
    /// footer and a short vertical-margin notice in the left margin of every page (like publication notices).
    /// </summary>
    public static byte[] LayoutPdf(IReadOnlyList<Row> rows, Func<int, string>? runningHeader = null, IReadOnlyList<int>? chapterStarts = null,
        string? sideNotice = "Example Org fictional", bool twoColumn = false)
    {
        var pages = new List<List<(Row Row, double Y)>> { new() };
        double top = 745, bottom = 70, y = top;
        foreach (Row row in rows)
        {
            double height = row.Runs.Max(r => r.Size) * 1.25;
            if (row.PageBreakBefore || (y - height < bottom && pages[^1].Count > 0))
            {
                pages.Add([]);
                y = top;
            }

            pages[^1].Add((row, y));
            y -= height + row.SpaceAfter;
        }

        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        PdfDocumentBuilder.AddedFont bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        int chapter = 0;
        for (int p = 0; p < pages.Count; p++)
        {
            PdfPageBuilder page = builder.AddPage(PageSize.A4);
            while (chapterStarts is not null && chapter + 1 < chapterStarts.Count && p >= chapterStarts[chapter + 1])
            {
                chapter++;
            }

            if (runningHeader is not null)
            {
                page.AddText(runningHeader(chapter), 8, new PdfPoint(72, 805), regular);
            }

            if (sideNotice is not null)
            {
                page.AddText(sideNotice, 5, new PdfPoint(6, 420), regular);
            }

            page.AddText(string.Create(CultureInfo.InvariantCulture, $"Page {p + 1}"), 8, new PdfPoint(280, 35), regular);
            foreach (var (row, rowY) in pages[p])
            {
                foreach (Run run in row.Runs)
                {
                    page.AddText(run.Text, run.Size, new PdfPoint(run.X, rowY), run.Bold ? bold : regular);
                }
            }
        }

        return builder.Build();
    }

    // ------------------------------------------------------------------ control catalogue (NIST-like)

    /// <summary>
    /// A control catalogue: chapters, families, controls with identifiers drawn apart from their titles, enumerated
    /// statements, discussion, related-control cross-references, control enhancements with exceptions, bulleted lists.
    /// About 1.5 pages per control.
    /// </summary>
    public static GeneratedDocument ControlCatalog(int families, int controlsPerFamily, string name = "control-catalog.pdf")
    {
        var truth = new List<(string, string)>();
        var rows = new List<Row>
        {
            Line("Fictional Security and Privacy Control Catalog", 18, true, after: 10),
            Line("Document ID: FIC-CAT-053 Version: 5.1", after: 2),
            Line("Classification: Public", after: 16),
            Line("Table of Contents", 13, true, after: 8)
        };
        for (int f = 0; f < families; f++)
        {
            rows.Add(Line($"3.{f + 1} {FamilyNames[f % FamilyNames.Length]} {string.Concat(new string('.', 60))} {f * controlsPerFamily + 3}", after: 2));
        }

        var chapterStarts = new List<int> { 0 };
        rows.Add(new Row([new Run(72, "CHAPTER ONE", 12, true)], 6, PageBreakBefore: true));
        rows.Add(Line("INTRODUCTION", 15, true, after: 10));
        rows.Add(new Row([new Run(72, "1.1", 12, true), new Run(110, "PURPOSE", 12, true)], 8));
        string purpose = "This fictional catalog defines security and privacy controls for Example Org systems. It is organized by control family.";
        rows.AddRange(Paragraph(purpose));
        truth.AddRange(Sentences(purpose, "1.1 PURPOSE"));
        rows.Add(new Row([new Run(72, "1.2", 12, true), new Run(110, "CONTROL STRUCTURE", 12, true)], 8));
        string structure = "Each control has a statement, a discussion and related controls. Control enhancements add capability to a base control.";
        rows.AddRange(Paragraph(structure));
        truth.AddRange(Sentences(structure, "1.2 CONTROL STRUCTURE"));

        rows.Add(new Row([new Run(72, "CHAPTER TWO", 12, true)], 6, PageBreakBefore: true));
        rows.Add(Line("THE CONTROLS", 15, true, after: 10));
        for (int f = 0; f < families; f++)
        {
            string family = Families[f % Families.Length] + (f >= Families.Length ? (f / Families.Length).ToString(CultureInfo.InvariantCulture) : string.Empty);
            string familyHeading = $"2.{f + 1} {FamilyNames[f % FamilyNames.Length]}";
            rows.Add(new Row([new Run(72, $"2.{f + 1}", 12, true), new Run(110, FamilyNames[f % FamilyNames.Length], 12, true)], 8));
            for (int c = 1; c <= controlsPerFamily; c++)
            {
                string id = $"{family}-{c}";
                string title = $"{Topics[(f + c) % Topics.Length]} {c}";
                string heading = $"{id} {title}";
                rows.Add(new Row([new Run(72, id, 10, true), new Run(130, title, 10, true)], 6));
                rows.Add(Line("Control:", 10, true, after: 2));
                foreach (char item in "abc")
                {
                    string statement = $"Statement {item} of {id} requires the organization to review setting {item}{c} every {30 + c} days.";
                    rows.Add(new Row([new Run(90, $"{item}.", 10), new Run(108, statement, 10)], 3));
                    truth.Add((statement, heading));
                }

                string discussion = $"The discussion of {id} explains why the setting matters for {title.ToLowerInvariant()}. " +
                    $"Organizations apply {id} to every system in scope. Some systems inherit {id} from a common provider.";
                rows.Add(Line("Discussion:", 10, true, after: 2));
                rows.AddRange(Paragraph(discussion));
                truth.AddRange(Sentences(discussion, heading));
                string related = $"Related Controls: {family}-{(c % controlsPerFamily) + 1}, AU-{c}, see section 1.2.";
                rows.Add(Line(related, after: 6));
                truth.Add((related, heading));
                rows.Add(Line("Control Enhancements:", 10, true, after: 2));
                string enhancementTitle = $"({c}) {title} | AUTOMATED SUPPORT";
                rows.Add(Line(enhancementTitle, 9, true, x: 90, after: 2));
                string enhancement = $"Automate the review required by {id} with approved tools. Exception: systems without network access are reviewed manually under {id}.";
                rows.AddRange(Paragraph(enhancement, x: 90, width: 86));
                truth.AddRange(Sentences(enhancement, heading));
                foreach (int b in new[] { 1, 2 })
                {
                    string bullet = $"Evidence {b} for {id} is retained for {b + 2} years.";
                    rows.Add(new Row([new Run(90, "•", 10), new Run(104, bullet, 10)], 3));
                    truth.Add((bullet, heading));
                }
            }
        }

        chapterStarts.Add(1);
        chapterStarts.Add(2);
        byte[] pdf = LayoutPdf(rows, chapter => $"FIC CATALOG 053 | {(chapter <= 1 ? "CHAPTER ONE" : "CHAPTER TWO")}", chapterStarts);
        return new GeneratedDocument(name, PdfType, pdf, truth);
    }

    // ------------------------------------------------------------------ management-system standard (ISO-like)

    /// <summary>
    /// A management-system standard: numbered clauses to three levels ("6.1.2"), cross-references, a long clause,
    /// and an Annex with lettered clause numbers ("A.5", "A.5.1") and a reference table.
    /// </summary>
    public static GeneratedDocument IsmsStandard(int annexThemes = 4, int controlsPerTheme = 8, string name = "isms-standard.pdf")
    {
        var truth = new List<(string, string)>();
        var rows = new List<Row>
        {
            Line("Fictional Information Security Management Standard", 18, true, after: 10),
            Line("Reference Number: FIC-ISMS-27K Revision: 3", after: 16)
        };

        void Clause(string number, string title, double size, params string[] paragraphs)
        {
            rows.Add(Line($"{number} {title}", size, true, after: 6));
            foreach (string paragraph in paragraphs)
            {
                rows.AddRange(Paragraph(paragraph));
                truth.AddRange(Sentences(paragraph, $"{number} {title}"));
            }
        }

        Clause("4", "Context of the organization", 13, "The organization shall determine external and internal issues relevant to its purpose.");
        Clause("4.1", "Understanding the organization", 11, "Issues include legal requirements and the expectations of interested parties (see 4.2).");
        Clause("4.2", "Interested parties", 11, "The organization shall determine interested parties and their requirements.");
        Clause("6", "Planning", 13, "Planning addresses risks and opportunities.");
        Clause("6.1", "Actions to address risks", 11, "The organization shall plan actions to address risks.");
        Clause("6.1.2", "Risk assessment", 10.5, string.Join(' ', Enumerable.Range(1, 40).Select(i =>
            $"Risk criterion {i} shall be applied consistently and documented in the risk register.")));
        Clause("6.1.3", "Risk treatment", 10.5, "The organization shall select treatment options and compare them with Annex A (see 6.1.2). However, controls can also come from other sources.");
        rows.Add(new Row([new Run(72, "Annex A (normative) Reference controls", 13, true)], 8, PageBreakBefore: true));
        string annexIntro = "The controls in this annex are fictional and support clause 6.1.3.";
        rows.AddRange(Paragraph(annexIntro));
        truth.AddRange(Sentences(annexIntro, "Annex A (normative) Reference controls"));
        for (int t = 5; t < 5 + annexThemes; t++)
        {
            rows.Add(Line($"A.{t} Theme {t} controls", 11, true, after: 6));
            for (int c = 1; c <= controlsPerTheme; c++)
            {
                string heading = $"A.{t}.{c} Control {t}.{c}";
                rows.Add(Line(heading, 10.5, true, after: 4));
                string text = $"Control A.{t}.{c} shall be implemented and reviewed at planned intervals. Guidance for A.{t}.{c} is given in the implementation guide.";
                rows.AddRange(Paragraph(text));
                truth.AddRange(Sentences(text, heading));
            }
        }

        byte[] pdf = LayoutPdf(rows, _ => "FIC-ISMS-27K:2026 (fictional)", sideNotice: null);
        return new GeneratedDocument(name, PdfType, pdf, truth);
    }

    // ------------------------------------------------------------------ layouts

    /// <summary>Two columns per page: the reading order must take the whole left column before the right one.</summary>
    public static GeneratedDocument TwoColumnPdf(string name = "two-column.pdf")
    {
        var truth = new List<(string, string)>();
        var builder = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        PdfDocumentBuilder.AddedFont bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        PdfPageBuilder page = builder.AddPage(PageSize.A4);
        page.AddText("Fictional Two-Column Bulletin", 18, new PdfPoint(72, 780), bold);
        foreach (var (x, column) in new[] { (72.0, "Left"), (320.0, "Right") })
        {
            double y = 740;
            page.AddText($"{column} column", 12, new PdfPoint(x, y), bold);
            y -= 22;
            for (int i = 1; i <= 12; i++)
            {
                string sentence = $"{column} column sentence {i} stays in order.";
                page.AddText(sentence, 10, new PdfPoint(x, y), regular);
                truth.Add((sentence, $"{column} column"));
                y -= 14;
            }
        }

        return new GeneratedDocument(name, PdfType, builder.Build(), truth);
    }

    /// <summary>A table drawn as positioned cells over several pages, with the header row repeated on each page.</summary>
    public static GeneratedDocument MultiPageTablePdf(int rows = 90, string name = "multi-page-table.pdf")
    {
        var truth = new List<(string, string)>();
        var layout = new List<Row> { Line("Fictional Retention Schedule", 16, true, after: 10), Line("1 Retention periods", 12, true, after: 8) };
        Row header = new([new Run(72, "Record", 10, true), new Run(250, "Retention", 10, true), new Run(380, "Owner", 10, true)], 6);
        for (int i = 1; i <= rows; i++)
        {
            if (i % 45 == 1)
            {
                layout.Add(header with { PageBreakBefore = i > 1 });
            }

            string record = $"Record class R{i:000}";
            layout.Add(new Row([new Run(72, record), new Run(250, $"{1 + (i % 9)} years"), new Run(380, $"Owner team {i % 7}")], 3));
            truth.Add((record, "1 Retention periods"));
        }

        return new GeneratedDocument(name, PdfType, LayoutPdf(layout, _ => "Fictional schedule", sideNotice: null), truth);
    }

    // ------------------------------------------------------------------ requirements matrix (PCI-like DOCX)

    /// <summary>
    /// A requirements document in Word: numbered requirements and sub-requirements (automatic numbering), applicability
    /// notes (qualifiers) and a large testing table with a repeated header row.
    /// </summary>
    public static GeneratedDocument RequirementsMatrixDocx(int requirements = 6, int subRequirements = 6, int tableRows = 60, string name = "requirements-matrix.docx")
    {
        var truth = new List<(string, string)>();
        var blocks = new List<PolicyFixtures.DocxBlock>
        {
            PolicyFixtures.WTitle("Fictional Payment Data Security Requirements"),
            PolicyFixtures.WP("Document Number: FIC-PAY-4 | Version: 4.0")
        };
        for (int r = 1; r <= requirements; r++)
        {
            blocks.Add(PolicyFixtures.WH1($"Requirement area {r}"));
            for (int s = 1; s <= subRequirements; s++)
            {
                blocks.Add(PolicyFixtures.WH2($"Sub-requirement {r}.{s} controls"));
                string text = $"Requirement {r}.{s} mandates that stored account data is protected with method {s}. " +
                    $"Applicability notes: requirement {r}.{s} does not apply to fictional test environments without real data.";
                blocks.Add(PolicyFixtures.WP(text));
                truth.AddRange(Sentences(text, $"{r}.{s} Sub-requirement {r}.{s} controls"));
            }
        }

        blocks.Add(PolicyFixtures.WH1("Testing procedures"));
        var table = new List<string[]> { new[] { "Requirement", "Testing procedure", "Expected evidence" } };
        for (int i = 1; i <= tableRows; i++)
        {
            table.Add([$"Requirement {1 + (i % requirements)}.{1 + (i % subRequirements)}", $"Examine configuration item {i:000}", $"Signed review record {i:000}"]);
            truth.Add(($"Examine configuration item {i:000}", $"{requirements + 1}. Testing procedures"));
        }

        blocks.Add(PolicyFixtures.WTable(true, [.. table]));
        return new GeneratedDocument(name, DocxType, PolicyFixtures.PolicyDocx(true, [.. blocks]), truth);
    }

    private static IEnumerable<(string, string)> Sentences(string paragraph, string section) =>
        paragraph.Split(". ", StringSplitOptions.RemoveEmptyEntries).Select(s => (s.EndsWith('.') ? s : s + ".", section));
}
