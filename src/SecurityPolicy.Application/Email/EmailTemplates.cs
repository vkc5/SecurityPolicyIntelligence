using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Common;

namespace SecurityPolicy.Application.Email;

/// <summary>Builds absolute HTTPS links to MVC pages from configuration, never from request headers.</summary>
public sealed class AppLinks(IOptions<ApplicationOptions> options)
{
    private Uri BaseUri => new(options.Value.PublicBaseUrl, UriKind.Absolute);

    public string Login() => new Uri(BaseUri, "/Account/Login").ToString();

    public string AcceptInvitation(Guid userId, string token) => Build("/Account/AcceptInvitation", userId, token);

    public string ResetPassword(Guid userId, string token) => Build("/Account/ResetPassword", userId, token);

    public string ConfirmEmail(Guid userId, string token) => Build("/Account/ConfirmEmail", userId, token);

    private string Build(string path, Guid userId, string token) =>
        new Uri(BaseUri, $"{path}?userId={userId:D}&token={Uri.EscapeDataString(token)}").ToString();
}

/// <summary>
/// Branded transactional email templates. All dynamic values are HTML-encoded. Layout uses
/// table markup and inline styles because email clients ignore external CSS.
/// </summary>
public sealed class EmailTemplates(IOptions<ApplicationOptions> options, AppLinks links)
{
    private const string Brand = "#C00020";
    private const string Ink = "#0F1419";
    private const string Muted = "#5B626D";

    private string SystemName => options.Value.SystemName;
    private string Support => options.Value.SupportContact;

    public EmailMessage Invitation(string email, string firstName, string link, DateTimeOffset expiresAtUtc) =>
        Compose(email, firstName, "invitation",
            $"You're invited to {SystemName}",
            heading: "Activate your account",
            paragraphs:
            [
                $"Hello {firstName},",
                $"An administrator has created a VirtuThinko {SystemName} account for you. Use the button below to set your password and activate your account.",
                $"This invitation expires on {FormatUtc(expiresAtUtc)}. If it expires, ask your administrator to send a new invitation."
            ],
            actionText: "Set password and activate",
            actionUrl: link,
            footnote: $"Didn't expect this email? You can ignore it and the account will stay inactive. For help, contact {Support}.");

    public EmailMessage EmailVerification(string email, string firstName, string link, DateTimeOffset expiresAtUtc) =>
        Compose(email, firstName, "email-verification",
            $"Verify your email address for {SystemName}",
            heading: "Verify your email address",
            paragraphs:
            [
                $"Hello {firstName},",
                "Please confirm that this email address belongs to you.",
                $"This link expires on {FormatUtc(expiresAtUtc)}."
            ],
            actionText: "Verify email address",
            actionUrl: link,
            footnote: $"If you did not request this, you can ignore this email. For help, contact {Support}.");

    public EmailMessage PasswordReset(string email, string firstName, string link, DateTimeOffset expiresAtUtc) =>
        Compose(email, firstName, "password-reset",
            $"Reset your {SystemName} password",
            heading: "Reset your password",
            paragraphs:
            [
                $"Hello {firstName},",
                "We received a request to reset the password for your account. Use the button below to choose a new password.",
                $"This link can be used once and expires on {FormatUtc(expiresAtUtc)}. Resetting your password signs you out of every session."
            ],
            actionText: "Choose a new password",
            actionUrl: link,
            footnote: $"If you did not request a reset, ignore this email: your password will not change. If you are concerned, contact {Support}.");

    public EmailMessage PasswordChanged(string email, string firstName, DateTimeOffset changedAtUtc) =>
        Compose(email, firstName, "password-changed",
            $"Your {SystemName} password was changed",
            heading: "Your password was changed",
            paragraphs:
            [
                $"Hello {firstName},",
                $"The password for your account was changed on {FormatUtc(changedAtUtc)}. All previous sessions have been signed out.",
                $"If you did not make this change, contact {Support} immediately."
            ],
            actionText: "Sign in",
            actionUrl: links.Login(),
            footnote: "This is an automated security notification.");

    /// <summary>
    /// Phase 5 notification email. Contains only a fixed description of the event — never document titles, text or
    /// identifiers, codes or keys — and a link to sign in, where access is checked again.
    /// </summary>
    public EmailMessage Notice(string email, string firstName, string category, string subject, string heading, string message) =>
        Compose(email, firstName, "notification-" + category, subject, heading,
            [$"Hello {firstName},", message, "Sign in to see the details. Only content you are allowed to read is shown."],
            actionText: "Sign in", actionUrl: links.Login(),
            footnote: "You can change which notifications you receive by email under My profile > Notifications.");

    public EmailMessage AccountStatusChanged(string email, string firstName, bool activated, DateTimeOffset changedAtUtc) =>
        Compose(email, firstName, activated ? "account-activated" : "account-deactivated",
            activated ? $"Your {SystemName} account has been reactivated" : $"Your {SystemName} account has been deactivated",
            heading: activated ? "Your account is active again" : "Your account has been deactivated",
            paragraphs: activated
                ? [$"Hello {firstName},", $"An administrator reactivated your account on {FormatUtc(changedAtUtc)}. You can sign in with your existing password."]
                : [$"Hello {firstName},", $"An administrator deactivated your account on {FormatUtc(changedAtUtc)}. You have been signed out and can no longer access the system.", $"If you believe this is a mistake, contact {Support}."],
            actionText: activated ? "Sign in" : null,
            actionUrl: activated ? links.Login() : null,
            footnote: "This is an automated security notification.");

    public EmailMessage DiagnosticTest(string email, string requestedBy, DateTimeOffset sentAtUtc) =>
        Compose(email, "administrator", "diagnostic-test",
            $"{SystemName} email diagnostic test",
            heading: "Email delivery test",
            paragraphs:
            [
                "This message was sent from the administrator email diagnostics page to confirm that Gmail SMTP delivery works.",
                $"Requested by {requestedBy} on {FormatUtc(sentAtUtc)}.",
                "If you received it, delivery to this mailbox is confirmed. No action is required."
            ],
            actionText: null,
            actionUrl: null,
            footnote: "This is an automated test message.");

    private EmailMessage Compose(string email, string name, string category, string subject, string heading,
        IReadOnlyList<string> paragraphs, string? actionText, string? actionUrl, string footnote)
    {
        if (actionUrl is not null && !actionUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Email links must use HTTPS.");
        }

        var html = new StringBuilder();
        html.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">")
            .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">")
            .Append("<title>").Append(Encode(subject)).Append("</title></head>")
            .Append("<body style=\"margin:0;padding:0;background:#F5F6F8;font-family:'Segoe UI',Inter,Arial,sans-serif;color:").Append(Ink).Append(";\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#F5F6F8;padding:24px 12px;\"><tr><td align=\"center\">")
            .Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:560px;background:#FFFFFF;border:1px solid #E3E5E9;border-radius:16px;overflow:hidden;\">")
            .Append("<tr><td style=\"background:").Append(Ink).Append(";padding:20px 28px;border-bottom:4px solid ").Append(Brand).Append(";\">")
            .Append("<span style=\"color:#FFFFFF;font-size:18px;font-weight:700;letter-spacing:.2px;\">Virtu<span style=\"color:#FF6B7E;\">Thinko</span></span>")
            .Append("<div style=\"color:#A9AFB7;font-size:12px;margin-top:2px;\">").Append(Encode(SystemName)).Append("</div></td></tr>")
            .Append("<tr><td style=\"padding:28px;\">")
            .Append("<h1 style=\"margin:0 0 16px;font-size:22px;line-height:1.3;color:").Append(Ink).Append(";\">").Append(Encode(heading)).Append("</h1>");
        foreach (string paragraph in paragraphs)
        {
            html.Append("<p style=\"margin:0 0 14px;font-size:15px;line-height:1.6;color:#2B313A;\">").Append(Encode(paragraph)).Append("</p>");
        }

        if (actionText is not null && actionUrl is not null)
        {
            html.Append("<table role=\"presentation\" cellpadding=\"0\" cellspacing=\"0\" style=\"margin:22px 0;\"><tr><td style=\"border-radius:999px;background:").Append(Brand).Append(";\">")
                .Append("<a href=\"").Append(Encode(actionUrl)).Append("\" style=\"display:inline-block;padding:12px 24px;font-size:15px;font-weight:600;color:#FFFFFF;text-decoration:none;border-radius:999px;\">")
                .Append(Encode(actionText)).Append("</a></td></tr></table>")
                .Append("<p style=\"margin:0 0 14px;font-size:13px;line-height:1.5;color:").Append(Muted).Append(";\">If the button does not work, copy this address into your browser:<br>")
                .Append("<span style=\"word-break:break-all;color:").Append(Ink).Append(";\">").Append(Encode(actionUrl)).Append("</span></p>");
        }

        html.Append("</td></tr><tr><td style=\"padding:18px 28px;background:#F5F6F8;border-top:1px solid #E3E5E9;font-size:12px;line-height:1.5;color:").Append(Muted).Append(";\">")
            .Append(Encode(footnote)).Append("<br>VirtuThinko W.L.L. · Please do not reply to this automated message.")
            .Append("</td></tr></table></td></tr></table></body></html>");

        var text = new StringBuilder();
        text.AppendLine(heading).AppendLine(new string('=', heading.Length)).AppendLine();
        foreach (string paragraph in paragraphs)
        {
            text.AppendLine(paragraph).AppendLine();
        }

        if (actionText is not null && actionUrl is not null)
        {
            text.AppendLine($"{actionText}:").AppendLine(actionUrl).AppendLine();
        }

        text.AppendLine(footnote).AppendLine().AppendLine($"VirtuThinko W.L.L. · {SystemName}");
        return new EmailMessage(email, name, subject, html.ToString(), text.ToString(), category);
    }

    private static string Encode(string value) => WebUtility.HtmlEncode(value);

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("dddd d MMMM yyyy 'at' HH:mm 'UTC'", CultureInfo.GetCultureInfo("en-GB"));
}
