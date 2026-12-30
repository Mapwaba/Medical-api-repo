using LandaDoc.Identity.Models;
using Microsoft.EntityFrameworkCore;

namespace LandaDoc.Identity.Data;

public class IdentityDbContext(DbContextOptions<IdentityDbContext> options)
    : DbContext(options)
{
    public DbSet<User>         Users         => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<FamilyLink>   FamilyLinks   => Set<FamilyLink>();
    public DbSet<Dependent>    Dependents    => Set<Dependent>();
    public DbSet<PasswordResetCode> PasswordResetCodes => Set<PasswordResetCode>();
    public DbSet<EmailVerificationCode> EmailVerificationCodes => Set<EmailVerificationCode>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        // ── User ─────────────────────────────────────────────────────────
        mb.Entity<User>(e =>
        {
            e.ToTable("users");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Email).HasColumnName("email").IsRequired();
            e.Property(x => x.PasswordHash).HasColumnName("password_hash").IsRequired();
            e.Property(x => x.Role).HasColumnName("role")
                .HasConversion<string>();
            e.Property(x => x.FirstName).HasColumnName("first_name");
            e.Property(x => x.LastName).HasColumnName("last_name");
            e.Property(x => x.Phone).HasColumnName("phone");
            e.Property(x => x.AvatarUrl).HasColumnName("avatar_url");
            e.Property(x => x.DateOfBirth).HasColumnName("date_of_birth");
            e.Property(x => x.Gender).HasColumnName("gender").HasConversion<string>();
            e.Property(x => x.Country).HasColumnName("country").HasMaxLength(2);
            e.Property(x => x.Province).HasColumnName("province").HasMaxLength(100);
            e.Property(x => x.City).HasColumnName("city").HasMaxLength(100);
            e.Property(x => x.PostalCode).HasColumnName("postal_code").HasMaxLength(20);
            e.Property(x => x.IdNumber).HasColumnName("id_number").HasMaxLength(50);
            e.Property(x => x.IsActive).HasColumnName("is_active")
                .HasDefaultValue(true);
            e.Property(x => x.IsApproved).HasColumnName("is_approved")
                .HasDefaultValue(true);
            e.Property(x => x.DoctorId).HasColumnName("doctor_id");
            // Existing accounts: no establishments (an assistant then works at all of the doctor's)
            e.Property(x => x.ClinicIds).HasColumnName("clinic_ids").HasDefaultValueSql("'{}'::uuid[]");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.Property(x => x.EmailVerifiedAt).HasColumnName("email_verified_at");

            e.HasIndex(x => x.Email).IsUnique();
            e.HasIndex(x => x.DoctorId);
        });

        // ── RefreshToken ─────────────────────────────────────────────────
        mb.Entity<RefreshToken>(e =>
        {
            e.ToTable("refresh_tokens");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.TokenHash).HasColumnName("token_hash").IsRequired();
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.IsRevoked).HasColumnName("is_revoked")
                .HasDefaultValue(false);
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasOne(x => x.User)
                .WithMany(u => u.RefreshTokens)
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => x.TokenHash);  // fast lookup on token hash
            e.HasIndex(x => x.UserId);
        });

        // ── EmailVerificationCode ────────────────────────────────────────
        mb.Entity<EmailVerificationCode>(e =>
        {
            e.ToTable("email_verification_codes");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.Email).HasColumnName("email").HasMaxLength(320).IsRequired();
            e.Property(x => x.CodeHash).HasColumnName("code_hash").IsRequired();
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.FailedAttempts).HasColumnName("failed_attempts").HasDefaultValue(0);
            e.Property(x => x.UsedAt).HasColumnName("used_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasIndex(x => x.Email);
        });

        // ── PasswordResetCode ────────────────────────────────────────────
        mb.Entity<PasswordResetCode>(e =>
        {
            e.ToTable("password_reset_codes");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.CodeHash).HasColumnName("code_hash").IsRequired();
            e.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            e.Property(x => x.FailedAttempts).HasColumnName("failed_attempts").HasDefaultValue(0);
            e.Property(x => x.UsedAt).HasColumnName("used_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasOne(x => x.User)
                .WithMany()
                .HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => x.UserId);
        });

        // ── FamilyLink ───────────────────────────────────────────────────
        mb.Entity<FamilyLink>(e =>
        {
            e.ToTable("family_links");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.RequesterUserId).HasColumnName("requester_user_id");
            e.Property(x => x.RecipientUserId).HasColumnName("recipient_user_id");
            e.Property(x => x.RelationType).HasColumnName("relation_type")
                .HasConversion<string>();
            e.Property(x => x.RequesterIsParent).HasColumnName("requester_is_parent");
            e.Property(x => x.Status).HasColumnName("status")
                .HasConversion<string>();
            e.Property(x => x.RespondedByUserId).HasColumnName("responded_by_user_id");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.RespondedAt).HasColumnName("responded_at");

            // fast lookup both directions for the duplicate-link check and "my family"
            e.HasIndex(x => new { x.RequesterUserId, x.Status });
            e.HasIndex(x => new { x.RecipientUserId, x.Status });
        });

        // ── Dependent ────────────────────────────────────────────────────
        mb.Entity<Dependent>(e =>
        {
            e.ToTable("dependents");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.GuardianUserId).HasColumnName("guardian_user_id");
            e.Property(x => x.FirstName).HasColumnName("first_name").IsRequired();
            e.Property(x => x.LastName).HasColumnName("last_name").IsRequired();
            e.Property(x => x.DateOfBirth).HasColumnName("date_of_birth");
            e.Property(x => x.Gender).HasColumnName("gender").HasConversion<string>();
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            e.HasIndex(x => x.GuardianUserId);
        });
    }
}