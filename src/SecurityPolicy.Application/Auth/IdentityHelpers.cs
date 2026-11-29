using Microsoft.AspNetCore.Identity;
using SecurityPolicy.Application.Common;

namespace SecurityPolicy.Application.Auth;

internal static class IdentityHelpers
{
    private static readonly HashSet<string> PasswordCodes = new(StringComparer.Ordinal)
    {
        "PasswordTooShort", "PasswordRequiresNonAlphanumeric", "PasswordRequiresDigit",
        "PasswordRequiresLower", "PasswordRequiresUpper", "PasswordRequiresUniqueChars"
    };

    public static bool IsInvalidToken(IdentityResult result) =>
        result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.InvalidToken));

    public static bool IsPasswordMismatch(IdentityResult result) =>
        result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.PasswordMismatch));

    /// <summary>Maps password-policy failures to a field error; other Identity details are not exposed.</summary>
    public static AppError ToValidationError(IdentityResult result, string passwordField)
    {
        string[] passwordMessages = result.Errors
            .Where(error => PasswordCodes.Contains(error.Code))
            .Select(error => error.Description)
            .ToArray();
        if (passwordMessages.Length > 0)
        {
            return Errors.Validation(new Dictionary<string, string[]> { [passwordField] = passwordMessages },
                "The password does not meet the password policy.");
        }

        if (result.Errors.Any(error => error.Code is "DuplicateEmail" or "DuplicateUserName"))
        {
            return Errors.Conflict("An account with this email address already exists.");
        }

        if (result.Errors.Any(error => error.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure)))
        {
            return Errors.Conflict("The account was changed by another request. Reload and try again.");
        }

        return Errors.Validation("The request could not be completed with the values provided.");
    }

    public static async Task<IdentityResult> ValidatePasswordAsync<TUser>(UserManager<TUser> users, TUser user, string password)
        where TUser : class
    {
        var errors = new List<IdentityError>();
        foreach (IPasswordValidator<TUser> validator in users.PasswordValidators)
        {
            IdentityResult result = await validator.ValidateAsync(users, user, password);
            errors.AddRange(result.Errors);
        }

        return errors.Count == 0 ? IdentityResult.Success : IdentityResult.Failed([.. errors]);
    }
}
