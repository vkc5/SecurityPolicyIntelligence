using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SecurityPolicy.Domain.Identity;

namespace SecurityPolicy.Infrastructure.Persistence.Configurations;

public sealed class ApplicationUserConfiguration : IEntityTypeConfiguration<ApplicationUser>
{
    public void Configure(EntityTypeBuilder<ApplicationUser> builder)
    {
        builder.ToTable("AspNetUsers", table =>
        {
            table.HasCheckConstraint("CK_AspNetUsers_FirstName_NotBlank", "length(btrim(\"FirstName\")) > 0");
            table.HasCheckConstraint("CK_AspNetUsers_LastName_NotBlank", "length(btrim(\"LastName\")) > 0");
        });
        builder.Property(u => u.FirstName).HasMaxLength(ApplicationUser.NameMaxLength).IsRequired();
        builder.Property(u => u.LastName).HasMaxLength(ApplicationUser.NameMaxLength).IsRequired();
        builder.Property(u => u.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(u => u.CreatedAtUtc).IsRequired();
        builder.Property(u => u.UpdatedAtUtc).IsRequired();
        builder.Ignore(u => u.FullName);
        builder.Ignore(u => u.IsActive);

        // Identity's default EmailIndex is not unique; email is the login identifier here, so enforce it.
        builder.HasIndex(u => u.NormalizedEmail).HasDatabaseName("EmailIndex").IsUnique();
        builder.HasIndex(u => u.Status);
    }
}

public sealed class ApplicationRoleConfiguration : IEntityTypeConfiguration<ApplicationRole>
{
    // Fixed identifiers so the two system roles exist in every environment after migration.
    public static readonly Guid AdministratorRoleId = Guid.Parse("8d2f4f2e-3c55-4d8e-9a43-6f1d7c2a0a01");
    public static readonly Guid EmployeeRoleId = Guid.Parse("8d2f4f2e-3c55-4d8e-9a43-6f1d7c2a0a02");

    public void Configure(EntityTypeBuilder<ApplicationRole> builder)
    {
        builder.Property(r => r.Description).HasMaxLength(300).IsRequired();
        builder.HasData(
            new ApplicationRole
            {
                Id = AdministratorRoleId,
                Name = SystemRoles.Administrator,
                NormalizedName = SystemRoles.Administrator.ToUpperInvariant(),
                ConcurrencyStamp = "a1f0c8de-0b4c-4b1e-9d6e-2c9f1d000001",
                Description = SystemRoles.Describe(SystemRoles.Administrator)
            },
            new ApplicationRole
            {
                Id = EmployeeRoleId,
                Name = SystemRoles.Employee,
                NormalizedName = SystemRoles.Employee.ToUpperInvariant(),
                ConcurrencyStamp = "a1f0c8de-0b4c-4b1e-9d6e-2c9f1d000002",
                Description = SystemRoles.Describe(SystemRoles.Employee)
            });
    }
}

public sealed class UserSessionConfiguration : IEntityTypeConfiguration<UserSession>
{
    public void Configure(EntityTypeBuilder<UserSession> builder)
    {
        builder.ToTable("UserSessions", table =>
            table.HasCheckConstraint("CK_UserSessions_TokenHash_Length", "octet_length(\"TokenHash\") = 32"));
        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.TokenHash).HasMaxLength(32).IsRequired();
        builder.Property(s => s.SecurityStamp).HasMaxLength(256).IsRequired();
        builder.Property(s => s.RevocationReason).HasMaxLength(64);
        builder.HasIndex(s => s.TokenHash).IsUnique();
        builder.HasIndex(s => new { s.UserId, s.RevokedAtUtc });
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
    }
}
