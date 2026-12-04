using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Processing;

namespace SecurityPolicy.Infrastructure.Persistence.Configurations;

/// <summary>
/// Phase 3 schema. Version consistency is enforced by composite foreign keys: jobs and results reference
/// (DocumentVersions.Id, DocumentVersions.DocumentId), and chunks reference (Results.Id, DocumentVersionId,
/// DocumentId), so a chunk can never point to a different document than its version. Documents and versions are
/// never deleted (Restrict); blocks and chunks are owned by their result (Cascade).
/// </summary>
public sealed class DocumentProcessingJobConfiguration : IEntityTypeConfiguration<DocumentProcessingJob>
{
    public void Configure(EntityTypeBuilder<DocumentProcessingJob> builder)
    {
        builder.ToTable("DocumentProcessingJobs", table =>
        {
            table.HasCheckConstraint("CK_DocumentProcessingJobs_Generation_Positive", "\"Generation\" > 0");
            table.HasCheckConstraint("CK_DocumentProcessingJobs_Attempts",
                "\"MaximumAttempts\" BETWEEN 1 AND 20 AND \"AttemptCount\" >= 0 AND \"AttemptCount\" <= \"MaximumAttempts\"");
            table.HasCheckConstraint("CK_DocumentProcessingJobs_ProcessingHasLease",
                "\"Status\" <> 'Processing' OR (\"LeaseToken\" IS NOT NULL AND \"LeaseExpiresAtUtc\" IS NOT NULL)");
            table.HasCheckConstraint("CK_DocumentProcessingJobs_CompletedHasResult",
                "\"Status\" <> 'Completed' OR \"ResultId\" IS NOT NULL");
        });
        builder.HasKey(j => j.Id);
        builder.Property(j => j.Id).ValueGeneratedNever();
        builder.Property(j => j.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(j => j.Stage).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(j => j.Trigger).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(j => j.FailureCode).HasConversion<string>().HasMaxLength(40);
        builder.Property(j => j.SafeFailureMessage).HasMaxLength(DocumentProcessingJob.FailureMessageMaxLength);
        builder.Property(j => j.WorkerIdentifier).HasMaxLength(DocumentProcessingJob.WorkerIdentifierMaxLength);
        builder.Property(j => j.PipelineVersion).HasMaxLength(DocumentProcessingJob.PipelineVersionMaxLength).IsRequired();
        builder.Ignore(j => j.IsTerminal);

        builder.HasOne<DocumentVersion>().WithMany()
            .HasForeignKey(j => new { j.DocumentVersionId, j.DocumentId })
            .HasPrincipalKey(v => new { v.Id, v.DocumentId })
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(j => new { j.DocumentVersionId, j.Generation }).IsUnique();
        // At most one queued or running job per version (duplicate scheduling is impossible even under races).
        builder.HasIndex(j => j.DocumentVersionId).IsUnique()
            .HasFilter("\"Status\" IN ('Pending', 'Processing')")
            .HasDatabaseName("IX_DocumentProcessingJobs_ActivePerVersion");
        builder.HasIndex(j => new { j.AvailableAtUtc, j.CreatedAtUtc })
            .HasFilter("\"Status\" = 'Pending'")
            .HasDatabaseName("IX_DocumentProcessingJobs_Claim");
        builder.HasIndex(j => j.LeaseExpiresAtUtc)
            .HasFilter("\"Status\" = 'Processing'")
            .HasDatabaseName("IX_DocumentProcessingJobs_Lease");
        builder.HasIndex(j => new { j.Status, j.UpdatedAtUtc });
        builder.HasIndex(j => j.DocumentId);
    }
}

public sealed class DocumentProcessingResultConfiguration : IEntityTypeConfiguration<DocumentProcessingResult>
{
    public void Configure(EntityTypeBuilder<DocumentProcessingResult> builder)
    {
        builder.ToTable("DocumentProcessingResults", table =>
        {
            table.HasCheckConstraint("CK_DocumentProcessingResults_Generation_Positive", "\"Generation\" > 0");
            table.HasCheckConstraint("CK_DocumentProcessingResults_Counts",
                "\"CharacterCount\" >= 0 AND \"EstimatedTokenCount\" >= 0 AND \"ContentBlockCount\" >= 0 AND \"ChunkCount\" >= 0 AND (\"PageCount\" IS NULL OR \"PageCount\" >= 0)");
            table.HasCheckConstraint("CK_DocumentProcessingResults_ActiveNotSuperseded",
                "NOT \"IsActive\" OR \"SupersededAtUtc\" IS NULL");
            table.HasCheckConstraint("CK_DocumentProcessingResults_OcrConfidence",
                "\"OcrMeanConfidence\" IS NULL OR \"OcrMeanConfidence\" BETWEEN 0 AND 100");
        });
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.PipelineVersion).HasMaxLength(DocumentProcessingJob.PipelineVersionMaxLength).IsRequired();
        builder.Property(r => r.ExtractionEngine).HasMaxLength(60).IsRequired();
        builder.Property(r => r.ExtractionEngineVersion).HasMaxLength(60).IsRequired();
        builder.Property(r => r.Warnings).HasColumnType("text[]").IsRequired();
        builder.Property(r => r.PagesRequiringOcr).HasColumnType("integer[]").IsRequired();
        builder.Property(r => r.OcrStatus).HasConversion<string>().HasMaxLength(20).HasDefaultValue(OcrStatus.NotRequired).HasSentinel(OcrStatus.NotRequired).IsRequired();
        builder.Property(r => r.OcrPages).HasColumnType("integer[]").HasDefaultValueSql("'{}'::integer[]").IsRequired();
        builder.Property(r => r.OcrEngine).HasMaxLength(OcrSummary.EngineMaxLength);
        builder.Property(r => r.DetectedTitle).HasMaxLength(DetectedDocumentMetadata.TitleMaxLength);
        builder.Property(r => r.DeclaredIdentifier).HasMaxLength(DetectedDocumentMetadata.IdentifierMaxLength);
        builder.Property(r => r.DeclaredVersion).HasMaxLength(DetectedDocumentMetadata.VersionMaxLength);
        builder.HasAlternateKey(r => new { r.Id, r.DocumentVersionId, r.DocumentId });

        builder.HasOne<DocumentVersion>().WithMany()
            .HasForeignKey(r => new { r.DocumentVersionId, r.DocumentId })
            .HasPrincipalKey(v => new { v.Id, v.DocumentId })
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<DocumentProcessingJob>().WithOne()
            .HasForeignKey<DocumentProcessingResult>(r => r.JobId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(r => new { r.DocumentVersionId, r.Generation }).IsUnique();
        // Exactly one active generation per version.
        builder.HasIndex(r => r.DocumentVersionId).IsUnique()
            .HasFilter("\"IsActive\"")
            .HasDatabaseName("IX_DocumentProcessingResults_ActivePerVersion");
        builder.HasIndex(r => r.DocumentId);
    }
}

public sealed class ExtractedContentBlockConfiguration : IEntityTypeConfiguration<ExtractedContentBlock>
{
    public void Configure(EntityTypeBuilder<ExtractedContentBlock> builder)
    {
        builder.ToTable("ExtractedContentBlocks", table =>
        {
            table.HasCheckConstraint("CK_ExtractedContentBlocks_Offsets", "\"StartOffset\" >= 0 AND \"EndOffset\" > \"StartOffset\"");
            table.HasCheckConstraint("CK_ExtractedContentBlocks_Text_NotEmpty", "length(\"Text\") > 0");
            table.HasCheckConstraint("CK_ExtractedContentBlocks_Indexes",
                "\"BlockIndex\" >= 0 AND (\"PageNumber\" IS NULL OR \"PageNumber\" > 0) AND (\"HeadingLevel\" IS NULL OR \"HeadingLevel\" BETWEEN 1 AND 9)");
            table.HasCheckConstraint("CK_ExtractedContentBlocks_OcrConfidence", "\"OcrConfidence\" IS NULL OR \"OcrConfidence\" BETWEEN 0 AND 100");
        });
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).ValueGeneratedNever();
        builder.Property(b => b.BlockType).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(b => b.Text).IsRequired();
        builder.Property(b => b.SectionHeading).HasMaxLength(300);
        builder.Property(b => b.HeadingPath).HasColumnType("text[]").IsRequired();
        builder.HasOne<DocumentProcessingResult>().WithMany().HasForeignKey(b => b.ResultId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(b => new { b.ResultId, b.BlockIndex }).IsUnique();
    }
}

public sealed class DocumentChunkConfiguration : IEntityTypeConfiguration<DocumentChunk>
{
    public void Configure(EntityTypeBuilder<DocumentChunk> builder)
    {
        builder.ToTable("DocumentChunks", table =>
        {
            table.HasCheckConstraint("CK_DocumentChunks_Offsets", "\"StartOffset\" >= 0 AND \"EndOffset\" > \"StartOffset\"");
            table.HasCheckConstraint("CK_DocumentChunks_Text", "\"CharacterCount\" > 0 AND length(\"Text\") = \"CharacterCount\"");
            table.HasCheckConstraint("CK_DocumentChunks_Blocks", "\"FirstBlockIndex\" >= 0 AND \"LastBlockIndex\" >= \"FirstBlockIndex\"");
            table.HasCheckConstraint("CK_DocumentChunks_Pages",
                "(\"StartPage\" IS NULL AND \"EndPage\" IS NULL) OR (\"StartPage\" > 0 AND \"EndPage\" >= \"StartPage\")");
            table.HasCheckConstraint("CK_DocumentChunks_Tokens", "\"EstimatedTokenCount\" >= 0");
            table.HasCheckConstraint("CK_DocumentChunks_ContentHash", "\"ContentHash\" ~ '^[0-9a-f]{64}$'");
            table.HasCheckConstraint("CK_DocumentChunks_OcrConfidence", "\"OcrConfidence\" IS NULL OR \"OcrConfidence\" BETWEEN 0 AND 100");
        });
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Text).IsRequired();
        builder.Property(c => c.SectionHeading).HasMaxLength(300);
        builder.Property(c => c.HeadingPath).HasColumnType("text[]").IsRequired();
        builder.Property(c => c.ContentHash).HasMaxLength(64).IsFixedLength().IsRequired();
        builder.Property(c => c.PipelineVersion).HasMaxLength(DocumentProcessingJob.PipelineVersionMaxLength).IsRequired();
        // Section/table citation metadata (pipeline 2.0+); null for chunks of earlier pipelines.
        builder.Property(c => c.Structure).HasColumnType("jsonb").HasConversion(ChunkStructureJson.Converter, ChunkStructureJson.Comparer);

        builder.HasOne<DocumentProcessingResult>().WithMany()
            .HasForeignKey(c => new { c.ResultId, c.DocumentVersionId, c.DocumentId })
            .HasPrincipalKey(r => new { r.Id, r.DocumentVersionId, r.DocumentId })
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(c => new { c.ResultId, c.ChunkIndex }).IsUnique();
        builder.HasIndex(c => new { c.DocumentVersionId, c.Generation });
        builder.HasIndex(c => c.DocumentId);
    }
}

/// <summary>
/// JSON mapping of <see cref="ChunkStructure"/> (camelCase). Written once when a generation is published and
/// never updated, so value comparison by serialized form is sufficient.
/// </summary>
internal static class ChunkStructureJson
{
    private static readonly System.Text.Json.JsonSerializerOptions Options = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static readonly Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<ChunkStructure?, string?> Converter = new(
        value => value == null ? null : System.Text.Json.JsonSerializer.Serialize(value, Options),
        json => json == null ? null : System.Text.Json.JsonSerializer.Deserialize<ChunkStructure>(json, Options));

    public static readonly Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<ChunkStructure?> Comparer = new(
        (a, b) => Serialize(a) == Serialize(b),
        value => Serialize(value).GetHashCode(StringComparison.Ordinal),
        value => value == null ? null : System.Text.Json.JsonSerializer.Deserialize<ChunkStructure>(Serialize(value), Options));

    private static string Serialize(ChunkStructure? value) =>
        value == null ? string.Empty : System.Text.Json.JsonSerializer.Serialize(value, Options);
}
