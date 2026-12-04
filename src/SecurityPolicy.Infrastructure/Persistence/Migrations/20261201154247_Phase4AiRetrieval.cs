using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace SecurityPolicy.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class Phase4AiRetrieval : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterDatabase()
            .Annotation("Npgsql:PostgresExtension:pg_trgm", ",,")
            .Annotation("Npgsql:PostgresExtension:vector", ",,");

        migrationBuilder.CreateTable(
            name: "Conversations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                OwnerUserId = table.Column<Guid>(type: "uuid", nullable: false),
                Title = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                LastActivityAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                MessageCount = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Conversations", x => x.Id);
                table.CheckConstraint("CK_Conversations_Title", "length(\"Title\") > 0");
                table.ForeignKey(
                    name: "FK_Conversations_AspNetUsers_OwnerUserId",
                    column: x => x.OwnerUserId,
                    principalTable: "AspNetUsers",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "EmbeddingJobs",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                ResultId = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<int>(type: "integer", nullable: false),
                EmbeddingSpace = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                Trigger = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                AttemptCount = table.Column<int>(type: "integer", nullable: false),
                MaximumAttempts = table.Column<int>(type: "integer", nullable: false),
                ChunkCount = table.Column<int>(type: "integer", nullable: false),
                EmbeddedCount = table.Column<int>(type: "integer", nullable: false),
                ReusedCount = table.Column<int>(type: "integer", nullable: false),
                InputTokenCount = table.Column<long>(type: "bigint", nullable: false),
                ContextFingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                RequestedByUserId = table.Column<Guid>(type: "uuid", nullable: true),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                AvailableAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                StartedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CompletedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LeaseExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                WorkerIdentifier = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                FailureCode = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                SafeFailureMessage = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                UpdatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EmbeddingJobs", x => x.Id);
                table.CheckConstraint("CK_EmbeddingJobs_Attempts", "\"MaximumAttempts\" BETWEEN 1 AND 20 AND \"AttemptCount\" >= 0 AND \"AttemptCount\" <= \"MaximumAttempts\"");
                table.CheckConstraint("CK_EmbeddingJobs_CompletedIsComplete", "\"Status\" <> 'Completed' OR (\"EmbeddedCount\" = \"ChunkCount\" AND \"ContextFingerprint\" ~ '^[0-9a-f]{64}$')");
                table.CheckConstraint("CK_EmbeddingJobs_Counts", "\"ChunkCount\" >= 0 AND \"EmbeddedCount\" >= 0 AND \"EmbeddedCount\" <= \"ChunkCount\" AND \"ReusedCount\" >= 0 AND \"InputTokenCount\" >= 0");
                table.CheckConstraint("CK_EmbeddingJobs_RunningHasLease", "\"Status\" <> 'Running' OR (\"LeaseToken\" IS NOT NULL AND \"LeaseExpiresAtUtc\" IS NOT NULL)");
                table.ForeignKey(
                    name: "FK_EmbeddingJobs_DocumentProcessingResults_ResultId_DocumentVe~",
                    columns: x => new { x.ResultId, x.DocumentVersionId, x.DocumentId },
                    principalTable: "DocumentProcessingResults",
                    principalColumns: new[] { "Id", "DocumentVersionId", "DocumentId" },
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "ConversationMessages",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ConversationId = table.Column<Guid>(type: "uuid", nullable: false),
                Sequence = table.Column<int>(type: "integer", nullable: false),
                Role = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                Content = table.Column<string>(type: "text", nullable: false),
                PartsJson = table.Column<string>(type: "jsonb", nullable: true),
                GenerationModel = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                EmbeddingSpace = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                RetrievalMilliseconds = table.Column<int>(type: "integer", nullable: true),
                GenerationMilliseconds = table.Column<int>(type: "integer", nullable: true),
                PromptTokens = table.Column<int>(type: "integer", nullable: true),
                CompletionTokens = table.Column<int>(type: "integer", nullable: true),
                ValidationAttempts = table.Column<int>(type: "integer", nullable: true),
                Feedback = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ConversationMessages", x => x.Id);
                table.CheckConstraint("CK_ConversationMessages_Sequence", "\"Sequence\" > 0");
                table.CheckConstraint("CK_ConversationMessages_StatusForAnswers", "(\"Role\" = 'User' AND \"Status\" IS NULL) OR (\"Role\" = 'Assistant' AND \"Status\" IS NOT NULL)");
                table.ForeignKey(
                    name: "FK_ConversationMessages_Conversations_ConversationId",
                    column: x => x.ConversationId,
                    principalTable: "Conversations",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "ChunkEmbeddings",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ChunkId = table.Column<Guid>(type: "uuid", nullable: false),
                ResultId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<int>(type: "integer", nullable: false),
                EmbeddingSpace = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                Dimensions = table.Column<int>(type: "integer", nullable: false),
                Vector = table.Column<Vector>(type: "vector", nullable: false),
                ContentHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                ContextHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                InputHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                InputTokenCount = table.Column<int>(type: "integer", nullable: true),
                JobId = table.Column<Guid>(type: "uuid", nullable: false),
                CreatedAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ChunkEmbeddings", x => x.Id);
                table.CheckConstraint("CK_ChunkEmbeddings_Dimensions", "\"Dimensions\" > 0 AND vector_dims(\"Vector\") = \"Dimensions\"");
                table.CheckConstraint("CK_ChunkEmbeddings_Hashes", "\"ContentHash\" ~ '^[0-9a-f]{64}$' AND \"ContextHash\" ~ '^[0-9a-f]{64}$' AND \"InputHash\" ~ '^[0-9a-f]{64}$'");
                table.CheckConstraint("CK_ChunkEmbeddings_Tokens", "\"InputTokenCount\" IS NULL OR \"InputTokenCount\" > 0");
                table.ForeignKey(
                    name: "FK_ChunkEmbeddings_DocumentChunks_ChunkId",
                    column: x => x.ChunkId,
                    principalTable: "DocumentChunks",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_ChunkEmbeddings_DocumentProcessingResults_ResultId_Document~",
                    columns: x => new { x.ResultId, x.DocumentVersionId, x.DocumentId },
                    principalTable: "DocumentProcessingResults",
                    principalColumns: new[] { "Id", "DocumentVersionId", "DocumentId" },
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_ChunkEmbeddings_EmbeddingJobs_JobId",
                    column: x => x.JobId,
                    principalTable: "EmbeddingJobs",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "MessageCitations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                MessageId = table.Column<Guid>(type: "uuid", nullable: false),
                Label = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                Ordinal = table.Column<int>(type: "integer", nullable: false),
                ChunkId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                DocumentVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                ResultId = table.Column<Guid>(type: "uuid", nullable: false),
                Generation = table.Column<int>(type: "integer", nullable: false),
                StartOffset = table.Column<int>(type: "integer", nullable: false),
                EndOffset = table.Column<int>(type: "integer", nullable: false),
                ContentHash = table.Column<string>(type: "character(64)", fixedLength: true, maxLength: 64, nullable: false),
                SupportVerified = table.Column<bool>(type: "boolean", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MessageCitations", x => x.Id);
                table.CheckConstraint("CK_MessageCitations_ContentHash", "\"ContentHash\" ~ '^[0-9a-f]{64}$'");
                table.CheckConstraint("CK_MessageCitations_Label", "\"Label\" ~ '^S[0-9]{1,3}$'");
                table.CheckConstraint("CK_MessageCitations_Offsets", "\"StartOffset\" >= 0 AND \"EndOffset\" > \"StartOffset\"");
                table.ForeignKey(
                    name: "FK_MessageCitations_ConversationMessages_MessageId",
                    column: x => x.MessageId,
                    principalTable: "ConversationMessages",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_MessageCitations_DocumentChunks_ChunkId",
                    column: x => x.ChunkId,
                    principalTable: "DocumentChunks",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ChunkEmbeddings_ChunkId_EmbeddingSpace",
            table: "ChunkEmbeddings",
            columns: new[] { "ChunkId", "EmbeddingSpace" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ChunkEmbeddings_EmbeddingSpace_InputHash",
            table: "ChunkEmbeddings",
            columns: new[] { "EmbeddingSpace", "InputHash" });

        migrationBuilder.CreateIndex(
            name: "IX_ChunkEmbeddings_JobId",
            table: "ChunkEmbeddings",
            column: "JobId");

        migrationBuilder.CreateIndex(
            name: "IX_ChunkEmbeddings_ResultId_DocumentVersionId_DocumentId",
            table: "ChunkEmbeddings",
            columns: new[] { "ResultId", "DocumentVersionId", "DocumentId" });

        migrationBuilder.CreateIndex(
            name: "IX_ChunkEmbeddings_ResultId_EmbeddingSpace",
            table: "ChunkEmbeddings",
            columns: new[] { "ResultId", "EmbeddingSpace" });

        migrationBuilder.CreateIndex(
            name: "IX_ConversationMessages_ConversationId_Sequence",
            table: "ConversationMessages",
            columns: new[] { "ConversationId", "Sequence" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Conversations_LastActivityAtUtc",
            table: "Conversations",
            column: "LastActivityAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_Conversations_OwnerUserId_LastActivityAtUtc",
            table: "Conversations",
            columns: new[] { "OwnerUserId", "LastActivityAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_EmbeddingJobs_ActivePerResult",
            table: "EmbeddingJobs",
            columns: new[] { "ResultId", "EmbeddingSpace" },
            unique: true,
            filter: "\"Status\" IN ('Pending', 'Running')");

        migrationBuilder.CreateIndex(
            name: "IX_EmbeddingJobs_Claim",
            table: "EmbeddingJobs",
            columns: new[] { "AvailableAtUtc", "CreatedAtUtc" },
            filter: "\"Status\" = 'Pending'");

        migrationBuilder.CreateIndex(
            name: "IX_EmbeddingJobs_DocumentId",
            table: "EmbeddingJobs",
            column: "DocumentId");

        migrationBuilder.CreateIndex(
            name: "IX_EmbeddingJobs_Lease",
            table: "EmbeddingJobs",
            column: "LeaseExpiresAtUtc",
            filter: "\"Status\" = 'Running'");

        migrationBuilder.CreateIndex(
            name: "IX_EmbeddingJobs_ResultId_DocumentVersionId_DocumentId",
            table: "EmbeddingJobs",
            columns: new[] { "ResultId", "DocumentVersionId", "DocumentId" });

        migrationBuilder.CreateIndex(
            name: "IX_EmbeddingJobs_ResultId_EmbeddingSpace_CreatedAtUtc",
            table: "EmbeddingJobs",
            columns: new[] { "ResultId", "EmbeddingSpace", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_EmbeddingJobs_Status_CreatedAtUtc",
            table: "EmbeddingJobs",
            columns: new[] { "Status", "CreatedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_MessageCitations_ChunkId",
            table: "MessageCitations",
            column: "ChunkId");

        migrationBuilder.CreateIndex(
            name: "IX_MessageCitations_DocumentId",
            table: "MessageCitations",
            column: "DocumentId");

        migrationBuilder.CreateIndex(
            name: "IX_MessageCitations_MessageId_Label",
            table: "MessageCitations",
            columns: new[] { "MessageId", "Label" },
            unique: true);

        // ---- Raw SQL (not expressible in the EF model) ----
        // Approximate nearest-neighbour index for the default embedding space (BGE-M3, 1024 dimensions, cosine).
        // Partial and cast per space: vectors of other spaces/dimensions are never indexed or compared together.
        // Other spaces use exact search until an equivalent index is added (see docs/architecture/embedding-indexing.md).
        migrationBuilder.Sql("""
            CREATE INDEX "IX_ChunkEmbeddings_Hnsw_ollama_bge_m3_1024" ON "ChunkEmbeddings"
            USING hnsw (("Vector"::vector(1024)) vector_cosine_ops) WITH (m = 16, ef_construction = 64)
            WHERE "EmbeddingSpace" = 'ollama/bge-m3/1024';
            """);

        // Full-text search over chunk text (English stemming + Arabic stemming), stored once per chunk. The column is
        // generated by PostgreSQL from the chunk text (never written by the application; the chunk text is unchanged).
        // Additive: existing rows are filled when the column is added. Must match PostgresSearchIndex.SearchVectorExpression.
        migrationBuilder.Sql("""
            ALTER TABLE "DocumentChunks" ADD COLUMN "SearchVector" tsvector
                GENERATED ALWAYS AS (to_tsvector('english'::regconfig, "Text") || to_tsvector('arabic'::regconfig, "Text")) STORED;
            CREATE INDEX "IX_DocumentChunks_SearchVector" ON "DocumentChunks" USING gin ("SearchVector");
            """);

        // Trigram index: accelerates the bounded regular expressions used for exact identifier matching.
        migrationBuilder.Sql("""
            CREATE INDEX "IX_DocumentChunks_Text_Trigram" ON "DocumentChunks" USING gin ("Text" gin_trgm_ops);
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_DocumentChunks_Text_Trigram";""");
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_DocumentChunks_SearchVector";""");
        migrationBuilder.Sql("""ALTER TABLE "DocumentChunks" DROP COLUMN IF EXISTS "SearchVector";""");

        migrationBuilder.DropTable(
            name: "ChunkEmbeddings");

        migrationBuilder.DropTable(
            name: "MessageCitations");

        migrationBuilder.DropTable(
            name: "EmbeddingJobs");

        migrationBuilder.DropTable(
            name: "ConversationMessages");

        migrationBuilder.DropTable(
            name: "Conversations");

        migrationBuilder.AlterDatabase()
            .OldAnnotation("Npgsql:PostgresExtension:pg_trgm", ",,")
            .OldAnnotation("Npgsql:PostgresExtension:vector", ",,");
    }
}
