using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Contracts.Common;
using SecurityPolicy.Contracts.Documents;
using SecurityPolicy.Contracts.Users;

namespace SecurityPolicy.Web.ViewModels;

public sealed class DocumentFilter
{
    public string? Search { get; set; }
    public Guid? CategoryId { get; set; }
    public string? Classification { get; set; }
    public string? Status { get; set; }
    public string? Sort { get; set; }
    public string? Direction { get; set; }
    public int Page { get; set; } = 1;

    public bool HasFilters => !string.IsNullOrWhiteSpace(Search) || CategoryId is not null ||
        !string.IsNullOrWhiteSpace(Classification) || !string.IsNullOrWhiteSpace(Status);
}

public sealed record DocumentListViewModel(
    PagedResponse<DocumentSummaryResponse> Documents,
    IReadOnlyList<CategoryResponse> Categories,
    DocumentFilter Filter,
    bool ManagementView);

public sealed record AdminDashboardViewModel(AdminDashboardResponse Stats, EmployeeDashboardResponse Mine);

public sealed class UserFilter
{
    public string? Search { get; set; }
    public string? Role { get; set; }
    public string? Status { get; set; }
    public string? Sort { get; set; }
    public string? Direction { get; set; }
    public int Page { get; set; } = 1;
}

public sealed record UserListViewModel(PagedResponse<UserSummaryResponse> Users, UserFilter Filter, Guid CurrentUserId);

public sealed class CreateUserViewModel
{
    [Required(ErrorMessage = "Enter the employee's email address."), EmailAddress(ErrorMessage = "Enter a valid email address."), StringLength(256)]
    [Display(Name = "Work email address")]
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Enter a first name."), StringLength(100)]
    [Display(Name = "First name")]
    public string FirstName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Enter a last name."), StringLength(100)]
    [Display(Name = "Last name")]
    public string LastName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Choose a role.")]
    public string Role { get; set; } = "Employee";
}

public sealed class EditUserViewModel
{
    public Guid Id { get; set; }
    public string Email { get; set; } = string.Empty;

    [Required(ErrorMessage = "Enter a first name."), StringLength(100)]
    [Display(Name = "First name")]
    public string FirstName { get; set; } = string.Empty;

    [Required(ErrorMessage = "Enter a last name."), StringLength(100)]
    [Display(Name = "Last name")]
    public string LastName { get; set; } = string.Empty;

    [Required]
    public string Role { get; set; } = "Employee";

    public string OriginalRole { get; set; } = "Employee";
    public bool IsSelf { get; set; }
}

public sealed record UserDetailsViewModel(UserDetailsResponse User, bool IsSelf);

public sealed class DocumentFormViewModel
{
    public Guid? Id { get; set; }

    [Required(ErrorMessage = "Enter a title."), StringLength(200)]
    public string Title { get; set; } = string.Empty;

    [StringLength(2000)]
    public string? Description { get; set; }

    [Required(ErrorMessage = "Choose a category.")]
    [Display(Name = "Category")]
    public Guid? CategoryId { get; set; }

    [Required(ErrorMessage = "Choose a classification.")]
    public string Classification { get; set; } = "Internal";

    [StringLength(100)]
    [Display(Name = "Publication identifier")]
    public string? PublicationIdentifier { get; set; }

    [StringLength(1100)]
    [Display(Name = "Alternative identifiers")]
    public string? AlternativeIdentifiers { get; set; }

    [StringLength(500)]
    [Display(Name = "Version note")]
    public string? ChangeNote { get; set; }

    [Display(Name = "Document file")]
    public IFormFile? File { get; set; }

    public IReadOnlyList<CategoryResponse> Categories { get; set; } = [];
}

public sealed class VersionUploadViewModel
{
    [StringLength(500)]
    [Display(Name = "What changed?")]
    public string? ChangeNote { get; set; }

    [Display(Name = "New version file")]
    public IFormFile? File { get; set; }
}

public sealed record VersionsViewModel(DocumentDetailsResponse Document, VersionUploadViewModel Upload,
    SecurityPolicy.Contracts.Processing.DocumentProcessingOverviewResponse? Processing = null);

public sealed class GrantViewModel
{
    [Required] public string PrincipalType { get; set; } = "User";
    public Guid? UserId { get; set; }
    public Guid? RoleId { get; set; }
    [Required] public string AccessLevel { get; set; } = "View";
}

public sealed record PermissionsViewModel(
    DocumentPermissionsResponse Permissions,
    IReadOnlyList<UserLookupResponse> Users,
    IReadOnlyList<(Guid Id, string Name)> Roles,
    string? UserSearch,
    GrantViewModel Grant);

public sealed class CategoryFormViewModel
{
    public Guid? Id { get; set; }

    [Required(ErrorMessage = "Enter a category name."), StringLength(100)]
    public string Name { get; set; } = string.Empty;

    [StringLength(500)]
    public string? Description { get; set; }
}

public sealed record CategoriesViewModel(IReadOnlyList<CategoryResponse> Categories, CategoryFormViewModel Form);

public sealed class AuditFilter
{
    public string? Search { get; set; }
    public string? Action { get; set; }
    public string? Outcome { get; set; }
    [DataType(DataType.Date)] public DateTime? From { get; set; }
    [DataType(DataType.Date)] public DateTime? To { get; set; }
    public string? Sort { get; set; }
    public string? Direction { get; set; }
    public int Page { get; set; } = 1;
}

public sealed record AuditListViewModel(PagedResponse<AuditLogResponse> Logs, IReadOnlyList<string> Actions, AuditFilter Filter);

public sealed class EmailTestViewModel
{
    public bool SendTestEmail { get; set; }

    [EmailAddress(ErrorMessage = "Enter a valid email address."), StringLength(256)]
    [Display(Name = "Test recipient")]
    public string? Recipient { get; set; }
}

public sealed record EmailDiagnosticsViewModel(
    EmailConfigurationStatusResponse Status,
    EmailDiagnosticsResponse? Result,
    EmailTestViewModel Form,
    string AdministratorEmail);

public sealed class DeleteDocumentFormModel
{
    [StringLength(300)]
    [Display(Name = "Type the document title to confirm")]
    public string? ConfirmTitle { get; set; }
}

public sealed record DeleteDocumentViewModel(DocumentDeletionImpactResponse Impact, DeleteDocumentFormModel Form);

public sealed class DeleteCategoryFormModel
{
    [StringLength(150)]
    [Display(Name = "Type the category name to confirm")]
    public string? ConfirmName { get; set; }
}

public sealed record DeleteCategoryViewModel(CategoryDeletionImpactResponse Impact, DeleteCategoryFormModel Form);
