using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SecurityPolicy.Domain.Ai;
using SecurityPolicy.Domain.Evaluation;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Infrastructure.Persistence.Configurations;

/// <summary>Hybrid AI enhancement: the single runtime settings row (non-secret values only).</summary>
public sealed class AiProviderSettingsConfiguration : IEntityTypeConfiguration<AiProviderSettings>
{
    public void Configure(EntityTypeBuilder<AiProviderSettings> builder)
    {
        builder.ToTable("AiProviderSettings", table =>
        {
            table.HasCheckConstraint("CK_AiProviderSettings_Singleton", "\"Id\" = 1");
            table.HasCheckConstraint("CK_AiProviderSettings_Limits",
                "\"MaximumOutputTokens\" BETWEEN 256 AND 16384 AND \"TimeoutSeconds\" BETWEEN 10 AND 600 AND \"SpendingLimitUsd\" >= 0");
            table.HasCheckConstraint("CK_AiProviderSettings_Prices",
                "\"CacheHitPeakPerMillion\" >= 0 AND \"CacheHitOffPeakPerMillion\" >= 0 AND \"CacheMissPeakPerMillion\" >= 0 AND " +
                "\"CacheMissOffPeakPerMillion\" >= 0 AND \"OutputPeakPerMillion\" >= 0 AND \"OutputOffPeakPerMillion\" >= 0");
        });
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.Mode).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(s => s.DeepSeekModel).HasMaxLength(AiProviderSettings.ModelMaxLength).IsRequired();
        foreach (string price in new[] { nameof(AiProviderSettings.SpendingLimitUsd), nameof(AiProviderSettings.CacheHitPeakPerMillion),
                     nameof(AiProviderSettings.CacheHitOffPeakPerMillion), nameof(AiProviderSettings.CacheMissPeakPerMillion),
                     nameof(AiProviderSettings.CacheMissOffPeakPerMillion), nameof(AiProviderSettings.OutputPeakPerMillion),
                     nameof(AiProviderSettings.OutputOffPeakPerMillion) })
        {
            builder.Property<decimal>(price).HasPrecision(12, 6);
        }

        builder.Property(s => s.Version).IsConcurrencyToken();
        builder.Property(s => s.LastDeepSeekCheckMessage).HasMaxLength(AiProviderSettings.MessageMaxLength);
        builder.Ignore(s => s.Values);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.UpdatedByUserId).OnDelete(DeleteBehavior.Restrict);
    }
}

/// <summary>Billable usage records: metadata only (no prompts, answers or users).</summary>
public sealed class AiUsageRecordConfiguration : IEntityTypeConfiguration<AiUsageRecord>
{
    public void Configure(EntityTypeBuilder<AiUsageRecord> builder)
    {
        builder.ToTable("AiUsageRecords", table =>
        {
            table.HasCheckConstraint("CK_AiUsageRecords_Costs", "\"ReservedCostUsd\" >= 0 AND (\"EstimatedCostUsd\" IS NULL OR \"EstimatedCostUsd\" >= 0)");
            table.HasCheckConstraint("CK_AiUsageRecords_Attempt", "\"Attempt\" >= 1");
        });
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).ValueGeneratedNever();
        builder.Property(r => r.Provider).HasMaxLength(AiUsageRecord.ProviderMaxLength).IsRequired();
        builder.Property(r => r.Model).HasMaxLength(AiUsageRecord.ModelMaxLength).IsRequired();
        builder.Property(r => r.Operation).HasConversion<string>().HasMaxLength(40).IsRequired();
        builder.Property(r => r.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(r => r.ReservedCostUsd).HasPrecision(14, 8);
        builder.Property(r => r.EstimatedCostUsd).HasPrecision(14, 8);
        builder.Property(r => r.FailureKind).HasMaxLength(AiUsageRecord.FailureMaxLength);
        builder.Ignore(r => r.CountedCostUsd);
        // Evaluation runs are never deleted; usage stays linked for cost reporting.
        builder.HasOne<EvaluationRun>().WithMany().HasForeignKey(r => r.EvaluationRunId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(r => r.CreatedAtUtc);
        builder.HasIndex(r => r.Status);
        builder.HasIndex(r => r.EvaluationRunId);
    }
}
