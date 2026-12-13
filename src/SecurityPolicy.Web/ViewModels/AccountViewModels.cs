using System.ComponentModel.DataAnnotations;
using SecurityPolicy.Contracts.Auth;

namespace SecurityPolicy.Web.ViewModels;

public sealed class LoginViewModel
{
    [Required(ErrorMessage = "Enter your email address.")]
    [EmailAddress(ErrorMessage = "Enter a valid email address.")]
    [StringLength(256)]
    [Display(Name = "Email address")]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Enter your password.")]
    [StringLength(256)]
    [DataType(DataType.Password)]
    public string Password { get; set; } = string.Empty;

    public string? ReturnUrl { get; set; }
}

public sealed class ForgotPasswordViewModel
{
    [Required(ErrorMessage = "Enter your email address.")]
    [EmailAddress(ErrorMessage = "Enter a valid email address.")]
    [StringLength(256)]
    [Display(Name = "Email address")]
    public string Email { get; set; } = string.Empty;

    public bool Submitted { get; set; }
}

public class NewPasswordViewModel
{
    [Required(ErrorMessage = "Enter a new password.")]
    [StringLength(256, MinimumLength = 12, ErrorMessage = "Use at least 12 characters.")]
    [DataType(DataType.Password)]
    [Display(Name = "New password")]
    public string NewPassword { get; set; } = string.Empty;

    [Required(ErrorMessage = "Confirm the new password.")]
    [Compare(nameof(NewPassword), ErrorMessage = "The passwords do not match.")]
    [DataType(DataType.Password)]
    [Display(Name = "Confirm new password")]
    public string ConfirmPassword { get; set; } = string.Empty;

    public PasswordPolicyResponse? Policy { get; set; }
}

public sealed class ResetPasswordViewModel : NewPasswordViewModel
{
    public Guid UserId { get; set; }
    public string Token { get; set; } = string.Empty;
    public string? LinkError { get; set; }
}

public sealed class AcceptInvitationViewModel : NewPasswordViewModel
{
    public Guid UserId { get; set; }
    public string Token { get; set; } = string.Empty;
    public string? Email { get; set; }
    public string? FirstName { get; set; }
    public string? LinkError { get; set; }
    public bool AlreadyUsed { get; set; }
}

public sealed class ConfirmEmailViewModel
{
    public Guid UserId { get; set; }
    public string Token { get; set; } = string.Empty;
    public bool? Succeeded { get; set; }
    public string? Message { get; set; }
}

public sealed class ChangePasswordViewModel : NewPasswordViewModel
{
    [Required(ErrorMessage = "Enter your current password.")]
    [StringLength(256)]
    [DataType(DataType.Password)]
    [Display(Name = "Current password")]
    public string CurrentPassword { get; set; } = string.Empty;
}

public sealed class EditProfileViewModel
{
    [Required(ErrorMessage = "Enter your first name."), StringLength(100)]
    [Display(Name = "First name")]
    public string FirstName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Enter your last name."), StringLength(100)]
    [Display(Name = "Last name")]
    public string LastName { get; set; } = string.Empty;
}

public sealed record ProfilePageViewModel(ProfileResponse Profile, EditProfileViewModel Edit);

/// <summary>Second sign-in step: a 6-digit authenticator code or a recovery code.</summary>
public sealed class LoginMfaViewModel
{
    [Required(ErrorMessage = "Enter the code from your authenticator app or a recovery code.")]
    [StringLength(32)]
    [Display(Name = "Authentication code")]
    public string Code { get; set; } = string.Empty;
}
