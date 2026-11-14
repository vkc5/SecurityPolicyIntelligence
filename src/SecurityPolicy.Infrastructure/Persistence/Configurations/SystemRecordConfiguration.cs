using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SecurityPolicy.Domain.Entities;

namespace SecurityPolicy.Infrastructure.Persistence.Configurations;

public sealed class SystemRecordConfiguration : IEntityTypeConfiguration<SystemRecord>
{
    public void Configure(EntityTypeBuilder<SystemRecord> builder)
    {
        builder.ToTable("SystemRecords", table =>
            table.HasCheckConstraint("CK_SystemRecords_Name_NotBlank", "length(btrim(\"Name\")) > 0"));
        builder.HasKey(record => record.Id);
        builder.Property(record => record.Id).ValueGeneratedNever();
        builder.Property(record => record.Name).HasMaxLength(200).IsRequired();
        builder.Property(record => record.CreatedAtUtc).HasColumnType("timestamp with time zone").IsRequired();
    }
}
