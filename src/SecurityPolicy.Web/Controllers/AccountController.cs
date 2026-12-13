using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Web.ApiClients;
using SecurityPolicy.Web.Security;
using SecurityPolicy.Web.ViewModels;
using SecurityPolicy.Web.Views;

namespace SecurityPolicy.Web.Controllers;

/// <summary>
/// Public authentication pages. Emailed links carry a user id and token; on arrival they are moved into the
/// encrypted TempData cookie and the browser is redirected to a clean URL, so tokens do not remain in
/// browser history, request logs or Referer headers.
/// </summary>
[AllowAnonymous]
public sealed class AccountController(PortalApiClient api) : Controller
{
    private const string LinkUserKey = "link.userId";
    private const string LinkTokenKey = "link.token";
    private const string MfaChallengeKey = "mfa.challenge";
    private const string MfaReturnUrlKey = "mfa.returnUrl";

    [HttpGet]
    public IActionResult Login(string? returnUrl)
    {
        if (User.Identity?.IsAuthenticated == true)
        {
            return LocalRedirect(SafeRedirect.Resolve(Url, returnUrl));
        }

        return View(new LoginViewModel { ReturnUrl = returnUrl });
    }

    [HttpPost]
    [EnableRateLimiting("auth-forms")]
    public async Task<IActionResult> Login(LoginViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return View(model);
        }

        ApiResult<LoginStep> result = await api.LoginAsync(new LoginRequest(model.Email.Trim(), model.Password), cancellationToken);
        if (!result.Succeeded)
        {
            ModelState.AddModelError(string.Empty, result.Problem!.Status == StatusCodes.Status429TooManyRequests
                ? "Too many sign-in attempts. Wait a minute and try again."
                : result.Problem.Title);
            model.Password = string.Empty;
            return View(model);
        }

        if (result.Value!.Challenge is { } challenge)
        {
            // No session exists yet. The challenge token travels only in the encrypted TempData cookie.
            TempData[MfaChallengeKey] = challenge.ChallengeToken;
            TempData[MfaReturnUrlKey] = model.ReturnUrl;
            return RedirectToAction(nameof(LoginMfa));
        }

        return await SignInAsync(result.Value.Session!, model.ReturnUrl);
    }

    /// <summary>Second sign-in step for accounts with two-factor authentication.</summary>
    [HttpGet]
    public IActionResult LoginMfa()
    {
        if (TempData.Peek(MfaChallengeKey) is not string)
        {
            this.Info("Your sign-in expired. Sign in again.");
            return RedirectToAction(nameof(Login));
        }

        TempData.Keep();
        return View(new LoginMfaViewModel());
    }

    [HttpPost]
    [EnableRateLimiting("auth-forms")]
    public async Task<IActionResult> LoginMfa(LoginMfaViewModel model, CancellationToken cancellationToken)
    {
        if (TempData.Peek(MfaChallengeKey) is not string token)
        {
            this.Info("Your sign-in expired. Sign in again.");
            return RedirectToAction(nameof(Login));
        }

        TempData.Keep();
        if (!ModelState.IsValid)
        {
            model.Code = string.Empty;
            return View(model);
        }

        ApiResult<LoginResponse> result = await api.CompleteMfaLoginAsync(new MfaLoginRequest(token, model.Code.Trim()), cancellationToken);
        if (!result.Succeeded)
        {
            if (result.Problem!.Code == ErrorCodes.MfaChallengeExpired)
            {
                TempData.Remove(MfaChallengeKey);
                TempData.Remove(MfaReturnUrlKey);
                this.Info("Your sign-in expired or had too many wrong codes. Sign in again.");
                return RedirectToAction(nameof(Login));
            }

            ModelState.AddModelError(string.Empty, result.Problem.Status == StatusCodes.Status429TooManyRequests
                ? "Too many attempts. Wait a few minutes and try again."
                : result.Problem.Title);
            model.Code = string.Empty;
            return View(model);
        }

        string? returnUrl = TempData[MfaReturnUrlKey] as string;
        TempData.Remove(MfaChallengeKey);
        return await SignInAsync(result.Value!, returnUrl);
    }

    private async Task<IActionResult> SignInAsync(LoginResponse session, string? returnUrl)
    {
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
            PrincipalFactory.Create(session.User), PrincipalFactory.Properties(session.SessionToken, session.ExpiresAtUtc));
        return LocalRedirect(SafeRedirect.Resolve(Url, returnUrl));
    }

    [HttpPost]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        string? token = await HttpContext.GetTokenAsync(SessionTokens.ApiSession);
        if (!string.IsNullOrEmpty(token))
        {
            await api.LogoutAsync(token, cancellationToken);
        }

        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        this.Info("You have signed out.");
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public IActionResult ForgotPassword() => View(new ForgotPasswordViewModel());

    [HttpPost]
    [EnableRateLimiting("auth-forms")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid)
        {
            return View(model);
        }

        ApiResult<bool> result = await api.ForgotPasswordAsync(model.Email.Trim(), cancellationToken);
        if (!result.Succeeded && result.Problem!.Status == StatusCodes.Status429TooManyRequests)
        {
            ModelState.AddModelError(string.Empty, "Too many reset requests. Wait a few minutes and try again.");
            return View(model);
        }

        // The same response for every address prevents account enumeration.
        return View(new ForgotPasswordViewModel { Submitted = true });
    }

    [HttpGet]
    public async Task<IActionResult> ResetPassword(Guid? userId, string? token, CancellationToken cancellationToken)
    {
        if (userId is not null || token is not null)
        {
            return StashLinkAndRedirect(userId, token, nameof(ResetPassword));
        }

        var model = new ResetPasswordViewModel { Policy = await PolicyAsync(cancellationToken) };
        if (!TryReadLink(out Guid id, out string linkToken))
        {
            model.LinkError = "This password reset link is invalid or incomplete. Request a new link.";
            return View(model);
        }

        model.UserId = id;
        model.Token = linkToken;
        return View(model);
    }

    [HttpPost]
    [EnableRateLimiting("auth-forms")]
    public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model, CancellationToken cancellationToken)
    {
        model.Policy = await PolicyAsync(cancellationToken);
        if (!ModelState.IsValid)
        {
            return View(Clear(model));
        }

        ApiResult<bool> result = await api.ResetPasswordAsync(new ResetPasswordRequest(model.UserId, model.Token, model.NewPassword), cancellationToken);
        if (!result.Succeeded)
        {
            if (result.Problem!.Code == ErrorCodes.InvalidToken)
            {
                model.LinkError = result.Problem.Title;
            }
            else
            {
                ModelState.AddApiProblem(result.Problem);
            }

            return View(Clear(model));
        }

        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        this.Success("Your password has been reset and all sessions were signed out. Sign in with your new password.");
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public async Task<IActionResult> AcceptInvitation(Guid? userId, string? token, CancellationToken cancellationToken)
    {
        if (userId is not null || token is not null)
        {
            return StashLinkAndRedirect(userId, token, nameof(AcceptInvitation));
        }

        var model = new AcceptInvitationViewModel { Policy = await PolicyAsync(cancellationToken) };
        if (!TryReadLink(out Guid id, out string linkToken))
        {
            model.LinkError = "This invitation link is invalid or incomplete. Use the link from your most recent invitation email.";
            return View(model);
        }

        model.UserId = id;
        model.Token = linkToken;
        await LoadInvitationAsync(model, cancellationToken);
        return View(model);
    }

    [HttpPost]
    [EnableRateLimiting("auth-forms")]
    public async Task<IActionResult> AcceptInvitation(AcceptInvitationViewModel model, CancellationToken cancellationToken)
    {
        model.Policy = await PolicyAsync(cancellationToken);
        if (!ModelState.IsValid)
        {
            await LoadInvitationAsync(model, cancellationToken);
            return View(Clear(model));
        }

        ApiResult<bool> result = await api.AcceptInvitationAsync(new AcceptInvitationRequest(model.UserId, model.Token, model.NewPassword), cancellationToken);
        if (!result.Succeeded)
        {
            if (result.Problem!.Code is ErrorCodes.InvalidToken or ErrorCodes.InvitationUsed)
            {
                model.LinkError = result.Problem.Title;
                model.AlreadyUsed = result.Problem.Code == ErrorCodes.InvitationUsed;
            }
            else
            {
                ModelState.AddApiProblem(result.Problem);
                ModelState.Remove("Password");
                foreach (var error in result.Problem.Errors.Where(e => e.Key == "Password").SelectMany(e => e.Value))
                {
                    ModelState.AddModelError(nameof(model.NewPassword), error);
                }

                await LoadInvitationAsync(model, cancellationToken);
            }

            return View(Clear(model));
        }

        this.Success("Your account is active. Sign in with your email address and new password.");
        return RedirectToAction(nameof(Login));
    }

    [HttpGet]
    public IActionResult ConfirmEmail(Guid? userId, string? token)
    {
        if (userId is not null || token is not null)
        {
            return StashLinkAndRedirect(userId, token, nameof(ConfirmEmail));
        }

        if (!TryReadLink(out Guid id, out string linkToken))
        {
            return View(new ConfirmEmailViewModel { Succeeded = false, Message = "This verification link is invalid or incomplete." });
        }

        return View(new ConfirmEmailViewModel { UserId = id, Token = linkToken });
    }

    [HttpPost]
    [EnableRateLimiting("auth-forms")]
    public async Task<IActionResult> ConfirmEmail(ConfirmEmailViewModel model, CancellationToken cancellationToken)
    {
        ApiResult<bool> result = await api.ConfirmEmailAsync(new ConfirmEmailRequest(model.UserId, model.Token), cancellationToken);
        return View(new ConfirmEmailViewModel
        {
            Succeeded = result.Succeeded,
            Message = result.Succeeded
                ? "Your email address is verified."
                : "This verification link is invalid or has expired. Send a new verification email from My Profile."
        });
    }

    [HttpGet]
    public IActionResult AccessDenied() => View();

    private RedirectToActionResult StashLinkAndRedirect(Guid? userId, string? token, string action)
    {
        if (userId is { } id && !string.IsNullOrWhiteSpace(token) && token.Length <= 2048)
        {
            TempData[LinkUserKey] = id.ToString("D");
            TempData[LinkTokenKey] = token;
        }
        else
        {
            TempData.Remove(LinkUserKey);
            TempData.Remove(LinkTokenKey);
        }

        return RedirectToAction(action);
    }

    private bool TryReadLink(out Guid userId, out string token)
    {
        token = TempData[LinkTokenKey] as string ?? string.Empty;

        // The cookie TempData serializer turns GUID-shaped strings back into Guid values, so accept both.
        switch (TempData[LinkUserKey])
        {
            case Guid stored:
                userId = stored;
                break;
            case string text when Guid.TryParse(text, out Guid parsed):
                userId = parsed;
                break;
            default:
                userId = Guid.Empty;
                return false;
        }

        return userId != Guid.Empty && token.Length > 0;
    }

    private async Task LoadInvitationAsync(AcceptInvitationViewModel model, CancellationToken cancellationToken)
    {
        ApiResult<InvitationInfoResponse> info = await api.ValidateInvitationAsync(new TokenValidationRequest(model.UserId, model.Token), cancellationToken);
        if (info.Succeeded)
        {
            model.Email = info.Value!.Email;
            model.FirstName = info.Value.FirstName;
        }
        else
        {
            model.LinkError = info.Problem!.Title;
            model.AlreadyUsed = info.Problem.Code == ErrorCodes.InvitationUsed;
        }
    }

    private async Task<PasswordPolicyResponse?> PolicyAsync(CancellationToken cancellationToken)
    {
        ApiResult<PasswordPolicyResponse> policy = await api.GetPasswordPolicyAsync(cancellationToken);
        return policy.Succeeded ? policy.Value : null;
    }

    private static T Clear<T>(T model) where T : NewPasswordViewModel
    {
        model.NewPassword = string.Empty;
        model.ConfirmPassword = string.Empty;
        return model;
    }
}
