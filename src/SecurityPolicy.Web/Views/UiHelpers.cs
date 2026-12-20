using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Html;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Rendering;
using SecurityPolicy.Web.ApiClients;

namespace SecurityPolicy.Web.Views;

/// <summary>Reusable presentation helpers for the design system (icons, badges, formatting).</summary>
public static class UiHelpers
{
    public static IHtmlContent Icon(this IHtmlHelper _, string name, string? css = null) =>
        new HtmlString($"<svg class=\"icon{(css is null ? string.Empty : " " + HtmlEncoder.Default.Encode(css))}\" aria-hidden=\"true\" focusable=\"false\"><use href=\"/images/icons.svg#i-{HtmlEncoder.Default.Encode(name)}\"></use></svg>");

    /// <summary>Consistent status indicator. Tone is derived from the value; text is always visible (not colour-only).</summary>
    public static IHtmlContent Badge(this IHtmlHelper _, string? value, string? label = null)
    {
        string tone = value switch
        {
            "Pass" or "Correct" or "Added" or "Clean" or "Active" or "Success" or "Passed" or "Download" or "Sent" or "Completed" or "Indexed" or "Answered" or "Ready" or "Available" => "success",
            "PartiallyCorrect" or "Modified" or "Cancelled" or "OcrPartial" or "OcrDisabled" or "OcrUnavailable" or "OcrNoTextFound" or "Partial" or "PendingActivation" or "Denied" or "Confidential" or "View" or "Queued" or "Skipped" or "RequiresOcr" or "InsufficientEvidence" or "Conflict" or "Outdated" or "ModelMissing" => "warning",
            "Fail" or "Error" or "Incorrect" or "Unsupported" or "Removed" or "OcrFailed" or "ImageBased" or "Deactivated" or "Failure" or "Failed" or "Restricted" or "NotConfigured" or "Unavailable" or "Unreachable" => "danger",
            "OcrCompleted" or "Public" or "Administrator" or "Manage" or "Pending" or "Processing" or "Running" or "ClarificationNeeded" or "Test" => "info",
            _ => "neutral"
        };
        string text = label ?? Label(value);
        return new HtmlString($"<span class=\"badge badge-{tone}\">{HtmlEncoder.Default.Encode(text)}</span>");
    }

    /// <summary>Human-readable label for a status or enum value (shared by badges and filter options).</summary>
    public static string Label(string? value) => value switch
    {
        "PendingActivation" => "Pending activation",
        "PartiallyCorrect" => "Partially correct",
        "NotScanned" => "Not scanned",
        "InApp" => "In the portal",
        "NotConfigured" => "Not configured",
        "RequiresOcr" => "Requires OCR",
        "RecognizingText" => "Recognizing text (OCR)",
        "Full" => "Fully searchable",
        "Partial" => "Partially searchable",
        "ImageBased" => "Mostly images — needs OCR",
        "NotScheduled" => "Not scheduled",
        "NotIndexed" => "Not indexed",
        "NotProcessed" => "Not processed",
        "InsufficientEvidence" => "Insufficient evidence",
        "ClarificationNeeded" => "Clarification needed",
        "ModelMissing" => "Model not installed",
        "Test" => "Test provider",
        "TableRow" => "Table row",
        "ListItem" => "List item",
        "AnswerGeneration" => "Answer generation",
        "AnswerCorrection" => "Answer correction",
        "QueryUnderstanding" => "Query understanding",
        "ChangeSummary" => "Change summary",
        "ConnectionTest" => "Connection test",
        "InsufficientBalance" => "Insufficient balance",
        "BudgetExhausted" => "Spending limit reached",
        "RateLimited" => "Rate limited",
        null or "" => "—",
        _ => value
    };

    public static string Utc(this IHtmlHelper _, DateTimeOffset? value) =>
        value is null ? "—" : value.Value.UtcDateTime.ToString("d MMM yyyy, HH:mm 'UTC'", CultureInfo.GetCultureInfo("en-GB"));

    public static string UtcDate(this IHtmlHelper _, DateTimeOffset? value) =>
        value is null ? "—" : value.Value.UtcDateTime.ToString("d MMM yyyy", CultureInfo.GetCultureInfo("en-GB"));

    public static string FileSize(this IHtmlHelper _, long? bytes) => bytes switch
    {
        null => "—",
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB"
    };

    public static string Initials(string? name)
    {
        string[] parts = (name ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => "?",
            1 => parts[0][..1].ToUpperInvariant(),
            _ => (parts[0][..1] + parts[^1][..1]).ToUpperInvariant()
        };
    }

    public static bool IsAdministrator(this ClaimsPrincipal user) => user.IsInRole(Security.WebRoles.Administrator);

    /// <summary>Copies API field errors onto the matching form fields; the title becomes a summary error.</summary>
    public static void AddApiProblem(this ModelStateDictionary modelState, ApiProblem problem, string? prefix = null)
    {
        bool mapped = false;
        foreach (var (field, messages) in problem.Errors)
        {
            string key = field.StartsWith('$') ? string.Empty : (prefix is null ? field : $"{prefix}.{field}");
            foreach (string message in messages)
            {
                modelState.AddModelError(key, message);
                mapped |= key.Length > 0;
            }
        }

        if (!mapped || problem.Errors.Count == 0)
        {
            modelState.AddModelError(string.Empty, problem.Title);
        }
    }
}
