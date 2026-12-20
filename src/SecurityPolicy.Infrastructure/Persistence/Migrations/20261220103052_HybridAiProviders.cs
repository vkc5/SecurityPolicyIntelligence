using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SecurityPolicy.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class HybridAiProviders : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<decimal>(
            name: "EstimatedMaximumCostUsd",
            table: "EvaluationRuns",
            type: "numeric(14,8)",
            precision: 14,
            scale: 8,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "GenerationProvider",
            table: "EvaluationRuns",
            type: "character varying(40)",
            maxLength: 40,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RequestedGeneration",
            table: "EvaluationRuns",
            type: "character varying(4000)",
            maxLength: 4000,
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "GenerationFallback",
            table: "ConversationMessages",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "GenerationProvider",
            table: "ConversationMessages",
            type: "character varying(40)",
            maxLength: 40,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "AiProviderSettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "integer", nullable: false),
                Mode = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                DeepSeekModel = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                ThinkingEnabled = table.Column<bool>(type: "boolean", nullable: false),
                MaximumOutputTokens = table.Column<int>(type: "integer", nullable: false),
                TimeoutSeconds = table.Column<int>(type: "integer", nullable: false),
                FallbackToLocal = table.Column<bool>(type: "boolean", nullable: false),
                SpendingLimitUsd = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                CacheHitPeakPerMillion = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                CacheHitOffPeakPerMillion = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                CacheMissPeakPerMillion = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                CacheMissOffPeakPerMillion = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                OutputPeakPerMillion = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                OutputOffPeakPerMillion = table.Column<decimal>(type: "numeric(12,6)", precision: 12, scale: 6, nullable: false),
                AlwaysUsePeakPricing = table.Column<bool>(type: "boolean", nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                LastOllamaSuccessAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastDeepSeekSuccessAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastDeepSeekCheckAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastDeepSeekCheckMessage = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AiProviderSettings", x => x.Id);
                table.CheckConstraint("CK_AiProviderSettings_Limits", "\"MaximumOutputTokens\" BETWEEN 256 AND 16384 AND \"TimeoutSeconds\" BETWEEN 10 AND 600 AND \"SpendingLimitUsd\" >= 0");
                table.CheckConstraint("CK_AiProviderSettings_Prices", "\"CacheHitPeakPerMillion\" >= 0 AND \"CacheHitOffPeakPerMillion\" >= 0 AND \"CacheMissPeakPerMillion\" >= 0 AND \"CacheMissOffPeakPerMillion\" >= 0 AND \"OutputPeakPerMillion\" >= 0 AND \"OutputOffPeakPerMillion\" >= 0");
                table.CheckConstraint("CK_AiProviderSettings_Singleton", "\"Id\" = 1");
                table.ForeignKey(
                    name: "FK_AiProviderSettings_AspNetUsers_UpdatedByUserId",
                    column: x => x.UpdatedByUserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "AiUsageRecords",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                Model = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                Operation = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                Thinking = table.Column<bool>(type: "boolean", nullable: false),
                Attempt = table.Column<int>(type: "integer", nullable: false),
                Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                ReservedCostUsd = table.Column<decimal>(type: "numeric(14,8)", precision: 14, scale: 8, nullable: false),
                EstimatedCostUsd = table.Column<decimal>(type: "numeric(14,8)", precision: 14, scale: 8, nullable: true),
                InputTokens = table.Column<int>(type: "integer", nullable: true),
                OutputTokens = table.Column<int>(type: "integer", nullable: true),
                CacheHitTokens = table.Column<int>(type: "integer", nullable: true),
                CacheMissTokens = table.Column<int>(type: "integer", nullable: true),
                ReasoningTokens = table.Column<int>(type: "integer", nullable: true),
                UsageReported = table.Column<bool>(type: "boolean", nullable: false),
                PeakPricing = table.Column<bool>(type: "boolean", nullable: false),
                DurationMilliseconds = table.Column<int>(type: "integer", nullable: true),
                FailureKind = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                EvaluationRunId = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AiUsageRecords", x => x.Id);
                table.CheckConstraint("CK_AiUsageRecords_Attempt", "\"Attempt\" >= 1");
                table.CheckConstraint("CK_AiUsageRecords_Costs", "\"ReservedCostUsd\" >= 0 AND (\"EstimatedCostUsd\" IS NULL OR \"EstimatedCostUsd\" >= 0)");
                table.ForeignKey(
                    name: "FK_AiUsageRecords_EvaluationRuns_EvaluationRunId",
                    column: x => x.EvaluationRunId,
                    principalTable: "EvaluationRuns",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AiProviderSettings_UpdatedByUserId",
            table: "AiProviderSettings",
            column: "UpdatedByUserId");

        migrationBuilder.CreateIndex(
            name: "IX_AiUsageRecords_CreatedAtUtc",
            table: "AiUsageRecords",
            column: "CreatedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_AiUsageRecords_EvaluationRunId",
            table: "AiUsageRecords",
            column: "EvaluationRunId");

        migrationBuilder.CreateIndex(
            name: "IX_AiUsageRecords_Status",
            table: "AiUsageRecords",
            column: "Status");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "AiProviderSettings");

        migrationBuilder.DropTable(
            name: "AiUsageRecords");

        migrationBuilder.DropColumn(
            name: "EstimatedMaximumCostUsd",
            table: "EvaluationRuns");

        migrationBuilder.DropColumn(
            name: "GenerationProvider",
            table: "EvaluationRuns");

        migrationBuilder.DropColumn(
            name: "RequestedGeneration",
            table: "EvaluationRuns");

        migrationBuilder.DropColumn(
            name: "GenerationFallback",
            table: "ConversationMessages");

        migrationBuilder.DropColumn(
            name: "GenerationProvider",
            table: "ConversationMessages");
    }
}
