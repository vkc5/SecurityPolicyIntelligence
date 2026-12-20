using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Evaluation;
using SecurityPolicy.Domain.Identity;
using SecurityPolicy.Domain.Notifications;

namespace SecurityPolicy.Infrastructure.Persistence.Configurations;

/// <summary>
/// Phase 5 schema (bookmarks, notifications, MFA sign-in challenges, AI evaluation). Additive only: no existing table
/// changes except the upload scan columns on DocumentVersions, which default to NotScanned for existing rows.
/// </summary>
public sealed class DocumentBookmarkConfiguration : IEntityTypeConfiguration<DocumentBookmark>
{
    public void Configure(EntityTypeBuilder<DocumentBookmark> builder)
    {
        builder.ToTable("DocumentBookmarks");
        builder.HasKey(b => b.Id);
        builder.Property(b => b.Id).ValueGeneratedNever();
        builder.HasIndex(b => new { b.UserId, b.DocumentId }).IsUnique();
        builder.HasIndex(b => b.DocumentId);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(b => b.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Document>().WithMany().HasForeignKey(b => b.DocumentId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("Notifications", table =>
            table.HasCheckConstraint("CK_Notifications_Count", "\"Count\" >= 1"));
        builder.HasKey(n => n.Id);
        builder.Property(n => n.Id).ValueGeneratedNever();
        builder.Property(n => n.Type).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(n => n.AggregationKey).HasMaxLength(Notification.AggregationKeyMaxLength).IsRequired();
        builder.Ignore(n => n.IsRead);

        // At most one unread notification per aggregation key and user (concurrent publishers merge into it).
        builder.HasIndex(n => new { n.UserId, n.AggregationKey }).IsUnique()
            .HasFilter("\"ReadAtUtc\" IS NULL")
            .HasDatabaseName("IX_Notifications_UnreadPerKey");
        builder.HasIndex(n => new { n.UserId, n.UpdatedAtUtc });
        builder.HasIndex(n => n.DocumentId);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(n => n.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<Document>().WithMany().HasForeignKey(n => n.DocumentId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class NotificationPreferenceConfiguration : IEntityTypeConfiguration<NotificationPreference>
{
    public void Configure(EntityTypeBuilder<NotificationPreference> builder)
    {
        builder.ToTable("NotificationPreferences", table =>
            table.HasCheckConstraint("CK_NotificationPreferences_SecurityInApp", "\"Category\" <> 'Security' OR \"InApp\""));
        builder.HasKey(p => new { p.UserId, p.Category });
        builder.Property(p => p.Category).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class MfaLoginChallengeConfiguration : IEntityTypeConfiguration<MfaLoginChallenge>
{
    public void Configure(EntityTypeBuilder<MfaLoginChallenge> builder)
    {
        builder.ToTable("MfaLoginChallenges", table =>
        {
            table.HasCheckConstraint("CK_MfaLoginChallenges_TokenHash", "\"TokenHash\" ~ '^[0-9a-f]{64}$'");
            table.HasCheckConstraint("CK_MfaLoginChallenges_Attempts", $"\"FailedAttempts\" BETWEEN 0 AND {MfaLoginChallenge.MaximumAttempts}");
        });
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.TokenHash).HasMaxLength(64).IsFixedLength().IsRequired();
        builder.Property(c => c.SecurityStamp).HasMaxLength(256).IsRequired();
        builder.HasIndex(c => c.TokenHash).IsUnique();
        builder.HasIndex(c => new { c.UserId, c.CreatedAtUtc });
        builder.HasIndex(c => c.ExpiresAtUtc);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class EvaluationDatasetConfiguration : IEntityTypeConfiguration<EvaluationDataset>
{
    public void Configure(EntityTypeBuilder<EvaluationDataset> builder)
    {
        builder.ToTable("EvaluationDatasets", table => table.HasCheckConstraint("CK_EvaluationDatasets_Version", "\"Version\" >= 1"));
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Id).ValueGeneratedNever();
        builder.Property(d => d.Name).HasMaxLength(EvaluationDataset.NameMaxLength).IsRequired();
        builder.Property(d => d.Description).HasMaxLength(EvaluationDataset.DescriptionMaxLength);
        builder.Property(d => d.Purpose).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Ignore(d => d.IsLocked);
        builder.HasIndex(d => new { d.Name, d.Version }).IsUnique();
        builder.HasMany(d => d.Cases).WithOne().HasForeignKey(c => c.DatasetId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(d => d.Cases).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.HasOne<EvaluationDataset>().WithMany().HasForeignKey(d => d.DerivedFromId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(d => d.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class EvaluationCaseConfiguration : IEntityTypeConfiguration<EvaluationCase>
{
    public void Configure(EntityTypeBuilder<EvaluationCase> builder)
    {
        builder.ToTable("EvaluationCases");
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Question).HasMaxLength(EvaluationCase.QuestionMaxLength).IsRequired();
        builder.Property(c => c.Expected).HasConversion<string>().HasMaxLength(30).IsRequired();
        builder.Property(c => c.ExpectedDocumentIds).IsRequired();
        builder.Property(c => c.RequiredTerms).IsRequired();
        builder.Property(c => c.ForbiddenTerms).IsRequired();
        builder.Property(c => c.Category).HasMaxLength(50);
        builder.Property(c => c.Language).HasMaxLength(5);
        builder.Property(c => c.Notes).HasMaxLength(500);
        builder.HasIndex(c => new { c.DatasetId, c.Ordinal }).IsUnique();
    }
}

public sealed class EvaluationRunConfiguration : IEntityTypeConfiguration<EvaluationRun>
{
    public void Configure(EntityTypeBuilder<EvaluationRun> builder)
    {
        builder.ToTable("EvaluationRuns", table =>
            table.HasCheckConstraint("CK_EvaluationRuns_Progress", "\"CompletedCases\" >= 0 AND \"CompletedCases\" <= \"TotalCases\""));
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.Label).HasMaxLength(EvaluationRun.LabelMaxLength);
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(r => r.FailureMessage).HasMaxLength(EvaluationRun.FailureMaxLength);
        builder.Property(r => r.GenerationModel).HasMaxLength(200);
        builder.Property(r => r.EmbeddingSpace).HasMaxLength(200);
        builder.Property(r => r.PipelineVersion).HasMaxLength(50);
        builder.Property(r => r.Configuration).HasMaxLength(EvaluationRun.ConfigurationMaxLength);
        builder.Property(r => r.GenerationProvider).HasMaxLength(40);
        builder.Property(r => r.RequestedGeneration).HasMaxLength(EvaluationRun.ConfigurationMaxLength);
        builder.Property(r => r.EstimatedMaximumCostUsd).HasPrecision(14, 8);
        builder.Ignore(r => r.IsFinished);
        builder.HasIndex(r => new { r.Status, r.CreatedAtUtc });
        builder.HasIndex(r => r.DatasetId);
        builder.HasOne<EvaluationDataset>().WithMany().HasForeignKey(r => r.DatasetId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(r => r.RequestedByUserId).OnDelete(DeleteBehavior.Restrict);
    }
}

public sealed class EvaluationResultConfiguration : IEntityTypeConfiguration<EvaluationResult>
{
    public void Configure(EntityTypeBuilder<EvaluationResult> builder)
    {
        builder.ToTable("EvaluationResults", table =>
        {
            table.HasCheckConstraint("CK_EvaluationResults_Precision", "\"CitationPrecision\" IS NULL OR (\"CitationPrecision\" >= 0 AND \"CitationPrecision\" <= 1)");
            table.HasCheckConstraint("CK_EvaluationResults_Terms",
                "\"RequiredTermsFound\" >= 0 AND \"RequiredTermsFound\" <= \"RequiredTermsTotal\" AND \"ForbiddenTermsFound\" >= 0");
        });
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.ActualStatus).HasMaxLength(30).IsRequired();
        builder.Property(r => r.Answer).HasMaxLength(EvaluationResult.AnswerMaxLength);
        builder.Property(r => r.CitedDocumentIds).IsRequired();
        builder.Property(r => r.RetrievedDocumentIds).IsRequired();
        builder.Property(r => r.Verdict).HasConversion<string>().HasMaxLength(10).IsRequired();
        builder.Property(r => r.Error).HasMaxLength(500);
        builder.Property(r => r.HumanVerdict).HasConversion<string>().HasMaxLength(20);
        builder.Property(r => r.HumanNotes).HasMaxLength(EvaluationResult.NotesMaxLength);
        builder.HasIndex(r => new { r.RunId, r.CaseId }).IsUnique();
        builder.HasIndex(r => new { r.RunId, r.Ordinal });
        builder.HasOne<EvaluationRun>().WithMany().HasForeignKey(r => r.RunId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<EvaluationCase>().WithMany().HasForeignKey(r => r.CaseId).OnDelete(DeleteBehavior.Restrict);
    }
}
