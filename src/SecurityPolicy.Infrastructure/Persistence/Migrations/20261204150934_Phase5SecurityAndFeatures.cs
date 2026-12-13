using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SecurityPolicy.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class Phase5SecurityAndFeatures : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "MalwareScanEngine",
            table: "DocumentVersions",
            type: "character varying(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "MalwareScanStatus",
            table: "DocumentVersions",
            type: "character varying(20)",
            maxLength: 20,
            nullable: false,
            defaultValue: "NotScanned");

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "MalwareScannedAtUtc",
            table: "DocumentVersions",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "DocumentBookmarks",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DocumentBookmarks", x => x.Id);
                table.ForeignKey(
                    name: "FK_DocumentBookmarks_AspNetUsers_UserId",
                    column: x => x.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_DocumentBookmarks_Documents_DocumentId",
                    column: x => x.DocumentId,
                    principalTable: "Documents",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "EvaluationDatasets",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                Purpose = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                DerivedFromId = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LockedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EvaluationDatasets", x => x.Id);
                table.CheckConstraint("CK_EvaluationDatasets_Version", "\"Version\" >= 1");
                table.ForeignKey(
                    name: "FK_EvaluationDatasets_AspNetUsers_CreatedByUserId",
                    column: x => x.CreatedByUserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_EvaluationDatasets_EvaluationDatasets_DerivedFromId",
                    column: x => x.DerivedFromId,
                    principalTable: "EvaluationDatasets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "MfaLoginChallenges",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                SecurityStamp = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                FailedAttempts = table.Column<int>(type: "integer", nullable: false),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MfaLoginChallenges", x => x.Id);
                table.CheckConstraint("CK_MfaLoginChallenges_Attempts", "\"FailedAttempts\" BETWEEN 0 AND 5");
                table.CheckConstraint("CK_MfaLoginChallenges_TokenHash", "\"TokenHash\" ~ '^[0-9a-f]{64}$'");
                table.ForeignKey(
                    name: "FK_MfaLoginChallenges_AspNetUsers_UserId",
                    column: x => x.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "NotificationPreferences",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Category = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                InApp = table.Column<bool>(type: "boolean", nullable: false),
                Email = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_NotificationPreferences", x => new { x.UserId, x.Category });
                table.CheckConstraint("CK_NotificationPreferences_SecurityInApp", "\"Category\" <> 'Security' OR \"InApp\"");
                table.ForeignKey(
                    name: "FK_NotificationPreferences_AspNetUsers_UserId",
                    column: x => x.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "Notifications",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                DocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                AggregationKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                Count = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                ReadAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Notifications", x => x.Id);
                table.CheckConstraint("CK_Notifications_Count", "\"Count\" >= 1");
                table.ForeignKey(
                    name: "FK_Notifications_AspNetUsers_UserId",
                    column: x => x.UserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_Notifications_Documents_DocumentId",
                    column: x => x.DocumentId,
                    principalTable: "Documents",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "EvaluationCases",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DatasetId = table.Column<Guid>(type: "uuid", nullable: false),
                Ordinal = table.Column<int>(type: "integer", nullable: false),
                Question = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                Expected = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                ExpectedDocumentIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                RequiredTerms = table.Column<string[]>(type: "text[]", nullable: false),
                ForbiddenTerms = table.Column<string[]>(type: "text[]", nullable: false),
                Category = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                Language = table.Column<string>(type: "character varying(5)", maxLength: 5, nullable: true),
                Notes = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EvaluationCases", x => x.Id);
                table.ForeignKey(
                    name: "FK_EvaluationCases_EvaluationDatasets_DatasetId",
                    column: x => x.DatasetId,
                    principalTable: "EvaluationDatasets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "EvaluationRuns",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DatasetId = table.Column<Guid>(type: "uuid", nullable: false),
                Label = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                StartedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                TotalCases = table.Column<int>(type: "integer", nullable: false),
                CompletedCases = table.Column<int>(type: "integer", nullable: false),
                CancellationRequested = table.Column<bool>(type: "boolean", nullable: false),
                FailureMessage = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                GenerationModel = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                EmbeddingSpace = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                PipelineVersion = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                Configuration = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                ScopeDocumentCount = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EvaluationRuns", x => x.Id);
                table.CheckConstraint("CK_EvaluationRuns_Progress", "\"CompletedCases\" >= 0 AND \"CompletedCases\" <= \"TotalCases\"");
                table.ForeignKey(
                    name: "FK_EvaluationRuns_AspNetUsers_RequestedByUserId",
                    column: x => x.RequestedByUserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_EvaluationRuns_EvaluationDatasets_DatasetId",
                    column: x => x.DatasetId,
                    principalTable: "EvaluationDatasets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "EvaluationResults",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                RunId = table.Column<Guid>(type: "uuid", nullable: false),
                CaseId = table.Column<Guid>(type: "uuid", nullable: false),
                Ordinal = table.Column<int>(type: "integer", nullable: false),
                ActualStatus = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                Answer = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: true),
                CitedDocumentIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                CitationCount = table.Column<int>(type: "integer", nullable: false),
                RetrievedDocumentIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                OutcomeCorrect = table.Column<bool>(type: "boolean", nullable: true),
                RetrievalHit = table.Column<bool>(type: "boolean", nullable: true),
                CitationPrecision = table.Column<double>(type: "double precision", nullable: true),
                RequiredTermsFound = table.Column<int>(type: "integer", nullable: false),
                RequiredTermsTotal = table.Column<int>(type: "integer", nullable: false),
                ForbiddenTermsFound = table.Column<int>(type: "integer", nullable: false),
                Verdict = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                Error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                LatencyMilliseconds = table.Column<int>(type: "integer", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                HumanVerdict = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                HumanNotes = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                ReviewedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                ReviewedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EvaluationResults", x => x.Id);
                table.CheckConstraint("CK_EvaluationResults_Precision", "\"CitationPrecision\" IS NULL OR (\"CitationPrecision\" >= 0 AND \"CitationPrecision\" <= 1)");
                table.CheckConstraint("CK_EvaluationResults_Terms", "\"RequiredTermsFound\" >= 0 AND \"RequiredTermsFound\" <= \"RequiredTermsTotal\" AND \"ForbiddenTermsFound\" >= 0");
                table.ForeignKey(
                    name: "FK_EvaluationResults_EvaluationCases_CaseId",
                    column: x => x.CaseId,
                    principalTable: "EvaluationCases",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_EvaluationResults_EvaluationRuns_RunId",
                    column: x => x.RunId,
                    principalTable: "EvaluationRuns",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DocumentBookmarks_DocumentId",
            table: "DocumentBookmarks",
            column: "DocumentId");

        migrationBuilder.CreateIndex(
            name: "IX_DocumentBookmarks_UserId_DocumentId",
            table: "DocumentBookmarks",
            columns: new[] { "UserId", "DocumentId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationCases_DatasetId_Ordinal",
            table: "EvaluationCases",
            columns: new[] { "DatasetId", "Ordinal" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationDatasets_CreatedByUserId",
            table: "EvaluationDatasets",
            column: "CreatedByUserId");

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationDatasets_DerivedFromId",
            table: "EvaluationDatasets",
            column: "DerivedFromId");

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationDatasets_Name_Version",
            table: "EvaluationDatasets",
            columns: new[] { "Name", "Version" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationResults_CaseId",
            table: "EvaluationResults",
            column: "CaseId");

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationResults_RunId_CaseId",
            table: "EvaluationResults",
            columns: new[] { "RunId", "CaseId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationResults_RunId_Ordinal",
            table: "EvaluationResults",
            columns: new[] { "RunId", "Ordinal" });

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationRuns_DatasetId",
            table: "EvaluationRuns",
            column: "DatasetId");

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationRuns_RequestedByUserId",
            table: "EvaluationRuns",
            column: "RequestedByUserId");

        migrationBuilder.CreateIndex(
            name: "IX_EvaluationRuns_Status_CreatedAtUtc",
            table: "EvaluationRuns",
            columns: new[] { "Status", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_MfaLoginChallenges_ExpiresAtUtc",
            table: "MfaLoginChallenges",
            column: "ExpiresAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_MfaLoginChallenges_TokenHash",
            table: "MfaLoginChallenges",
            column: "TokenHash",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_MfaLoginChallenges_UserId_CreatedAtUtc",
            table: "MfaLoginChallenges",
            columns: new[] { "UserId", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_Notifications_DocumentId",
            table: "Notifications",
            column: "DocumentId");

        migrationBuilder.CreateIndex(
            name: "IX_Notifications_UnreadPerKey",
            table: "Notifications",
            columns: new[] { "UserId", "AggregationKey" },
            unique: true,
            filter: "\"ReadAtUtc\" IS NULL");

        migrationBuilder.CreateIndex(
            name: "IX_Notifications_UserId_UpdatedAtUtc",
            table: "Notifications",
            columns: new[] { "UserId", "UpdatedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "DocumentBookmarks");

        migrationBuilder.DropTable(
            name: "EvaluationResults");

        migrationBuilder.DropTable(
            name: "MfaLoginChallenges");

        migrationBuilder.DropTable(
            name: "NotificationPreferences");

        migrationBuilder.DropTable(
            name: "Notifications");

        migrationBuilder.DropTable(
            name: "EvaluationCases");

        migrationBuilder.DropTable(
            name: "EvaluationRuns");

        migrationBuilder.DropTable(
            name: "EvaluationDatasets");

        migrationBuilder.DropColumn(
            name: "MalwareScanEngine",
            table: "DocumentVersions");

        migrationBuilder.DropColumn(
            name: "MalwareScanStatus",
            table: "DocumentVersions");

        migrationBuilder.DropColumn(
            name: "MalwareScannedAtUtc",
            table: "DocumentVersions");
    }
}
