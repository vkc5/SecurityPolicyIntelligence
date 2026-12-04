using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SecurityPolicy.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class Phase4PublicationIdentifiersAndOcr : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<double>(
            name: "OcrConfidence",
            table: "ExtractedContentBlocks",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddColumn<string[]>(
            name: "AlternativeIdentifiers",
            table: "Documents",
            type: "text[]",
            nullable: false,
            defaultValueSql: "'{}'::text[]");

        migrationBuilder.AddColumn<string>(
            name: "PublicationIdentifier",
            table: "Documents",
            type: "character varying(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "OcrEngine",
            table: "DocumentProcessingResults",
            type: "character varying(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "OcrMeanConfidence",
            table: "DocumentProcessingResults",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "OcrMilliseconds",
            table: "DocumentProcessingResults",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<int[]>(
            name: "OcrPages",
            table: "DocumentProcessingResults",
            type: "integer[]",
            nullable: false,
            defaultValueSql: "'{}'::integer[]");

        migrationBuilder.AddColumn<string>(
            name: "OcrStatus",
            table: "DocumentProcessingResults",
            type: "character varying(20)",
            maxLength: 20,
            nullable: false,
            defaultValue: "NotRequired");

        migrationBuilder.AddColumn<double>(
            name: "OcrConfidence",
            table: "DocumentChunks",
            type: "double precision",
            nullable: true);

        migrationBuilder.AddCheckConstraint(
            name: "CK_ExtractedContentBlocks_OcrConfidence",
            table: "ExtractedContentBlocks",
            sql: "\"OcrConfidence\" IS NULL OR \"OcrConfidence\" BETWEEN 0 AND 100");

        migrationBuilder.AddCheckConstraint(
            name: "CK_Documents_AlternativeIdentifiers",
            table: "Documents",
            sql: "cardinality(\"AlternativeIdentifiers\") <= 10 AND (\"PublicationIdentifier\" IS NOT NULL OR cardinality(\"AlternativeIdentifiers\") = 0)");

        migrationBuilder.AddCheckConstraint(
            name: "CK_Documents_PublicationIdentifier_NotBlank",
            table: "Documents",
            sql: "\"PublicationIdentifier\" IS NULL OR length(btrim(\"PublicationIdentifier\")) > 0");

        migrationBuilder.AddCheckConstraint(
            name: "CK_DocumentProcessingResults_OcrConfidence",
            table: "DocumentProcessingResults",
            sql: "\"OcrMeanConfidence\" IS NULL OR \"OcrMeanConfidence\" BETWEEN 0 AND 100");

        migrationBuilder.AddCheckConstraint(
            name: "CK_DocumentChunks_OcrConfidence",
            table: "DocumentChunks",
            sql: "\"OcrConfidence\" IS NULL OR \"OcrConfidence\" BETWEEN 0 AND 100");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "CK_ExtractedContentBlocks_OcrConfidence",
            table: "ExtractedContentBlocks");

        migrationBuilder.DropCheckConstraint(
            name: "CK_Documents_AlternativeIdentifiers",
            table: "Documents");

        migrationBuilder.DropCheckConstraint(
            name: "CK_Documents_PublicationIdentifier_NotBlank",
            table: "Documents");

        migrationBuilder.DropCheckConstraint(
            name: "CK_DocumentProcessingResults_OcrConfidence",
            table: "DocumentProcessingResults");

        migrationBuilder.DropCheckConstraint(
            name: "CK_DocumentChunks_OcrConfidence",
            table: "DocumentChunks");

        migrationBuilder.DropColumn(
            name: "OcrConfidence",
            table: "ExtractedContentBlocks");

        migrationBuilder.DropColumn(
            name: "AlternativeIdentifiers",
            table: "Documents");

        migrationBuilder.DropColumn(
            name: "PublicationIdentifier",
            table: "Documents");

        migrationBuilder.DropColumn(
            name: "OcrEngine",
            table: "DocumentProcessingResults");

        migrationBuilder.DropColumn(
            name: "OcrMeanConfidence",
            table: "DocumentProcessingResults");

        migrationBuilder.DropColumn(
            name: "OcrMilliseconds",
            table: "DocumentProcessingResults");

        migrationBuilder.DropColumn(
            name: "OcrPages",
            table: "DocumentProcessingResults");

        migrationBuilder.DropColumn(
            name: "OcrStatus",
            table: "DocumentProcessingResults");

        migrationBuilder.DropColumn(
            name: "OcrConfidence",
            table: "DocumentChunks");
    }
}
