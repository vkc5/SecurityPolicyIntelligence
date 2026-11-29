using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;

namespace SecurityPolicy.Web.ApiClients;

/// <summary>A safe, displayable API failure (ProblemDetails title, code and field errors).</summary>
public sealed record ApiProblem(int Status, string Title, string? Code, IReadOnlyDictionary<string, string[]> Errors)
{
    public static ApiProblem Generic(int status) =>
        new(status, "The request could not be completed. Please try again.", null, new Dictionary<string, string[]>());
}

public sealed class ApiResult<T>
{
    private ApiResult(T? value, ApiProblem? problem)
    {
        Value = value;
        Problem = problem;
    }

    public T? Value { get; }
    public ApiProblem? Problem { get; }
    public bool Succeeded => Problem is null;

    public static ApiResult<T> Success(T value) => new(value, null);
    public static ApiResult<T> Failure(ApiProblem problem) => new(default, problem);
}

/// <summary>The API rejected the browser session's server-side token (expired, revoked or account disabled).</summary>
public sealed class ApiSessionExpiredException() : Exception("The API session is no longer valid.");

/// <summary>The API could not be reached, timed out or failed unexpectedly.</summary>
public sealed class ApiUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public static class SessionTokens
{
    /// <summary>Name of the API session token held in the server-side authentication ticket.</summary>
    public const string ApiSession = "api_session";
}

/// <summary>
/// Attaches the caller's API session token. The token lives only in the server-side ticket store;
/// the browser cookie carries an opaque reference to that ticket.
/// </summary>
public sealed class ApiSessionTokenHandler(IHttpContextAccessor accessor) : DelegatingHandler
{
    public const string AnonymousOption = "spi-anonymous";
    public const string ExplicitTokenOption = "spi-token";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        HttpContext? context = accessor.HttpContext;
        bool anonymous = request.Options.TryGetValue(new HttpRequestOptionsKey<bool>(AnonymousOption), out bool isAnonymous) && isAnonymous;
        string? token = request.Options.TryGetValue(new HttpRequestOptionsKey<string>(ExplicitTokenOption), out string? explicitToken)
            ? explicitToken
            : null;

        if (!anonymous && token is null && context?.User.Identity?.IsAuthenticated == true)
        {
            token = await context.GetTokenAsync(SessionTokens.ApiSession);
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        // The API trusts X-Forwarded-For only from configured proxies (loopback in development).
        if (context?.Connection.RemoteIpAddress is { } remote)
        {
            request.Headers.Remove("X-Forwarded-For");
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", remote.ToString());
        }

        HttpResponseMessage response = await base.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.Unauthorized && token is not null)
        {
            response.Dispose();
            throw new ApiSessionExpiredException();
        }

        return response;
    }
}

internal static class ProblemReader
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<ApiProblem> ReadAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        int status = (int)response.StatusCode;
        try
        {
            if (response.Content.Headers.ContentType?.MediaType is not ("application/problem+json" or "application/json"))
            {
                return ApiProblem.Generic(status);
            }

            using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            JsonElement root = document.RootElement;
            string title = root.TryGetProperty("title", out JsonElement t) && t.ValueKind == JsonValueKind.String
                ? t.GetString()! : ApiProblem.Generic(status).Title;
            string? code = root.TryGetProperty("code", out JsonElement c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("errors", out JsonElement e) && e.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in e.EnumerateObject())
                {
                    errors[property.Name] = property.Value.ValueKind == JsonValueKind.Array
                        ? property.Value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToArray()
                        : [];
                }
            }

            // Model-binding errors from ASP.NET Core use a generic title; surface the field messages instead.
            if (errors.Count > 0 && title.StartsWith("One or more validation errors", StringComparison.Ordinal))
            {
                title = "Please correct the highlighted fields.";
            }

            return new ApiProblem(status, title, code, errors);
        }
        catch (JsonException)
        {
            return ApiProblem.Generic(status);
        }
    }
}
