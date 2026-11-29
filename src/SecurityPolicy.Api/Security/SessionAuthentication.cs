using System.Diagnostics;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Api.Security;

public static class ApiClaimTypes
{
    public const string SessionId = "sid";
}

public static class Policies
{
    public const string Administrator = "Administrator";
}

/// <summary>
/// Authenticates "Authorization: Bearer &lt;session token&gt;" against the server-side session store on every
/// request. No identity is ever taken from other headers. Roles are re-read from the database each time.
/// </summary>
public sealed class SessionTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ISessionService sessions) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "SessionToken";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string? header = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        ValidatedSession? validated = await sessions.ValidateAsync(header["Bearer ".Length..].Trim(), Context.RequestAborted);
        if (validated is null)
        {
            return AuthenticateResult.Fail("The session is invalid, expired or revoked.");
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, validated.User.Id.ToString()),
            new(ClaimTypes.Email, validated.User.Email ?? string.Empty),
            new(ClaimTypes.Name, validated.User.FullName),
            new(ApiClaimTypes.SessionId, validated.Session.Id.ToString())
        };
        claims.AddRange(validated.Roles.Select(role => new Claim(ClaimTypes.Role, role)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer";
        return WriteProblem(StatusCodes.Status401Unauthorized, "Authentication is required.", "unauthenticated");
    }

    protected override Task HandleForbiddenAsync(AuthenticationProperties properties) =>
        WriteProblem(StatusCodes.Status403Forbidden, "You do not have permission to perform this action.", "forbidden");

    private Task WriteProblem(int status, string title, string code)
    {
        Response.StatusCode = status;
        return Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = status,
            Title = title,
            Extensions = { ["code"] = code, ["traceId"] = Activity.Current?.Id ?? Context.TraceIdentifier }
        }, options: null, contentType: "application/problem+json", Context.RequestAborted);
    }
}

/// <summary>
/// Deny by default: every controller defined in the API assembly requires an authenticated session unless it
/// explicitly opts out with [AllowAnonymous]. Health checks are minimal endpoints mapped separately.
/// </summary>
public sealed class RequireAuthenticatedSessionConvention : IControllerModelConvention
{
    public void Apply(ControllerModel controller)
    {
        if (controller.ControllerType.Assembly != typeof(RequireAuthenticatedSessionConvention).Assembly)
        {
            return;
        }

        controller.Filters.Add(new AuthorizeFilter(new AuthorizationPolicyBuilder(SessionTokenAuthenticationHandler.SchemeName)
            .RequireAuthenticatedUser().Build()));
    }
}

internal sealed class HttpCurrentUser(IHttpContextAccessor accessor) : ICurrentUser, IRequestContext
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User is { Identity.IsAuthenticated: true } user ? user : null;

    public Guid? UserId => Guid.TryParse(Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out Guid id) ? id : null;
    public string? Email => Principal?.FindFirstValue(ClaimTypes.Email);
    public Guid? SessionId => Guid.TryParse(Principal?.FindFirstValue(ApiClaimTypes.SessionId), out Guid id) ? id : null;
    public IReadOnlyList<string> Roles => Principal?.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList() ?? [];
    public bool IsAdministrator => Principal?.IsInRole(SystemRoles.Administrator) == true;

    public string? IpAddress => accessor.HttpContext?.Connection.RemoteIpAddress?.ToString();
    public string? TraceId => Activity.Current?.Id ?? accessor.HttpContext?.TraceIdentifier;
}
