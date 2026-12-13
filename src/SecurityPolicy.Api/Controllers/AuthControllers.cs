using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using SecurityPolicy.Api.Extensions;
using SecurityPolicy.Application.Auth;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;

namespace SecurityPolicy.Api.Controllers;

/// <summary>Authentication, session, invitation, verification and password-reset endpoints.</summary>
[ApiController]
[Route("api/v1/auth")]
[Produces("application/json")]
public sealed class AuthController(IAuthService auth, IAccountService accounts) : ControllerBase
{
    /// <summary>
    /// Validates credentials and issues a server-side session token for the MVC host (200). For accounts with
    /// two-factor authentication it returns 202 with a short-lived challenge instead — no session exists yet.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Login)]
    [HttpPost("login")]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<MfaChallengeResponse>(StatusCodes.Status202Accepted)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> Login(LoginRequest request, CancellationToken cancellationToken)
    {
        var result = await auth.LoginAsync(request.Email, request.Password, cancellationToken);
        if (!result.Succeeded)
        {
            return this.Problem(result.Error!);
        }

        return result.Value.Challenge is { } challenge ? Accepted(challenge) : Ok(result.Value.Session);
    }

    /// <summary>Second step of a sign-in with two-factor authentication: authenticator code or recovery code.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Mfa)]
    [HttpPost("login/mfa")]
    [ProducesResponseType<LoginResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<LoginResponse>> LoginMfa(MfaLoginRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await auth.CompleteMfaLoginAsync(request, cancellationToken));

    /// <summary>Revokes the caller's current session.</summary>
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(CancellationToken cancellationToken)
    {
        await auth.LogoutAsync(this.RequiredUserId(), this.RequiredSessionId(), CancellationToken.None);
        return NoContent();
    }

    /// <summary>Returns the authenticated user and their current roles.</summary>
    [HttpGet("session")]
    [ProducesResponseType<CurrentUserResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<CurrentUserResponse>> Session(CancellationToken cancellationToken) =>
        this.ToActionResult(await auth.GetCurrentAsync(this.RequiredUserId(), this.RequiredSessionId(), cancellationToken));

    [AllowAnonymous]
    [HttpGet("password-policy")]
    public ActionResult<PasswordPolicyResponse> PasswordPolicy() => auth.GetPasswordPolicy();

    /// <summary>Always returns 202 so the response never reveals whether an account exists.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PasswordReset)]
    [HttpPost("forgot-password")]
    [ProducesResponseType(StatusCodes.Status202Accepted)]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest request, CancellationToken cancellationToken)
    {
        await accounts.RequestPasswordResetAsync(request.Email, cancellationToken);
        return Accepted();
    }

    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Tokens)]
    [HttpPost("reset-password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> ResetPassword(ResetPasswordRequest request, CancellationToken cancellationToken) =>
        this.ToNoContent(await accounts.ResetPasswordAsync(request.UserId, request.Token, request.NewPassword, cancellationToken));

    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Tokens)]
    [HttpPost("invitations/validate")]
    [ProducesResponseType<InvitationInfoResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<InvitationInfoResponse>> ValidateInvitation(TokenValidationRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await accounts.ValidateInvitationAsync(request.UserId, request.Token, cancellationToken));

    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Tokens)]
    [HttpPost("invitations/accept")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> AcceptInvitation(AcceptInvitationRequest request, CancellationToken cancellationToken) =>
        this.ToNoContent(await accounts.AcceptInvitationAsync(request.UserId, request.Token, request.Password, cancellationToken));

    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Tokens)]
    [HttpPost("confirm-email")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ConfirmEmail(ConfirmEmailRequest request, CancellationToken cancellationToken) =>
        this.ToNoContent(await accounts.ConfirmEmailAsync(request.UserId, request.Token, cancellationToken));
}

/// <summary>The caller's own account. Users can never address another account through these routes.</summary>
[ApiController]
[Route("api/v1/profile")]
[Produces("application/json")]
public sealed class ProfileController(IAccountService accounts) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<ProfileResponse>> Get(CancellationToken cancellationToken) =>
        this.ToActionResult(await accounts.GetProfileAsync(this.RequiredUserId(), cancellationToken));

    /// <summary>Only names are editable. Email is immutable (see documentation) and roles are administrator-managed.</summary>
    [HttpPut]
    public async Task<ActionResult<ProfileResponse>> Update(UpdateProfileRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await accounts.UpdateProfileAsync(this.RequiredUserId(), request.FirstName, request.LastName, cancellationToken));

    /// <summary>Changes the password, revokes every session and returns a fresh session token.</summary>
    [EnableRateLimiting(RateLimitPolicies.Tokens)]
    [HttpPost("change-password")]
    public async Task<ActionResult<ChangePasswordResponse>> ChangePassword(ChangePasswordRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await accounts.ChangePasswordAsync(this.RequiredUserId(), request.CurrentPassword, request.NewPassword, cancellationToken));

    [EnableRateLimiting(RateLimitPolicies.Tokens)]
    [HttpPost("email-verification")]
    public async Task<ActionResult<EmailDispatchResponse>> SendEmailVerification(CancellationToken cancellationToken) =>
        this.ToActionResult(await accounts.SendEmailVerificationAsync(this.RequiredUserId(), cancellationToken));
}

/// <summary>
/// Phase 5: the caller's own two-factor authentication. Secrets (the authenticator key while setting up, recovery codes
/// once) are returned only here, only to the account owner, and never logged. Changes need re-authentication.
/// </summary>
[ApiController]
[Route("api/v1/profile/mfa")]
[Produces("application/json")]
[EnableRateLimiting(RateLimitPolicies.Mfa)]
public sealed class MfaController(IMfaService mfa) : ControllerBase
{
    [HttpGet]
    [DisableRateLimiting]
    public async Task<ActionResult<MfaStatusResponse>> Status(CancellationToken cancellationToken) =>
        this.ToActionResult(await mfa.GetStatusAsync(this.RequiredUserId(), cancellationToken));

    /// <summary>Starts setup (password required); returns the key and otpauth URI for the authenticator app.</summary>
    [HttpPost("setup")]
    public async Task<ActionResult<MfaSetupResponse>> BeginSetup(MfaSetupRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await mfa.BeginSetupAsync(this.RequiredUserId(), request, cancellationToken));

    [HttpGet("setup")]
    public async Task<ActionResult<MfaSetupResponse>> PendingSetup(CancellationToken cancellationToken) =>
        this.ToActionResult(await mfa.GetPendingSetupAsync(this.RequiredUserId(), cancellationToken));

    /// <summary>Activates MFA after a valid code; returns the recovery codes once. Other sessions are signed out.</summary>
    [HttpPost("setup/confirm")]
    public async Task<ActionResult<MfaRecoveryCodesResponse>> ConfirmSetup(MfaConfirmRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await mfa.ConfirmSetupAsync(this.RequiredUserId(), this.RequiredSessionId(), request, cancellationToken));

    [HttpPost("disable")]
    public async Task<IActionResult> Disable(MfaVerifyRequest request, CancellationToken cancellationToken) =>
        this.ToNoContent(await mfa.DisableAsync(this.RequiredUserId(), this.RequiredSessionId(), request, cancellationToken));

    [HttpPost("recovery-codes")]
    public async Task<ActionResult<MfaRecoveryCodesResponse>> RegenerateRecoveryCodes(MfaVerifyRequest request, CancellationToken cancellationToken) =>
        this.ToActionResult(await mfa.RegenerateRecoveryCodesAsync(this.RequiredUserId(), request, cancellationToken));
}

public static class RateLimitPolicies
{
    public const string Login = "login";
    public const string PasswordReset = "password-reset";
    public const string Tokens = "account-tokens";
    public const string Assistant = "ai-assistant";

    // Phase 5
    public const string Mfa = "mfa";
    public const string Search = "search";
    public const string Operations = "document-operations";
    public const string Evaluation = "evaluation";
}
