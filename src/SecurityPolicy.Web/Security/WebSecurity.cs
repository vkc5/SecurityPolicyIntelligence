using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Caching.Memory;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Web.ApiClients;

namespace SecurityPolicy.Web.Security;

public static class WebRoles
{
    public const string Administrator = "Administrator";
    public const string Employee = "Employee";
}

/// <summary>
/// Keeps authentication tickets (including the API session token) in server memory. The browser cookie holds
/// only a random reference, so the token is never sent to or stored by the browser. Restarting MVC signs
/// users out; a distributed cache would be required for multiple MVC instances.
/// </summary>
public sealed class MemoryTicketStore(IMemoryCache cache) : ITicketStore
{
    private const string Prefix = "spi-ticket:";

    public Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        string key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Put(key, ticket);
        return Task.FromResult(key);
    }

    public Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        Put(key, ticket);
        return Task.CompletedTask;
    }

    public Task<AuthenticationTicket?> RetrieveAsync(string key) =>
        Task.FromResult(cache.TryGetValue(Prefix + key, out AuthenticationTicket? ticket) ? ticket : null);

    public Task RemoveAsync(string key)
    {
        cache.Remove(Prefix + key);
        return Task.CompletedTask;
    }

    private void Put(string key, AuthenticationTicket ticket)
    {
        DateTimeOffset expires = ticket.Properties.ExpiresUtc ?? DateTimeOffset.UtcNow.AddHours(8);
        cache.Set(Prefix + key, ticket, new MemoryCacheEntryOptions { AbsoluteExpiration = expires, Size = 1 });
    }
}

public static class PrincipalFactory
{
    public static ClaimsPrincipal Create(CurrentUserResponse user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Email, user.Email),
            new(ClaimTypes.Name, user.FullName),
            new(ClaimTypes.GivenName, user.FirstName),
            new("email_confirmed", user.EmailConfirmed ? "true" : "false")
        };
        claims.AddRange(user.Roles.Select(role => new Claim(ClaimTypes.Role, role)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme,
            ClaimTypes.Name, ClaimTypes.Role));
    }

    public static AuthenticationProperties Properties(string token, DateTimeOffset apiExpiresUtc)
    {
        // Non-persistent cookie with a sliding idle timeout. The absolute lifetime is enforced by the API session,
        // which this host re-validates at least every minute (a 401 signs the browser out).
        var properties = new AuthenticationProperties { IsPersistent = false, AllowRefresh = true };
        properties.Items["spi.apiExpiresUtc"] = apiExpiresUtc.ToString("O", CultureInfo.InvariantCulture);
        properties.StoreTokens([new AuthenticationToken { Name = SessionTokens.ApiSession, Value = token }]);
        properties.Items[CookieValidation.ValidatedAtKey] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        return properties;
    }
}

/// <summary>
/// Periodically re-validates the browser session against the API so revocation, deactivation, password and role
/// changes end the MVC session too, and the navigation reflects current roles. API calls are authorized
/// independently on every request regardless of this interval.
/// </summary>
public static class CookieValidation
{
    public const string ValidatedAtKey = "spi.validatedAt";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        string? token = context.Properties.GetTokenValue(SessionTokens.ApiSession);
        if (string.IsNullOrEmpty(token))
        {
            await Reject(context);
            return;
        }

        if (context.Properties.Items.TryGetValue(ValidatedAtKey, out string? last) &&
            DateTimeOffset.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset validated) &&
            DateTimeOffset.UtcNow - validated < Interval)
        {
            return;
        }

        var api = context.HttpContext.RequestServices.GetRequiredService<PortalApiClient>();
        try
        {
            ApiResult<CurrentUserResponse> session = await api.GetSessionAsync(token, context.HttpContext.RequestAborted);
            if (!session.Succeeded)
            {
                await Reject(context);
                return;
            }

            context.ReplacePrincipal(PrincipalFactory.Create(session.Value!));
            context.Properties.Items[ValidatedAtKey] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            context.ShouldRenew = true;
        }
        catch (ApiSessionExpiredException)
        {
            await Reject(context);
        }
        catch (ApiUnavailableException)
        {
            // Keep the browser session during a transient outage; every API call still requires a valid session.
        }
    }

    private static async Task Reject(CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }
}

/// <summary>Turns cross-cutting API failures into a sign-out (expired session) or a friendly 503 page.</summary>
public sealed class ApiFailureFilter(ITempDataDictionaryFactory tempData) : IAsyncExceptionFilter
{
    public async Task OnExceptionAsync(ExceptionContext context)
    {
        if (context.Exception is ApiSessionExpiredException)
        {
            await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            tempData.GetTempData(context.HttpContext)[Flash.InfoKey] = "Your session has ended. Please sign in again.";
            string returnUrl = context.HttpContext.Request.Method == HttpMethods.Get
                ? context.HttpContext.Request.Path + context.HttpContext.Request.QueryString
                : "/";
            context.Result = new RedirectToActionResult("Login", "Account", new { area = "", returnUrl });
            context.ExceptionHandled = true;
        }
        else if (context.Exception is ApiUnavailableException unavailable)
        {
            context.Result = new ViewResult
            {
                ViewName = "~/Views/Shared/ServiceUnavailable.cshtml",
                StatusCode = StatusCodes.Status503ServiceUnavailable,
                ViewData = new ViewDataDictionary(new Microsoft.AspNetCore.Mvc.ModelBinding.EmptyModelMetadataProvider(), context.ModelState)
                {
                    ["Message"] = unavailable.Message
                }
            };
            context.ExceptionHandled = true;
        }
    }
}

public static class Flash
{
    public const string SuccessKey = "Flash.Success";
    public const string ErrorKey = "Flash.Error";
    public const string InfoKey = "Flash.Info";
    public const string WarningKey = "Flash.Warning";

    public static void Success(this Controller controller, string message) => controller.TempData[SuccessKey] = message;
    public static void Error(this Controller controller, string message) => controller.TempData[ErrorKey] = message;
    public static void Info(this Controller controller, string message) => controller.TempData[InfoKey] = message;
    public static void Warning(this Controller controller, string message) => controller.TempData[WarningKey] = message;

    /// <summary>Reports an email outcome honestly: SMTP acceptance is not confirmed delivery.</summary>
    public static void EmailOutcome(this Controller controller, Contracts.Common.EmailDispatchResponse dispatch, string context)
    {
        if (dispatch.Accepted)
        {
            controller.Success($"{context} {dispatch.Message}");
        }
        else
        {
            controller.Warning($"{context} The email was NOT sent: {dispatch.Message}");
        }
    }
}

public static class SafeRedirect
{
    /// <summary>Accepts only application-relative paths; everything else falls back to the dashboard.</summary>
    public static string Resolve(IUrlHelper url, string? returnUrl) =>
        !string.IsNullOrEmpty(returnUrl) && url.IsLocalUrl(returnUrl) && !returnUrl.StartsWith("/Account/Log", StringComparison.OrdinalIgnoreCase)
            ? returnUrl
            : "/Dashboard";
}
