using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SecurityPolicy.Domain.Audit;
using SecurityPolicy.Domain.Documents;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Infrastructure.Persistence.Configurations;

public sealed class DocumentCategoryConfiguration : IEntityTypeConfiguration<DocumentCategory>
{
    public void Configure(EntityTypeBuilder<DocumentCategory> builder)
    {
        builder.ToTable("DocumentCategories", table =>
            table.HasCheckConstraint("CK_DocumentCategories_Name_NotBlank", "length(btrim(\"Name\")) > 0"));
        builder.HasKey(c => c.Id);
        builder.Property(c => c.Id).ValueGeneratedNever();
        builder.Property(c => c.Name).HasMaxLength(DocumentCategory.NameMaxLength).IsRequired();
        builder.Property(c => c.NormalizedName).HasMaxLength(DocumentCategory.NameMaxLength).IsRequired();
        builder.Property(c => c.Description).HasMaxLength(DocumentCategory.DescriptionMaxLength);
        builder.HasIndex(c => c.NormalizedName).IsUnique();
    }
}

public sealed class DocumentConfiguration : IEntityTypeConfiguration<Document>
{
    public void Configure(EntityTypeBuilder<Document> builder)
    {
        builder.ToTable("Documents", table =>
        {
            table.HasCheckConstraint("CK_Documents_Title_NotBlank", "length(btrim(\"Title\")) > 0");
            table.HasCheckConstraint("CK_Documents_PublicationIdentifier_NotBlank",
                "\"PublicationIdentifier\" IS NULL OR length(btrim(\"PublicationIdentifier\")) > 0");
            table.HasCheckConstraint("CK_Documents_AlternativeIdentifiers",
                $"cardinality(\"AlternativeIdentifiers\") <= {Document.MaximumAlternativeIdentifiers} AND (\"PublicationIdentifier\" IS NOT NULL OR cardinality(\"AlternativeIdentifiers\") = 0)");
        });
        builder.HasKey(d => d.Id);
        builder.Property(d => d.Id).ValueGeneratedNever();
        builder.Property(d => d.Title).HasMaxLength(Document.TitleMaxLength).IsRequired();
        builder.Property(d => d.Description).HasMaxLength(Document.DescriptionMaxLength);
        builder.Property(d => d.PublicationIdentifier).HasMaxLength(Document.PublicationIdentifierMaxLength);
        builder.Property(d => d.AlternativeIdentifiers).HasColumnType("text[]").HasDefaultValueSql("'{}'::text[]").IsRequired();
        builder.Property(d => d.Classification).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(d => d.Status).HasConversion<string>().HasMaxLength(20).IsRequired();

        builder.HasOne(d => d.Category).WithMany().HasForeignKey(d => d.CategoryId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(d => d.OwnerUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(d => d.Versions).WithOne().HasForeignKey(v => v.DocumentId).OnDelete(DeleteBehavior.Restrict);
        builder.HasMany(d => d.Permissions).WithOne().HasForeignKey(p => p.DocumentId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(d => d.CurrentVersion).WithMany().HasForeignKey(d => d.CurrentVersionId).OnDelete(DeleteBehavior.Restrict);
        builder.Navigation(d => d.Versions).UsePropertyAccessMode(PropertyAccessMode.Field);
        builder.Navigation(d => d.Permissions).UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.HasIndex(d => new { d.Status, d.Classification });
        builder.HasIndex(d => d.CategoryId);
        builder.HasIndex(d => d.OwnerUserId);
        builder.HasIndex(d => d.UpdatedAtUtc);
        builder.HasIndex(d => d.CurrentVersionId).IsUnique();
    }
}

public sealed class DocumentVersionConfiguration : IEntityTypeConfiguration<DocumentVersion>
{
    public void Configure(EntityTypeBuilder<DocumentVersion> builder)
    {
        builder.ToTable("DocumentVersions", table =>
        {
            table.HasCheckConstraint("CK_DocumentVersions_VersionNumber_Positive", "\"VersionNumber\" > 0");
            table.HasCheckConstraint("CK_DocumentVersions_FileSize_Positive", "\"FileSizeBytes\" > 0");
            table.HasCheckConstraint("CK_DocumentVersions_Sha256_Format", "\"Sha256\" ~ '^[0-9a-f]{64}$'");
        });
        builder.HasKey(v => v.Id);
        builder.Property(v => v.Id).ValueGeneratedNever();
        builder.Property(v => v.OriginalFileName).HasMaxLength(DocumentVersion.FileNameMaxLength).IsRequired();
        builder.Property(v => v.StoredFileIdentifier).HasMaxLength(64).IsRequired();
        builder.Property(v => v.ContentType).HasMaxLength(100).IsRequired();
        builder.Property(v => v.Sha256).HasMaxLength(64).IsFixedLength().IsRequired();
        builder.Property(v => v.ChangeNote).HasMaxLength(DocumentVersion.ChangeNoteMaxLength);
        builder.HasIndex(v => new { v.DocumentId, v.VersionNumber }).IsUnique();
        builder.HasIndex(v => v.StoredFileIdentifier).IsUnique();
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(v => v.UploadedByUserId).OnDelete(DeleteBehavior.Restrict);
        // Phase 5: upload malware-scan provenance (existing rows default to NotScanned).
        builder.Property(v => v.MalwareScanStatus).HasConversion<string>().HasMaxLength(20).IsRequired().HasDefaultValue(MalwareScanStatus.NotScanned).HasSentinel((MalwareScanStatus)(-1));
        builder.Property(v => v.MalwareScanEngine).HasMaxLength(100);
    }
}

public sealed class DocumentPermissionConfiguration : IEntityTypeConfiguration<DocumentPermission>
{
    public void Configure(EntityTypeBuilder<DocumentPermission> builder)
    {
        builder.ToTable("DocumentPermissions", table =>
        {
            // Exactly one principal, matching the declared principal type.
            table.HasCheckConstraint("CK_DocumentPermissions_SinglePrincipal",
                "(\"PrincipalType\" = 'User' AND \"UserId\" IS NOT NULL AND \"RoleId\" IS NULL) OR " +
                "(\"PrincipalType\" = 'Role' AND \"RoleId\" IS NOT NULL AND \"UserId\" IS NULL)");
            table.HasCheckConstraint("CK_DocumentPermissions_AccessLevel", "\"AccessLevel\" IN ('View', 'Download')");
        });
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.PrincipalType).HasConversion<string>().HasMaxLength(10).IsRequired();
        builder.Property(p => p.AccessLevel).HasConversion<string>().HasMaxLength(10).IsRequired();
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(p => p.UserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ApplicationRole>().WithMany().HasForeignKey(p => p.RoleId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(p => p.GrantedByUserId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(p => new { p.DocumentId, p.UserId }).IsUnique().HasFilter("\"UserId\" IS NOT NULL");
        builder.HasIndex(p => new { p.DocumentId, p.RoleId }).IsUnique().HasFilter("\"RoleId\" IS NOT NULL");
        builder.HasIndex(p => p.UserId);
        builder.HasIndex(p => p.RoleId);
    }
}

public sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);

    public void Configure(EntityTypeBuilder<AuditLog> builder)
    {
        builder.ToTable("AuditLogs");
        builder.HasKey(a => a.Id);
        builder.Property(a => a.Id).UseIdentityAlwaysColumn();
        builder.Property(a => a.Action).HasMaxLength(100).IsRequired();
        builder.Property(a => a.Outcome).HasConversion<string>().HasMaxLength(10).IsRequired();
        builder.Property(a => a.ActorEmail).HasMaxLength(256);
        builder.Property(a => a.EntityType).HasMaxLength(50);
        builder.Property(a => a.EntityId).HasMaxLength(100);
        builder.Property(a => a.IpAddress).HasMaxLength(45);
        builder.Property(a => a.TraceId).HasMaxLength(100);
        builder.Property(a => a.Metadata)
            .HasColumnType("jsonb")
            .HasConversion(
                value => value == null ? null : JsonSerializer.Serialize(value, Json),
                json => json == null ? null : JsonSerializer.Deserialize<Dictionary<string, string?>>(json, Json),
                new ValueComparer<Dictionary<string, string?>?>(
                    (left, right) => JsonSerializer.Serialize(left, Json) == JsonSerializer.Serialize(right, Json),
                    value => value == null ? 0 : JsonSerializer.Serialize(value, Json).GetHashCode(StringComparison.Ordinal),
                    value => value == null ? null : new Dictionary<string, string?>(value)));
        builder.HasIndex(a => a.TimestampUtc);
        builder.HasIndex(a => new { a.Action, a.TimestampUtc });
        builder.HasIndex(a => a.ActorUserId);
        builder.HasIndex(a => new { a.EntityType, a.EntityId });
    }
}
