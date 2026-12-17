using Microsoft.EntityFrameworkCore;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigureApiKeyModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ApiKey>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("api_keys_pkey");

            entity.ToTable("api_keys");

            entity.HasIndex(e => e.KeyHash, "api_keys_key_hash_key").IsUnique();
            entity.HasIndex(e => e.UserId, "api_keys_user_id");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuidv7()")
                .HasColumnName("id");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.CreatedById).HasColumnName("created_by");
            entity.Property(e => e.Name)
                .HasMaxLength(128)
                .HasColumnName("name");
            entity.Property(e => e.KeyPrefix)
                .HasMaxLength(32)
                .HasColumnName("key_prefix");
            entity.Property(e => e.KeyHash)
                .IsRequired()
                .HasColumnType("bytea")
                .HasColumnName("key_hash");
            entity.Property(e => e.ExpiresAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("expires_at");
            entity.Property(e => e.RevokedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("revoked_at");
            entity.Property(e => e.LastUsedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("last_used_at");

            entity.HasOne(d => d.User).WithMany(p => p.ApiKeys)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("api_keys_user_id_fkey");

            entity.HasOne(d => d.CreatedBy).WithMany(p => p.CreatedApiKeys)
                .HasForeignKey(d => d.CreatedById)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("api_keys_created_by_fkey");
        });

        modelBuilder.Entity<ApiKeyPermit>(entity =>
        {
            entity.HasKey(e => new { e.ApiKeyId, e.Permit }).HasName("api_key_permits_pkey");

            entity.ToTable("api_key_permits");

            entity.HasIndex(e => e.Permit, "api_key_permits_permit");

            entity.Property(e => e.ApiKeyId).HasColumnName("api_key_id");
            entity.Property(e => e.Permit)
                .HasMaxLength(64)
                .HasColumnName("permit");
            entity.Property(e => e.PermitMode).HasColumnName("permit_mode");
            entity.Property(e => e.PermitLimit).HasColumnName("permit_limit");
            entity.Property(e => e.WindowSeconds).HasColumnName("window_seconds");
            entity.Property(e => e.MaxBatchSize).HasColumnName("max_batch_size");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");

            entity.HasOne(d => d.ApiKey).WithMany(p => p.Permits)
                .HasForeignKey(d => d.ApiKeyId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("api_key_permits_api_key_id_fkey");
        });

        modelBuilder.Entity<ApiKeyPermitRevocation>(entity =>
        {
            entity.HasKey(e => e.Permit).HasName("api_key_permit_revocations_pkey");

            entity.ToTable("api_key_permit_revocations");

            entity.Property(e => e.Permit)
                .HasMaxLength(64)
                .HasColumnName("permit");
            entity.Property(e => e.RevokedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("revoked_at");
        });
    }
}
