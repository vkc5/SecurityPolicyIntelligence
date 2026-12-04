using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;
using SecurityPolicy.Contracts.Ai;

namespace SecurityPolicy.Web.Views;

/// <summary>
/// Renders a validated answer as compact, structured HTML: paragraphs, headings, bullet and numbered lists, simple
/// tables and **bold** text, with citation chips inline right after the statement they support.
/// Safety: every piece of model or document text is HTML-encoded; the only markup produced is the fixed set of tags
/// written here (p, h3, ul, ol, li, table, strong, a, span). Model text can never create links, attributes or scripts —
/// citation links point only to server-issued citation ids. No whitespace is emitted inside blocks, so nothing depends
/// on white-space handling in CSS (the cause of the earlier indentation and line breaks).
/// </summary>
public static class AnswerRenderer
{
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Default;

    public static IHtmlContent Render(ConversationMessageResponse message, Func<CitationResponse, string> sourceUrl)
    {
        var html = new StringBuilder();
        if (message.Parts.Count == 0)
        {
            foreach (string paragraph in message.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                html.Append("<p dir=\"auto\">").Append(Inline(paragraph)).Append("</p>");
            }

            return new HtmlString(html.ToString());
        }

        Dictionary<string, CitationResponse> citations = message.Citations.GroupBy(c => c.Label).ToDictionary(g => g.Key, g => g.First());
        string? openList = null;
        foreach (AnswerPartResponse part in message.Parts)
        {
            string kind = AnswerPartKinds.All.Contains(part.Kind) ? part.Kind : AnswerPartKinds.Paragraph;
            string? list = kind == AnswerPartKinds.Bullet ? "ul" : kind == AnswerPartKinds.Numbered ? "ol" : null;
            if (openList is not null && openList != list)
            {
                html.Append("</").Append(openList).Append('>');
                openList = null;
            }

            if (list is not null && openList is null)
            {
                html.Append('<').Append(list).Append(" class=\"answer-list\" dir=\"auto\">");
                openList = list;
            }

            string chips = Chips(part.Citations, citations, sourceUrl);
            switch (kind)
            {
                case AnswerPartKinds.Heading:
                    html.Append("<h3 class=\"answer-heading\" dir=\"auto\">").Append(Inline(part.Text)).Append("</h3>");
                    break;
                case AnswerPartKinds.Bullet or AnswerPartKinds.Numbered:
                    html.Append("<li dir=\"auto\">").Append(Inline(part.Text)).Append(chips).Append("</li>");
                    break;
                case AnswerPartKinds.Table:
                    html.Append(Table(part.Text)).Append(chips.Length == 0 ? string.Empty : "<p class=\"answer-table-sources\" dir=\"auto\">" + chips.TrimStart() + "</p>");
                    break;
                default:
                    html.Append("<p dir=\"auto\">").Append(Inline(part.Text)).Append(chips).Append("</p>");
                    break;
            }
        }

        if (openList is not null)
        {
            html.Append("</").Append(openList).Append('>');
        }

        return new HtmlString(html.ToString());
    }

    /// <summary>Encoded text with **bold** spans (unbalanced markers are shown as text).</summary>
    public static string Inline(string text)
    {
        var html = new StringBuilder(text.Length + 16);
        int position = 0;
        while (position < text.Length)
        {
            int open = text.IndexOf("**", position, StringComparison.Ordinal);
            int close = open < 0 ? -1 : text.IndexOf("**", open + 2, StringComparison.Ordinal);
            if (open < 0 || close < 0 || close == open + 2)
            {
                html.Append(Encoder.Encode(text[position..]));
                break;
            }

            html.Append(Encoder.Encode(text[position..open]))
                .Append("<strong>").Append(Encoder.Encode(text[(open + 2)..close])).Append("</strong>");
            position = close + 2;
        }

        return html.ToString();
    }

    private static string Chips(IReadOnlyList<string> labels, Dictionary<string, CitationResponse> citations, Func<CitationResponse, string> sourceUrl)
    {
        if (labels.Count == 0)
        {
            return string.Empty;
        }

        var html = new StringBuilder("<span class=\"citations\" dir=\"ltr\">");
        foreach (string label in labels)
        {
            string text = Encoder.Encode(label);
            if (citations.TryGetValue(label, out CitationResponse? citation) && citation.Available)
            {
                string title = Encoder.Encode($"{citation.DocumentTitle} — {citation.SourceReference}");
                html.Append("<a class=\"citation-chip\" href=\"").Append(Encoder.Encode(sourceUrl(citation))).Append("\" title=\"").Append(title)
                    .Append("\" aria-label=\"Source ").Append(text).Append(": ").Append(title).Append("\">").Append(text).Append("</a>");
            }
            else
            {
                html.Append("<span class=\"citation-chip is-unavailable\" title=\"This source is no longer available to you\">").Append(text).Append("</span>");
            }
        }

        return html.Append("</span>").ToString();
    }

    /// <summary>Rows are lines; cells are separated by " | ". The first row is the header. Malformed tables fall back to paragraphs.</summary>
    private static string Table(string text)
    {
        List<string[]> rows = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(r => !IsSeparator(r))
            .Select(r => r.Trim('|').Split('|').Select(c => c.Trim()).ToArray()).ToList();
        if (rows.Count < 2 || rows.Any(r => r.Length < 2))
        {
            return string.Concat(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => "<p dir=\"auto\">" + Inline(line) + "</p>"));
        }

        var html = new StringBuilder("<div class=\"answer-table-wrap\"><table class=\"answer-table\" dir=\"auto\"><thead><tr>");
        foreach (string cell in rows[0])
        {
            html.Append("<th scope=\"col\">").Append(Inline(cell)).Append("</th>");
        }

        html.Append("</tr></thead><tbody>");
        foreach (string[] row in rows.Skip(1))
        {
            html.Append("<tr>");
            foreach (string cell in row)
            {
                html.Append("<td>").Append(Inline(cell)).Append("</td>");
            }

            html.Append("</tr>");
        }

        return html.Append("</tbody></table></div>").ToString();
    }

    private static bool IsSeparator(string row) => row.Length > 0 && row.All(c => c is '|' or '-' or ':' or ' ');
}
