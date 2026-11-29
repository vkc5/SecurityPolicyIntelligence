using Microsoft.EntityFrameworkCore;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Application.Documents;

/// <summary>The identity that access decisions are made for.</summary>
public sealed record AccessSubject(Guid UserId, bool IsAdministrator, IReadOnlyCollection<Guid> RoleIds);

/// <summary>
/// The single document access-control model. Every read path (lists, search, details, versions,
/// downloads, dashboard and category counts) — and later search/RAG retrieval and citations —
/// must use <see cref="FilterReadable"/> for queries and <see cref="Evaluate"/> for single documents.
///
/// Rules (deny by default; the highest applicable level wins):
///  1. Administrators: Manage on every document, including archived ones.
///  2. Archived documents: no access for anyone else.
///  3. Owner: Download.
///  4. Individual user grant: the granted level (View or Download).
///  5. Public / Internal classification: Download for every active account.
///  6. Confidential: role grants for one of the caller's roles apply.
///  7. Restricted: only rules 1, 3 and 4 apply — role grants are ignored.
/// </summary>
public static class DocumentAccessPolicy
{
    public static IQueryable<Document> FilterReadable(IQueryable<Document> documents, AccessSubject subject)
    {
        if (subject.IsAdministrator)
        {
            return documents;
        }

        Guid userId = subject.UserId;
        IReadOnlyCollection<Guid> roleIds = subject.RoleIds;
        return documents.Where(d => d.Status == DocumentStatus.Active && (
            d.OwnerUserId == userId ||
            d.Classification == DocumentClassification.Public ||
            d.Classification == DocumentClassification.Internal ||
            d.Permissions.Any(p => p.UserId == userId) ||
            (d.Classification == DocumentClassification.Confidential &&
             d.Permissions.Any(p => p.RoleId != null && roleIds.Contains(p.RoleId.Value)))));
    }

    /// <summary>Requires the document's permissions relevant to the subject (or all of them).</summary>
    public static DocumentAccessLevel Evaluate(Document document, IEnumerable<DocumentPermission> permissions, AccessSubject subject) =>
        Evaluate(document.Status, document.Classification, document.OwnerUserId, permissions, subject);

    public static DocumentAccessLevel Evaluate(DocumentStatus status, DocumentClassification classification, Guid ownerUserId,
        IEnumerable<DocumentPermission> permissions, AccessSubject subject)
    {
        if (subject.IsAdministrator)
        {
            return DocumentAccessLevel.Manage;
        }

        if (status != DocumentStatus.Active)
        {
            return DocumentAccessLevel.None;
        }

        DocumentAccessLevel level = DocumentAccessLevel.None;
        if (ownerUserId == subject.UserId ||
            classification is DocumentClassification.Public or DocumentClassification.Internal)
        {
            level = DocumentAccessLevel.Download;
        }

        foreach (DocumentPermission permission in permissions)
        {
            bool applies = permission.UserId == subject.UserId ||
                (classification == DocumentClassification.Confidential &&
                 permission.RoleId is { } roleId && subject.RoleIds.Contains(roleId));
            if (applies && permission.AccessLevel > level)
            {
                level = permission.AccessLevel;
            }
        }

        return level;
    }

    public static bool RoleGrantsApply(DocumentClassification classification) =>
        classification == DocumentClassification.Confidential;

    public static string DescribeDefault(DocumentClassification classification) => classification switch
    {
        DocumentClassification.Public or DocumentClassification.Internal =>
            "Every active account can view and download this document. Grants are not required.",
        DocumentClassification.Confidential =>
            "Denied by default. Access requires an individual user grant or a role grant.",
        DocumentClassification.Restricted =>
            "Denied by default. Access requires an individual user grant; role grants are ignored.",
        _ => "Denied by default."
    };
}

public interface IAccessSubjectResolver
{
    Task<AccessSubject> ResolveAsync(CancellationToken cancellationToken);
}

/// <summary>Builds the access subject from the API-authenticated caller, never from client input.</summary>
internal sealed class AccessSubjectResolver(ICurrentUser currentUser, IApplicationDbContext db) : IAccessSubjectResolver
{
    private AccessSubject? cached;

    public async Task<AccessSubject> ResolveAsync(CancellationToken cancellationToken)
    {
        if (cached is not null)
        {
            return cached;
        }

        Guid userId = currentUser.UserId ?? throw new InvalidOperationException("An authenticated user is required.");
        List<Guid> roleIds = await db.UserRoles.Where(ur => ur.UserId == userId).Select(ur => ur.RoleId).ToListAsync(cancellationToken);
        bool isAdministrator = currentUser.IsAdministrator && currentUser.Roles.Contains(SystemRoles.Administrator);
        return cached = new AccessSubject(userId, isAdministrator, roleIds);
    }
}
