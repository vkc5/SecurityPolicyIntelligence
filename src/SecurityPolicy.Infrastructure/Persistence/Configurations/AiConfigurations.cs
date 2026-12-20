using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Pgvector;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Infrastructure.Persistence.Configurations;

/// <summary>
/// Phase 4 schema. Embedding jobs reference the processing result with the same composite key as chunks, so a job
/// can never mix documents/versions. Vectors are stored in an untyped pgvector column with a check that its
/// dimensions equal "Dimensions"; approximate (HNSW) indexes are partial per embedding space (see migration).
/// </summary>
public sealed class EmbeddingJobConfiguration : IEntityTypeConfiguration<EmbeddingJob>
{
    public void Configure(EntityTypeBuilder<EmbeddingJob> builder)
    {
        builder.ToTable("EmbeddingJobs", table =>
        {
            table.HasCheckConstraint("CK_EmbeddingJobs_Attempts",
                "\"MaximumAttempts\" BETWEEN 1 AND 20 AND \"AttemptCount\" >= 0 AND \"AttemptCount\" <= \"MaximumAttempts\"");
            table.HasCheckConstraint("CK_EmbeddingJobs_Counts",
                "\"ChunkCount\" >= 0 AND \"EmbeddedCount\" >= 0 AND \"EmbeddedCount\" <= \"ChunkCount\" AND \"ReusedCount\" >= 0 AND \"InputTokenCount\" >= 0");
            table.HasCheckConstraint("CK_EmbeddingJobs_RunningHasLease",
                "\"Status\" <> 'Running' OR (\"LeaseToken\" IS NOT NULL AND \"LeaseExpiresAtUtc\" IS NOT NULL)");
            table.HasCheckConstraint("CK_EmbeddingJobs_CompletedIsComplete",
                "\"Status\" <> 'Completed' OR (\"EmbeddedCount\" = \"ChunkCount\" AND \"ContextFingerprint\" ~ '^[0-9a-f]{64}$')");
        });
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Id).ValueGeneratedNever();
        builder.Property(j => j.EmbeddingSpace).HasMaxLength(EmbeddingJob.SpaceMaxLength).IsRequired();
        builder.Property(j => j.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(j => j.Trigger).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(j => j.FailureCode).HasConversion<string>().HasMaxLength(40);
        builder.Property(j => j.SafeFailureMessage).HasMaxLength(EmbeddingJob.FailureMessageMaxLength);
        builder.Property(j => j.WorkerIdentifier).HasMaxLength(EmbeddingJob.WorkerIdentifierMaxLength);
        builder.Property(j => j.ContextFingerprint).HasMaxLength(64).IsRequired();
        builder.Ignore(j => j.IsActive);

        builder.HasOne<DocumentProcessingResult>().WithMany()
            .HasForeignKey(j => new { j.ResultId, j.DocumentVersionId, j.DocumentId })
            .HasPrincipalKey(r => new { r.Id, r.DocumentVersionId, r.DocumentId })
            .OnDelete(DeleteBehavior.Restrict);

        // At most one queued or running job per result and embedding space (duplicate indexing is impossible).
        builder.HasIndex(j => new { j.ResultId, j.EmbeddingSpace }).IsUnique()
            .HasFilter("\"Status\" IN ('Pending', 'Running')")
            .HasDatabaseName("IX_EmbeddingJobs_ActivePerResult");
        builder.HasIndex(j => new { j.AvailableAtUtc, j.CreatedAtUtc })
            .HasFilter("\"Status\" = 'Pending'")
            .HasDatabaseName("IX_EmbeddingJobs_Claim");
        builder.HasIndex(j => j.LeaseExpiresAtUtc)
            .HasFilter("\"Status\" = 'Running'")
            .HasDatabaseName("IX_EmbeddingJobs_Lease");
        builder.HasIndex(j => new { j.ResultId, j.EmbeddingSpace, j.CreatedAtUtc });
        builder.HasIndex(j => new { j.Status, j.CreatedAtUtc });
        builder.HasIndex(j => j.DocumentId);
    }
}

public sealed class ChunkEmbeddingConfiguration : IEntityTypeConfiguration<ChunkEmbedding>
{
    private static readonly ValueConverter<float[], Vector> VectorConverter = new(v => new Vector(v), v => v.ToArray());

    private static readonly ValueComparer<float[]> VectorComparer = new(
        (a, b) => a == b || (a != null && b != null && a.SequenceEqual(b)),
        v => v.Length,
        v => v.ToArray());

    public void Configure(EntityTypeBuilder<ChunkEmbedding> builder)
    {
        builder.ToTable("ChunkEmbeddings", table =>
        {
            table.HasCheckConstraint("CK_ChunkEmbeddings_Dimensions", "\"Dimensions\" > 0 AND vector_dims(\"Vector\") = \"Dimensions\"");
            table.HasCheckConstraint("CK_ChunkEmbeddings_Hashes",
                "\"ContentHash\" ~ '^[0-9a-f]{64}$' AND \"ContextHash\" ~ '^[0-9a-f]{64}$' AND \"InputHash\" ~ '^[0-9a-f]{64}$'");
            table.HasCheckConstraint("CK_ChunkEmbeddings_Tokens", "\"InputTokenCount\" IS NULL OR \"InputTokenCount\" > 0");
        });
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).ValueGeneratedNever();
        builder.Property(e => e.EmbeddingSpace).HasMaxLength(EmbeddingJob.SpaceMaxLength).IsRequired();
        builder.Property(e => e.Vector).HasColumnType("vector").HasConversion(VectorConverter, VectorComparer).IsRequired();
        builder.Property(e => e.ContentHash).HasMaxLength(64).IsFixedLength().IsRequired();
        builder.Property(e => e.ContextHash).HasMaxLength(64).IsFixedLength().IsRequired();
        builder.Property(e => e.InputHash).HasMaxLength(64).IsFixedLength().IsRequired();

        builder.HasOne<DocumentChunk>().WithMany().HasForeignKey(e => e.ChunkId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<DocumentProcessingResult>().WithMany()
            .HasForeignKey(e => new { e.ResultId, e.DocumentVersionId, e.DocumentId })
            .HasPrincipalKey(r => new { r.Id, r.DocumentVersionId, r.DocumentId })
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<EmbeddingJob>().WithMany().HasForeignKey(e => e.JobId).OnDelete(DeleteBehavior.Restrict);

        // One vector per chunk and space: re-running a job can never create duplicates.
        builder.HasIndex(e => new { e.ChunkId, e.EmbeddingSpace }).IsUnique();
        builder.HasIndex(e => new { e.ResultId, e.EmbeddingSpace });
        builder.HasIndex(e => new { e.EmbeddingSpace, e.InputHash });
        builder.HasIndex(e => e.JobId);
    }
}

public sealed class ConversationConfiguration : IEntityTypeConfiguration<Conversation>
{
    public void Configure(EntityTypeBuilder<Conversation> builder)
    {
        builder.ToTable("Conversations", table => table.HasCheckConstraint("CK_Conversations_Title", "length(\"Title\") > 0"));
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Title).HasMaxLength(Conversation.TitleMaxLength).IsRequired();
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(c => c.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(c => new { c.OwnerUserId, c.LastActivityAtUtc });
        builder.HasIndex(c => c.LastActivityAtUtc);
    }
}

public sealed class ConversationMessageConfiguration : IEntityTypeConfiguration<ConversationMessage>
{
    public void Configure(EntityTypeBuilder<ConversationMessage> builder)
    {
        builder.ToTable("ConversationMessages", table =>
        {
            table.HasCheckConstraint("CK_ConversationMessages_Sequence", "\"Sequence\" > 0");
            table.HasCheckConstraint("CK_ConversationMessages_StatusForAnswers",
                "(\"Role\" = 'User' AND \"Status\" IS NULL) OR (\"Role\" = 'Assistant' AND \"Status\" IS NOT NULL)");
        });
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();
        builder.Property(m => m.Role).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(30);
        builder.Property(m => m.Feedback).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(m => m.Content).IsRequired();
        builder.Property(m => m.PartsJson).HasColumnType("jsonb");
        builder.Property(m => m.GenerationModel).HasMaxLength(ConversationMessage.ModelMaxLength);
        builder.Property(m => m.GenerationProvider).HasMaxLength(ConversationMessage.ProviderMaxLength);
        builder.Property(m => m.EmbeddingSpace).HasMaxLength(EmbeddingJob.SpaceMaxLength);
        builder.HasOne<Conversation>().WithMany().HasForeignKey(m => m.ConversationId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(m => new { m.ConversationId, m.Sequence }).IsUnique();
    }
}

public sealed class MessageCitationConfiguration : IEntityTypeConfiguration<MessageCitation>
{
    public void Configure(EntityTypeBuilder<MessageCitation> builder)
    {
        builder.ToTable("MessageCitations", table =>
        {
            table.HasCheckConstraint("CK_MessageCitations_Offsets", "\"StartOffset\" >= 0 AND \"EndOffset\" > \"StartOffset\"");
            table.HasCheckConstraint("CK_MessageCitations_Label", "\"Label\" ~ '^S[0-9]{1,3}$'");
            table.HasCheckConstraint("CK_MessageCitations_ContentHash", "\"ContentHash\" ~ '^[0-9a-f]{64}$'");
        });
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Label).HasMaxLength(MessageCitation.LabelMaxLength).IsRequired();
        builder.Property(c => c.ContentHash).HasMaxLength(64).IsFixedLength().IsRequired();
        builder.HasOne<ConversationMessage>().WithMany().HasForeignKey(c => c.MessageId).OnDelete(DeleteBehavior.Cascade);
        // Chunks are never deleted (results are superseded, not removed), so a citation always resolves to stored text.
        builder.HasOne<DocumentChunk>().WithMany().HasForeignKey(c => c.ChunkId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(c => new { c.MessageId, c.Label }).IsUnique();
        builder.HasIndex(c => c.ChunkId);
        builder.HasIndex(c => c.DocumentId);
    }
}
