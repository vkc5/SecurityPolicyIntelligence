using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SecurityPolicy.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class Phase3DocumentProcessing : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddUniqueConstraint(
            name: "AK_DocumentVersions_Id_DocumentId",
            table: "DocumentVersions",
            columns: new[] { "Id", "DocumentId" });

        migrationBuilder.CreateTable(
            name: "DocumentProcessingJobs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<int>(type: "integer", nullable: false),
                Trigger = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Stage = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                AttemptCount = table.Column<int>(type: "integer", nullable: false),
                MaximumAttempts = table.Column<int>(type: "integer", nullable: false),
                PipelineVersion = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                AvailableAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                StartedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LastAttemptAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LeaseExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                WorkerIdentifier = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                FailureCode = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                SafeFailureMessage = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                ResultId = table.Column<Guid>(type: "uuid", nullable: true),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DocumentProcessingJobs", x => x.Id);
                table.CheckConstraint("CK_DocumentProcessingJobs_Attempts", "\"MaximumAttempts\" BETWEEN 1 AND 20 AND \"AttemptCount\" >= 0 AND \"AttemptCount\" <= \"MaximumAttempts\"");
                table.CheckConstraint("CK_DocumentProcessingJobs_CompletedHasResult", "\"Status\" <> 'Completed' OR \"ResultId\" IS NOT NULL");
                table.CheckConstraint("CK_DocumentProcessingJobs_Generation_Positive", "\"Generation\" > 0");
                table.CheckConstraint("CK_DocumentProcessingJobs_ProcessingHasLease", "\"Status\" <> 'Processing' OR (\"LeaseToken\" IS NOT NULL AND \"LeaseExpiresAtUtc\" IS NOT NULL)");
                table.ForeignKey(
                    name: "FK_DocumentProcessingJobs_DocumentVersions_DocumentVersionId_D~",
                    columns: x => new { x.DocumentVersionId, x.DocumentId },
                    principalTable: "DocumentVersions",
                    principalColumns: new[] { "Id", "DocumentId" },
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "DocumentProcessingResults",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<int>(type: "integer", nullable: false),
                PipelineVersion = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                ExtractionEngine = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                ExtractionEngineVersion = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                PageCount = table.Column<int>(type: "integer", nullable: true),
                CharacterCount = table.Column<int>(type: "integer", nullable: false),
                EstimatedTokenCount = table.Column<int>(type: "integer", nullable: false),
                ContentBlockCount = table.Column<int>(type: "integer", nullable: false),
                ChunkCount = table.Column<int>(type: "integer", nullable: false),
                Warnings = table.Column<string[]>(type: "text[]", nullable: false),
                PagesRequiringOcr = table.Column<int[]>(type: "integer[]", nullable: false),
                IsActive = table.Column<bool>(type: "boolean", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                SupersededAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DocumentProcessingResults", x => x.Id);
                table.UniqueConstraint("AK_DocumentProcessingResults_Id_DocumentVersionId_DocumentId", x => new { x.Id, x.DocumentVersionId, x.DocumentId });
                table.CheckConstraint("CK_DocumentProcessingResults_ActiveNotSuperseded", "NOT \"IsActive\" OR \"SupersededAtUtc\" IS NULL");
                table.CheckConstraint("CK_DocumentProcessingResults_Counts", "\"CharacterCount\" >= 0 AND \"EstimatedTokenCount\" >= 0 AND \"ContentBlockCount\" >= 0 AND \"ChunkCount\" >= 0 AND (\"PageCount\" IS NULL OR \"PageCount\" >= 0)");
                table.CheckConstraint("CK_DocumentProcessingResults_Generation_Positive", "\"Generation\" > 0");
                table.ForeignKey(
                    name: "FK_DocumentProcessingResults_DocumentProcessingJobs_JobId",
                    column: x => x.JobId,
                    principalTable: "DocumentProcessingJobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_DocumentProcessingResults_DocumentVersions_DocumentVersionI~",
                    columns: x => new { x.DocumentVersionId, x.DocumentId },
                    principalTable: "DocumentVersions",
                    principalColumns: new[] { "Id", "DocumentId" },
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "DocumentChunks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ResultId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<int>(type: "integer", nullable: false),
                ChunkIndex = table.Column<int>(type: "integer", nullable: false),
                Text = table.Column<string>(type: "text", nullable: false),
                CharacterCount = table.Column<int>(type: "integer", nullable: false),
                EstimatedTokenCount = table.Column<int>(type: "integer", nullable: false),
                SectionHeading = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                HeadingPath = table.Column<string[]>(type: "text[]", nullable: false),
                StartPage = table.Column<int>(type: "integer", nullable: true),
                EndPage = table.Column<int>(type: "integer", nullable: true),
                FirstBlockIndex = table.Column<int>(type: "integer", nullable: false),
                LastBlockIndex = table.Column<int>(type: "integer", nullable: false),
                FirstParagraphIndex = table.Column<int>(type: "integer", nullable: true),
                LastParagraphIndex = table.Column<int>(type: "integer", nullable: true),
                StartOffset = table.Column<int>(type: "integer", nullable: false),
                EndOffset = table.Column<int>(type: "integer", nullable: false),
                ContentHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                PipelineVersion = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DocumentChunks", x => x.Id);
                table.CheckConstraint("CK_DocumentChunks_Blocks", "\"FirstBlockIndex\" >= 0 AND \"LastBlockIndex\" >= \"FirstBlockIndex\"");
                table.CheckConstraint("CK_DocumentChunks_ContentHash", "\"ContentHash\" ~ '^[0-9a-f]{64}$'");
                table.CheckConstraint("CK_DocumentChunks_Offsets", "\"StartOffset\" >= 0 AND \"EndOffset\" > \"StartOffset\"");
                table.CheckConstraint("CK_DocumentChunks_Pages", "(\"StartPage\" IS NULL AND \"EndPage\" IS NULL) OR (\"StartPage\" > 0 AND \"EndPage\" >= \"StartPage\")");
                table.CheckConstraint("CK_DocumentChunks_Text", "\"CharacterCount\" > 0 AND length(\"Text\") = \"CharacterCount\"");
                table.CheckConstraint("CK_DocumentChunks_Tokens", "\"EstimatedTokenCount\" >= 0");
                table.ForeignKey(
                    name: "FK_DocumentChunks_DocumentProcessingResults_ResultId_DocumentV~",
                    columns: x => new { x.ResultId, x.DocumentVersionId, x.DocumentId },
                    principalTable: "DocumentProcessingResults",
                    principalColumns: new[] { "Id", "DocumentVersionId", "DocumentId" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "ExtractedContentBlocks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ResultId = table.Column<Guid>(type: "uuid", nullable: false),
                BlockIndex = table.Column<int>(type: "integer", nullable: false),
                BlockType = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Text = table.Column<string>(type: "text", nullable: false),
                PageNumber = table.Column<int>(type: "integer", nullable: true),
                HeadingLevel = table.Column<int>(type: "integer", nullable: true),
                SectionHeading = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                HeadingPath = table.Column<string[]>(type: "text[]", nullable: false),
                ParagraphIndex = table.Column<int>(type: "integer", nullable: true),
                TableIndex = table.Column<int>(type: "integer", nullable: true),
                RowIndex = table.Column<int>(type: "integer", nullable: true),
                StartOffset = table.Column<int>(type: "integer", nullable: false),
                EndOffset = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ExtractedContentBlocks", x => x.Id);
                table.CheckConstraint("CK_ExtractedContentBlocks_Indexes", "\"BlockIndex\" >= 0 AND (\"PageNumber\" IS NULL OR \"PageNumber\" > 0) AND (\"HeadingLevel\" IS NULL OR \"HeadingLevel\" BETWEEN 1 AND 9)");
                table.CheckConstraint("CK_ExtractedContentBlocks_Offsets", "\"StartOffset\" >= 0 AND \"EndOffset\" > \"StartOffset\"");
                table.CheckConstraint("CK_ExtractedContentBlocks_Text_NotEmpty", "length(\"Text\") > 0");
                table.ForeignKey(
                    name: "FK_ExtractedContentBlocks_DocumentProcessingResults_ResultId",
                    column: x => x.ResultId,
                    principalTable: "DocumentProcessingResults",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentChunks_DocumentId",
            table: "DocumentChunks",
            column: "DocumentId");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentChunks_DocumentVersionId_Generation",
            table: "DocumentChunks",
            columns: new[] { "DocumentVersionId", "Generation" });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentChunks_ResultId_ChunkIndex",
            table: "DocumentChunks",
            columns: new[] { "ResultId", "ChunkIndex" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_DocumentChunks_ResultId_DocumentVersionId_DocumentId",
            table: "DocumentChunks",
            columns: new[] { "ResultId", "DocumentVersionId", "DocumentId" });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingJobs_ActivePerVersion",
            table: "DocumentProcessingJobs",
            column: "DocumentVersionId",
            unique: true,
            filter: "\"Status\" IN ('Pending', 'Processing')");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingJobs_Claim",
            table: "DocumentProcessingJobs",
            columns: new[] { "AvailableAtUtc", "CreatedAtUtc" },
            filter: "\"Status\" = 'Pending'");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingJobs_DocumentId",
            table: "DocumentProcessingJobs",
            column: "DocumentId");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingJobs_DocumentVersionId_DocumentId",
            table: "DocumentProcessingJobs",
            columns: new[] { "DocumentVersionId", "DocumentId" });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingJobs_DocumentVersionId_Generation",
            table: "DocumentProcessingJobs",
            columns: new[] { "DocumentVersionId", "Generation" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingJobs_Lease",
            table: "DocumentProcessingJobs",
            column: "LeaseExpiresAtUtc",
            filter: "\"Status\" = 'Processing'");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingJobs_Status_UpdatedAtUtc",
            table: "DocumentProcessingJobs",
            columns: new[] { "Status", "UpdatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingResults_ActivePerVersion",
            table: "DocumentProcessingResults",
            column: "DocumentVersionId",
            unique: true,
            filter: "\"IsActive\"");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingResults_DocumentId",
            table: "DocumentProcessingResults",
            column: "DocumentId");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingResults_DocumentVersionId_DocumentId",
            table: "DocumentProcessingResults",
            columns: new[] { "DocumentVersionId", "DocumentId" });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingResults_DocumentVersionId_Generation",
            table: "DocumentProcessingResults",
            columns: new[] { "DocumentVersionId", "Generation" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_DocumentProcessingResults_JobId",
            table: "DocumentProcessingResults",
            column: "JobId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ExtractedContentBlocks_ResultId_BlockIndex",
            table: "ExtractedContentBlocks",
            columns: new[] { "ResultId", "BlockIndex" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DocumentChunks");

        migrationBuilder.DropTable(
            name: "ExtractedContentBlocks");

        migrationBuilder.DropTable(
            name: "DocumentProcessingResults");

        migrationBuilder.DropTable(
            name: "DocumentProcessingJobs");

        migrationBuilder.DropUniqueConstraint(
            name: "AK_DocumentVersions_Id_DocumentId",
            table: "DocumentVersions");
    }
}
