using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SecurityPolicy.Application.Abstractions;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Entities;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Infrastructure.Persistence;

public sealed class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
    : IdentityDbContext<ApplicationUser, ApplicationRole, Guid>(options), IApplicationDbContext
{
    /// <summary>Arbitrary application-wide advisory lock key for administrator-count invariants.</summary>
    private const long AdministratorChangeLockKey = 7_315_002_001;

    public DbSet<SystemRecord> SystemRecords => Set<SystemRecord>();
    public DbSet<UserSession> UserSessions => Set<UserSession>();
    public DbSet<DocumentCategory> DocumentCategories => Set<DocumentCategory>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentVersion> DocumentVersions => Set<DocumentVersion>();
    public DbSet<DocumentPermission> DocumentPermissions => Set<DocumentPermission>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<DocumentProcessingJob> ProcessingJobs => Set<DocumentProcessingJob>();
    public DbSet<DocumentProcessingResult> ProcessingResults => Set<DocumentProcessingResult>();
    public DbSet<ExtractedContentBlock> ContentBlocks => Set<ExtractedContentBlock>();
    public DbSet<DocumentChunk> DocumentChunks => Set<DocumentChunk>();
    public DbSet<EmbeddingJob> EmbeddingJobs => Set<EmbeddingJob>();
    public DbSet<ChunkEmbedding> ChunkEmbeddings => Set<ChunkEmbedding>();
    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationMessage> ConversationMessages => Set<ConversationMessage>();
    public DbSet<MessageCitation> MessageCitations => Set<MessageCitation>();
    public DbSet<DocumentBookmark> DocumentBookmarks => Set<DocumentBookmark>();
    public DbSet<Domain.Notifications.Notification> Notifications => Set<Domain.Notifications.Notification>();
    public DbSet<Domain.Notifications.NotificationPreference> NotificationPreferences => Set<Domain.Notifications.NotificationPreference>();
    public DbSet<MfaLoginChallenge> MfaLoginChallenges => Set<MfaLoginChallenge>();
    public DbSet<Domain.Evaluation.EvaluationDataset> EvaluationDatasets => Set<Domain.Evaluation.EvaluationDataset>();
    public DbSet<Domain.Evaluation.EvaluationCase> EvaluationCases => Set<Domain.Evaluation.EvaluationCase>();
    public DbSet<Domain.Evaluation.EvaluationRun> EvaluationRuns => Set<Domain.Evaluation.EvaluationRun>();
    public DbSet<Domain.Evaluation.EvaluationResult> EvaluationResults => Set<Domain.Evaluation.EvaluationResult>();
    public DbSet<AiProviderSettings> AiProviderSettings => Set<AiProviderSettings>();
    public DbSet<AiUsageRecord> AiUsageRecords => Set<AiUsageRecord>();

    /// <summary>Hybrid AI: serializes budget reservations across requests and API instances (transaction-scoped).</summary>
    internal const long AiBudgetLockKey = 7_315_002_002;

    public async Task AcquireAdministratorChangeLockAsync(CancellationToken cancellationToken)
    {
        if (Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The administrator change lock requires an active transaction.");
        }

        // Transaction-scoped: released automatically on commit or rollback.
        await Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [AdministratorChangeLockKey], cancellationToken);
    }

    public bool IsUniqueViolation(DbUpdateException exception) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        // Phase 4: vector similarity (pgvector) and trigram-accelerated identifier matching.
        modelBuilder.HasPostgresExtension("vector");
        modelBuilder.HasPostgresExtension("pg_trgm");
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);
    }
}
