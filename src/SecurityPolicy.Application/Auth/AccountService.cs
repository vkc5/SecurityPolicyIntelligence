using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Application.Audit;
using SecurityPolicy.Application.Common;
using SecurityPolicy.Application.Email;
using SecurityPolicy.Contracts.Auth;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Application.Auth;

public interface IAccountService
{
    Task<Result<InvitationInfoResponse>> ValidateInvitationAsync(Guid userId, string token, CancellationToken cancellationToken);
    Task<Result> AcceptInvitationAsync(Guid userId, string token, string password, CancellationToken cancellationToken);
    Task RequestPasswordResetAsync(string email, CancellationToken cancellationToken);
    Task<Result> ResetPasswordAsync(Guid userId, string token, string newPassword, CancellationToken cancellationToken);
    Task<Result> ConfirmEmailAsync(Guid userId, string token, CancellationToken cancellationToken);
    Task<Result<EmailDispatchResponse>> SendEmailVerificationAsync(Guid userId, CancellationToken cancellationToken);
    Task<Result<ChangePasswordResponse>> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword, CancellationToken cancellationToken);
    Task<Result<ProfileResponse>> GetProfileAsync(Guid userId, CancellationToken cancellationToken);
    Task<Result<ProfileResponse>> UpdateProfileAsync(Guid userId, string firstName, string lastName, CancellationToken cancellationToken);
}

internal sealed class AccountService(
    UserManager<ApplicationUser> users,
    IApplicationDbContext db,
    ISessionService sessions,
    IAuditService audit,
    IEmailSender emailSender,
    IEmailQueue emailQueue,
    EmailTemplates templates,
    AppLinks links,
    IOptions<AccountTokenOptions> tokenOptions,
    TimeProvider clock,
    Notifications.INotificationPublisher notifications) : IAccountService
{
    private const string InvalidLink = "This link is invalid or has already been used. Request a new one and try again.";

    public async Task<Result<InvitationInfoResponse>> ValidateInvitationAsync(Guid userId, string token, CancellationToken cancellationToken)
    {
        Result<ApplicationUser> checkedUser = await CheckInvitationAsync(userId, token);
        if (!checkedUser.Succeeded)
        {
            return checkedUser.Error!;
        }

        ApplicationUser user = checkedUser.Value;
        return new InvitationInfoResponse(user.Email ?? string.Empty, user.FirstName, user.LastName);
    }

    public async Task<Result> AcceptInvitationAsync(Guid userId, string token, string password, CancellationToken cancellationToken)
    {
        Result<ApplicationUser> checkedUser = await CheckInvitationAsync(userId, token);
        if (!checkedUser.Succeeded)
        {
            await audit.RecordAsync(AuditActions.InvitationAccepted, AuditOutcome.Failure, "User", userId.ToString(),
                new Dictionary<string, string?> { ["reason"] = checkedUser.Error!.Code }, new AuditActor(userId, null), cancellationToken);
            return checkedUser.Error!;
        }

        ApplicationUser user = checkedUser.Value;
        IdentityResult policy = await IdentityHelpers.ValidatePasswordAsync(users, user, password);
        if (!policy.Succeeded)
        {
            return IdentityHelpers.ToValidationError(policy, "Password");
        }

        // AddPassword rotates the security stamp, so the invitation token cannot be replayed.
        // Possession of the emailed link proves control of the mailbox, so the address is confirmed.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        IdentityResult added = await users.AddPasswordAsync(user, password);
        if (!added.Succeeded)
        {
            return IdentityHelpers.ToValidationError(added, "Password");
        }

        user.EmailConfirmed = true;
        user.Activate(clock.GetUtcNow());
        IdentityResult updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            return IdentityHelpers.ToValidationError(updated, "Password");
        }

        await transaction.CommitAsync(cancellationToken);
        await audit.RecordAsync(AuditActions.InvitationAccepted, AuditOutcome.Success, "User", user.Id.ToString(),
            null, new AuditActor(user.Id, user.Email), cancellationToken);
        await audit.RecordAsync(AuditActions.UserActivated, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["via"] = "invitation" }, new AuditActor(user.Id, user.Email), cancellationToken);
        return Result.Success();
    }

    public async Task RequestPasswordResetAsync(string email, CancellationToken cancellationToken)
    {
        string trimmed = (email ?? string.Empty).Trim();
        ApplicationUser? user = trimmed.Length == 0 ? null : await users.FindByEmailAsync(trimmed);
        if (user is null || user.Status != AccountStatus.Active)
        {
            await audit.RecordAsync(AuditActions.PasswordResetRequested, AuditOutcome.Failure, "User", user?.Id.ToString(),
                new Dictionary<string, string?> { ["reason"] = user is null ? "unknown_account" : "account_not_active" },
                new AuditActor(user?.Id, trimmed.Length > 256 ? trimmed[..256] : trimmed), cancellationToken);
            return;
        }

        string token = await users.GeneratePasswordResetTokenAsync(user);
        EmailMessage message = templates.PasswordReset(user.Email!, user.FirstName, links.ResetPassword(user.Id, token),
            clock.GetUtcNow().AddHours(tokenOptions.Value.DefaultLifetimeHours));
        // Queued: the response time must not reveal whether an email was sent.
        bool queued = emailQueue.TryEnqueue(message);
        await audit.RecordAsync(AuditActions.PasswordResetRequested, queued ? AuditOutcome.Success : AuditOutcome.Failure,
            "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["initiatedBy"] = "self", ["email"] = queued ? "queued" : "queue_full" },
            new AuditActor(user.Id, user.Email), cancellationToken);
    }

    public async Task<Result> ResetPasswordAsync(Guid userId, string token, string newPassword, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.Status != AccountStatus.Active || string.IsNullOrWhiteSpace(token))
        {
            await RecordResetFailure(userId, "invalid_account_or_token", cancellationToken);
            return InvalidToken();
        }

        if (!await users.VerifyUserTokenAsync(user, users.Options.Tokens.PasswordResetTokenProvider,
                UserManager<ApplicationUser>.ResetPasswordTokenPurpose, token))
        {
            await RecordResetFailure(userId, "invalid_or_expired_token", cancellationToken);
            return InvalidToken();
        }

        IdentityResult policy = await IdentityHelpers.ValidatePasswordAsync(users, user, newPassword);
        if (!policy.Succeeded)
        {
            return IdentityHelpers.ToValidationError(policy, "NewPassword");
        }

        IdentityResult reset = await users.ResetPasswordAsync(user, token, newPassword);
        if (!reset.Succeeded)
        {
            await RecordResetFailure(userId, IdentityHelpers.IsInvalidToken(reset) ? "invalid_or_expired_token" : "rejected", cancellationToken);
            return IdentityHelpers.IsInvalidToken(reset) ? InvalidToken() : IdentityHelpers.ToValidationError(reset, "NewPassword");
        }

        // ResetPassword rotated the security stamp; revoke explicitly too so the session list is accurate.
        await users.ResetAccessFailedCountAsync(user);
        await users.SetLockoutEndDateAsync(user, null);
        int revoked = await sessions.RevokeAllAsync(user.Id, "password_reset", cancellationToken);
        emailQueue.TryEnqueue(templates.PasswordChanged(user.Email!, user.FirstName, clock.GetUtcNow()));
        await audit.RecordAsync(AuditActions.PasswordResetCompleted, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["sessionsRevoked"] = revoked.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            new AuditActor(user.Id, user.Email), cancellationToken);
        // The email above already informs the user; two-factor authentication stays as it was (a reset never disables it).
        await notifications.PublishAccountAsync(user.Id, Domain.Notifications.NotificationType.PasswordChanged, CancellationToken.None, sendEmail: false);
        return Result.Success();
    }

    public async Task<Result> ConfirmEmailAsync(Guid userId, string token, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.Status == AccountStatus.Deactivated || string.IsNullOrWhiteSpace(token))
        {
            return InvalidToken();
        }

        if (user.EmailConfirmed)
        {
            return Result.Success();
        }

        IdentityResult confirmed = await users.ConfirmEmailAsync(user, token);
        await audit.RecordAsync(AuditActions.EmailVerified, confirmed.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
            "User", user.Id.ToString(), null, new AuditActor(user.Id, user.Email), cancellationToken);
        return confirmed.Succeeded ? Result.Success() : InvalidToken();
    }

    public async Task<Result<EmailDispatchResponse>> SendEmailVerificationAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Errors.NotFound("account");
        }

        if (user.EmailConfirmed)
        {
            return Errors.Conflict("Your email address is already verified.");
        }

        string token = await users.GenerateEmailConfirmationTokenAsync(user);
        EmailMessage message = templates.EmailVerification(user.Email!, user.FirstName, links.ConfirmEmail(user.Id, token),
            clock.GetUtcNow().AddHours(tokenOptions.Value.DefaultLifetimeHours));
        EmailSendResult sent = await emailSender.SendAsync(message, cancellationToken);
        await audit.RecordAsync(AuditActions.EmailVerificationSent, sent.Succeeded ? AuditOutcome.Success : AuditOutcome.Failure,
            "User", user.Id.ToString(), EmailMetadata(sent), cancellationToken: cancellationToken);
        return ToDispatch(sent, "A verification email was submitted to your address.");
    }

    public async Task<Result<ChangePasswordResponse>> ChangePasswordAsync(Guid userId, string currentPassword, string newPassword,
        CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(userId.ToString());
        if (user is null || user.Status != AccountStatus.Active)
        {
            return Errors.NotFound("account");
        }

        if (!await users.CheckPasswordAsync(user, currentPassword ?? string.Empty))
        {
            await users.AccessFailedAsync(user);
            await audit.RecordAsync(AuditActions.PasswordChanged, AuditOutcome.Failure, "User", user.Id.ToString(),
                new Dictionary<string, string?> { ["reason"] = "wrong_current_password" }, cancellationToken: cancellationToken);
            return Errors.Validation("The current password is incorrect.", "CurrentPassword");
        }

        if (string.Equals(currentPassword, newPassword, StringComparison.Ordinal))
        {
            return Errors.Validation("Choose a password that differs from your current password.", "NewPassword");
        }

        IdentityResult changed = await users.ChangePasswordAsync(user, currentPassword!, newPassword);
        if (!changed.Succeeded)
        {
            return IdentityHelpers.IsPasswordMismatch(changed)
                ? Errors.Validation("The current password is incorrect.", "CurrentPassword")
                : IdentityHelpers.ToValidationError(changed, "NewPassword");
        }

        // ChangePassword rotated the stamp. Revoke all sessions and issue one fresh session for this caller.
        int revoked = await sessions.RevokeAllAsync(user.Id, "password_changed", cancellationToken);
        IssuedSession issued = await sessions.CreateAsync(user, cancellationToken);
        emailQueue.TryEnqueue(templates.PasswordChanged(user.Email!, user.FirstName, clock.GetUtcNow()));
        await audit.RecordAsync(AuditActions.PasswordChanged, AuditOutcome.Success, "User", user.Id.ToString(),
            new Dictionary<string, string?> { ["sessionsRevoked"] = revoked.ToString(System.Globalization.CultureInfo.InvariantCulture) },
            cancellationToken: cancellationToken);
        await notifications.PublishAccountAsync(user.Id, Domain.Notifications.NotificationType.PasswordChanged, CancellationToken.None, sendEmail: false);
        return new ChangePasswordResponse(issued.Token, issued.Session.ExpiresAtUtc);
    }

    public async Task<Result<ProfileResponse>> GetProfileAsync(Guid userId, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(userId.ToString());
        return user is null ? Errors.NotFound("account") : await ToProfileAsync(user);
    }

    public async Task<Result<ProfileResponse>> UpdateProfileAsync(Guid userId, string firstName, string lastName, CancellationToken cancellationToken)
    {
        ApplicationUser? user = await users.FindByIdAsync(userId.ToString());
        if (user is null)
        {
            return Errors.NotFound("account");
        }

        try
        {
            user.Rename(firstName, lastName, clock.GetUtcNow());
        }
        catch (ArgumentException exception)
        {
            return Errors.Validation(exception.Message.Split(" (Parameter")[0],
                exception.ParamName == "lastName" ? "LastName" : "FirstName");
        }

        IdentityResult updated = await users.UpdateAsync(user);
        if (!updated.Succeeded)
        {
            return IdentityHelpers.ToValidationError(updated, "FirstName");
        }

        await audit.RecordAsync(AuditActions.ProfileUpdated, AuditOutcome.Success, "User", user.Id.ToString(),
            cancellationToken: cancellationToken);
        return await ToProfileAsync(user);
    }

    internal static Dictionary<string, string?> EmailMetadata(EmailSendResult sent) => new()
    {
        ["emailStatus"] = sent.Succeeded ? "smtp_accepted" : "failed",
        ["emailFailure"] = sent.Failure?.ToString()
    };

    internal static EmailDispatchResponse ToDispatch(EmailSendResult sent, string successMessage) =>
        sent.Succeeded
            ? new EmailDispatchResponse(EmailDispatchResponse.Sent, successMessage + " Gmail accepted it for delivery; inbox delivery is not confirmed.")
            : new EmailDispatchResponse(
                sent.Failure is EmailFailureKind.NotConfigured ? EmailDispatchResponse.NotConfigured : EmailDispatchResponse.Failed,
                sent.SafeMessage);

    private async Task<ProfileResponse> ToProfileAsync(ApplicationUser user)
    {
        IList<string> roles = await users.GetRolesAsync(user);
        return new ProfileResponse(user.Id, user.Email ?? string.Empty, user.FirstName, user.LastName, user.FullName,
            roles.FirstOrDefault() ?? SystemRoles.Employee, user.Status.ToString(), user.EmailConfirmed,
            user.CreatedAtUtc, user.LastLoginAtUtc, user.TwoFactorEnabled);
    }

    private async Task<Result<ApplicationUser>> CheckInvitationAsync(Guid userId, string token)
    {
        ApplicationUser? user = await users.FindByIdAsync(userId.ToString());
        if (user is null || string.IsNullOrWhiteSpace(token))
        {
            return InvalidInvitation();
        }

        if (user.Status == AccountStatus.Active)
        {
            return new AppError(ErrorKind.Conflict, ErrorCodes.InvitationUsed,
                "This invitation has already been used. Sign in with your email address and password.");
        }

        if (user.Status == AccountStatus.Deactivated)
        {
            return InvalidInvitation();
        }

        if (await users.VerifyUserTokenAsync(user, AccountTokenOptions.InvitationProvider, AccountTokenOptions.InvitationPurpose, token))
        {
            return user;
        }

        bool expired = user.InvitationSentAtUtc is { } sent &&
            clock.GetUtcNow() > sent.AddHours(tokenOptions.Value.InvitationLifetimeHours);
        return new AppError(ErrorKind.Validation, ErrorCodes.InvalidToken, expired
            ? "This invitation has expired. Ask your administrator to send a new invitation."
            : "This invitation link is invalid or has been replaced by a newer invitation. Use the most recent invitation email or ask your administrator to resend it.");
    }

    private static AppError InvalidInvitation() =>
        new(ErrorKind.Validation, ErrorCodes.InvalidToken,
            "This invitation link is invalid. Ask your administrator to send a new invitation.");

    private static AppError InvalidToken() =>
        new(ErrorKind.Validation, ErrorCodes.InvalidToken, InvalidLink + " Password reset links expire after a short time.");

    private Task RecordResetFailure(Guid userId, string reason, CancellationToken cancellationToken) =>
        audit.RecordAsync(AuditActions.PasswordResetCompleted, AuditOutcome.Failure, "User", userId.ToString(),
            new Dictionary<string, string?> { ["reason"] = reason }, new AuditActor(null, null), cancellationToken);
}
