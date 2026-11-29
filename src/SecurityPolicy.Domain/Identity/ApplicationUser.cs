using Microsoft.AspNetCore.Identity;

namespace SecurityPolicy.Domain.Identity;

/// <summary>
/// Application account. Email, password hash, security stamp, lockout, email confirmation
/// and role membership are provided by ASP.NET Core Identity and are not duplicated here.
/// </summary>
public sealed class ApplicationUser : IdentityUser<Guid>
{
    public const int NameMaxLength = 100;

    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public AccountStatus Status { get; set; } = AccountStatus.PendingActivation;
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public DateTimeOffset? LastLoginAtUtc { get; set; }
    public DateTimeOffset? ActivatedAtUtc { get; set; }
    public DateTimeOffset? DeactivatedAtUtc { get; set; }
    public DateTimeOffset? InvitationSentAtUtc { get; set; }

    public string FullName => $"{FirstName} {LastName}".Trim();
    public bool IsActive => Status == AccountStatus.Active;

    public static ApplicationUser CreatePending(string email, string firstName, string lastName, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        return new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = email.Trim(),
            Email = email.Trim(),
            FirstName = NormalizeName(firstName, nameof(firstName)),
            LastName = NormalizeName(lastName, nameof(lastName)),
            Status = AccountStatus.PendingActivation,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            LockoutEnabled = true
        };
    }

    public void Rename(string firstName, string lastName, DateTimeOffset now)
    {
        FirstName = NormalizeName(firstName, nameof(firstName));
        LastName = NormalizeName(lastName, nameof(lastName));
        UpdatedAtUtc = now;
    }

    public void Activate(DateTimeOffset now)
    {
        Status = AccountStatus.Active;
        ActivatedAtUtc = now;
        DeactivatedAtUtc = null;
        UpdatedAtUtc = now;
    }

    public void Deactivate(DateTimeOffset now)
    {
        Status = AccountStatus.Deactivated;
        DeactivatedAtUtc = now;
        UpdatedAtUtc = now;
    }

    public static string NormalizeName(string? value, string parameterName)
    {
        string trimmed = (value ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("A name is required.", parameterName);
        }

        if (trimmed.Length > NameMaxLength || trimmed.Any(char.IsControl))
        {
            throw new ArgumentOutOfRangeException(parameterName, "Names must be at most 100 printable characters.");
        }

        return trimmed;
    }
}
