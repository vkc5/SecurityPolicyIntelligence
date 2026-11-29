using System.ComponentModel.DataAnnotations;

namespace SecurityPolicy.Application.Common;

public sealed class ApplicationOptions
{
    public const string SectionName = "App";

    /// <summary>
    /// Public HTTPS origin of the MVC site, used to build links in emails
    /// (e.g. https://localhost:7001 in development). Never hard-coded.
    /// </summary>
    public string PublicBaseUrl { get; set; } = string.Empty;

    public string SystemName { get; set; } = "Security Policy Intelligence";

    [StringLength(200)]
    public string SupportContact { get; set; } = "your system administrator";

    public static bool IsValidPublicBaseUrl(ApplicationOptions options) =>
        Uri.TryCreate(options.PublicBaseUrl, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) && uri.AbsolutePath == "/";
}

public sealed class SessionOptions
{
    public const string SectionName = "Sessions";

    [Range(1, 24)]
    public int AbsoluteLifetimeHours { get; set; } = 8;

    [Range(5, 240)]
    public int IdleTimeoutMinutes { get; set; } = 30;
}

public sealed class AccountTokenOptions
{
    public const string SectionName = "AccountTokens";
    public const string InvitationProvider = "Invitation";
    public const string InvitationPurpose = "AccountInvitation";

    [Range(1, 168)]
    public int InvitationLifetimeHours { get; set; } = 72;

    /// <summary>Lifetime of password-reset and email-verification tokens.</summary>
    [Range(1, 24)]
    public int DefaultLifetimeHours { get; set; } = 2;
}

public sealed class DocumentOptions
{
    public const string SectionName = "Documents";
    public const long DefaultMaxUploadBytes = 10 * 1024 * 1024;

    [Range(1024, 100L * 1024 * 1024)]
    public long MaxUploadBytes { get; set; } = DefaultMaxUploadBytes;
}
