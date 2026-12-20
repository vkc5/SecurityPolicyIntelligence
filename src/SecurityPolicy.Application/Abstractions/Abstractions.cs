using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using SecurityPolicy.Contracts.Administration;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Application.Abstractions;

/// <summary>Persistence boundary used by application services. Implemented by the EF Core context.</summary>
public interface IApplicationDbContext
{
    DbSet<ApplicationUser> Users { get; }
    DbSet<ApplicationRole> Roles { get; }
    DbSet<IdentityUserRole<Guid>> UserRoles { get; }
    DbSet<UserSession> UserSessions { get; }
    DbSet<DocumentCategory> DocumentCategories { get; }
    DbSet<Document> Documents { get; }
    DbSet<DocumentVersion> DocumentVersions { get; }
    DbSet<DocumentPermission> DocumentPermissions { get; }
    DbSet<AuditLog> AuditLogs { get; }
    DbSet<DocumentProcessingJob> ProcessingJobs { get; }
    DbSet<DocumentProcessingResult> ProcessingResults { get; }
    DbSet<ExtractedContentBlock> ContentBlocks { get; }
    DbSet<DocumentChunk> DocumentChunks { get; }
    DbSet<EmbeddingJob> EmbeddingJobs { get; }
    DbSet<ChunkEmbedding> ChunkEmbeddings { get; }
    DbSet<Conversation> Conversations { get; }
    DbSet<ConversationMessage> ConversationMessages { get; }
    DbSet<MessageCitation> MessageCitations { get; }
    DbSet<DocumentBookmark> DocumentBookmarks { get; }
    DbSet<Domain.Notifications.Notification> Notifications { get; }
    DbSet<Domain.Notifications.NotificationPreference> NotificationPreferences { get; }
    DbSet<MfaLoginChallenge> MfaLoginChallenges { get; }
    DbSet<Domain.Evaluation.EvaluationDataset> EvaluationDatasets { get; }
    DbSet<Domain.Evaluation.EvaluationCase> EvaluationCases { get; }
    DbSet<Domain.Evaluation.EvaluationRun> EvaluationRuns { get; }
    DbSet<Domain.Evaluation.EvaluationResult> EvaluationResults { get; }
    DbSet<AiProviderSettings> AiProviderSettings { get; }
    DbSet<AiUsageRecord> AiUsageRecords { get; }
    DatabaseFacade Database { get; }
    Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker ChangeTracker { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Serialises administrator role/status changes inside the current transaction so two concurrent
    /// requests cannot both remove "the other" last administrator.
    /// </summary>
    Task AcquireAdministratorChangeLockAsync(CancellationToken cancellationToken);

    /// <summary>True when the exception is a unique-constraint violation.</summary>
    bool IsUniqueViolation(DbUpdateException exception);
}

/// <summary>The authenticated caller, as established by the API's own session validation.</summary>
public interface ICurrentUser
{
    Guid? UserId { get; }
    string? Email { get; }
    Guid? SessionId { get; }
    IReadOnlyList<string> Roles { get; }
    bool IsAdministrator { get; }
}

public interface IRequestContext
{
    string? IpAddress { get; }
    string? TraceId { get; }
}

/// <summary>Writes audit records independently of the caller's unit of work.</summary>
public interface IAuditStore
{
    Task AppendAsync(AuditLog record, CancellationToken cancellationToken);
}

public interface IEmailSender
{
    /// <summary>Never throws for delivery problems; the result states the actual outcome.</summary>
    Task<EmailSendResult> SendAsync(EmailMessage message, CancellationToken cancellationToken);
}

/// <summary>Fire-and-forget delivery used where waiting would leak information (e.g. password reset).</summary>
public interface IEmailQueue
{
    bool TryEnqueue(EmailMessage message);
}

public interface IEmailDiagnostics
{
    EmailConfigurationStatusResponse GetStatus();
    Task<EmailDiagnosticsResponse> RunAsync(bool sendTestEmail, string? recipient, string requestedBy, CancellationToken cancellationToken);
}

public interface IDocumentStorage
{
    /// <summary>Copies content into private staging storage, enforcing the size limit and hashing it.</summary>
    Task<StagedFile> StageAsync(Stream content, long maxBytes, CancellationToken cancellationToken);

    /// <summary>Atomically moves a staged file into permanent storage.</summary>
    Task CommitAsync(StagedFile file, CancellationToken cancellationToken);

    Task DiscardAsync(StagedFile file);

    Task DeleteAsync(string storedFileIdentifier);

    /// <summary>Opens a committed file; returns null when it does not exist.</summary>
    Task<Stream?> OpenReadAsync(string storedFileIdentifier, CancellationToken cancellationToken);
}

public sealed record StagedFile(string StoredFileIdentifier, string StagingPath, long Length, string Sha256)
{
    public Stream OpenRead() => new FileStream(StagingPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
}

public sealed class FileTooLargeException(long maxBytes) : Exception($"The file exceeds the {maxBytes}-byte limit.")
{
    public long MaxBytes { get; } = maxBytes;
}

public sealed record EmailMessage(
    string ToAddress,
    string ToName,
    string Subject,
    string HtmlBody,
    string TextBody,
    string Category);

public enum EmailFailureKind
{
    NotConfigured,
    InvalidConfiguration,
    DnsFailure,
    ConnectionFailed,
    TlsFailure,
    AuthenticationFailed,
    CommandRejected,
    Timeout,
    SubmissionFailed
}

public sealed record EmailSendResult(bool Succeeded, EmailFailureKind? Failure, string SafeMessage)
{
    public static EmailSendResult Accepted() =>
        new(true, null, "The SMTP server accepted the message for delivery.");

    public static EmailSendResult Failed(EmailFailureKind kind, string safeMessage) => new(false, kind, safeMessage);
}
