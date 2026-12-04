using System.ComponentModel.DataAnnotations;

namespace SecurityPolicy.Web.ApiClients;

public sealed class ApiOptions
{
    public const string SectionName = "Api";
    public string BaseUrl { get; set; } = string.Empty;

    [Range(1, 30)]
    public int TimeoutSeconds { get; set; } = 5;

    /// <summary>Uploads, SMTP-backed operations and diagnostics can legitimately take longer.</summary>
    [Range(10, 300)]
    public int LongOperationTimeoutSeconds { get; set; } = 90;

    /// <summary>AI assistant questions: queueing for the local GPU, retrieval, generation and one bounded correction.</summary>
    [Range(30, 900)]
    public int AssistantTimeoutSeconds { get; set; } = 420;

    public static bool IsValidBaseUrl(ApiOptions options) =>
        Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) &&
        string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) &&
        uri.AbsolutePath == "/";
}
