using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SecurityPolicy.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class Phase3RefinementStructure : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsTableHeader",
            table: "ExtractedContentBlocks",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "DeclaredIdentifier",
            table: "DocumentProcessingResults",
            type: "character varying(100)",
            maxLength: 100,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DeclaredVersion",
            table: "DocumentProcessingResults",
            type: "character varying(50)",
            maxLength: 50,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DetectedTitle",
            table: "DocumentProcessingResults",
            type: "character varying(300)",
            maxLength: 300,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Structure",
            table: "DocumentChunks",
            type: "jsonb",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "IsTableHeader",
            table: "ExtractedContentBlocks");

        migrationBuilder.DropColumn(
            name: "DeclaredIdentifier",
            table: "DocumentProcessingResults");

        migrationBuilder.DropColumn(
            name: "DeclaredVersion",
            table: "DocumentProcessingResults");

        migrationBuilder.DropColumn(
            name: "DetectedTitle",
            table: "DocumentProcessingResults");

        migrationBuilder.DropColumn(
            name: "Structure",
            table: "DocumentChunks");
    }
}
