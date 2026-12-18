using Microsoft.EntityFrameworkCore;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigureUserModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("users_pkey");

            entity.ToTable("users");

            entity.HasIndex(e => e.Email, "users_email_key").IsUnique();

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuidv7()")
                .HasColumnName("id");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.Email)
                .HasMaxLength(256)
                .HasColumnName("email");
            entity.Property(e => e.PassV2)
                .HasMaxLength(256)
                .HasDefaultValueSql("''::character varying")
                .HasColumnName("pass_v2");
            entity.Property(e => e.PVer)
                .HasDefaultValue(1)
                .HasColumnName("pver");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");
        });

        modelBuilder.Entity<UserRole>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("user_roles_pkey");

            entity.ToTable("user_roles");

            entity.HasIndex(e => e.UserId, "userrole_uid");

            entity.HasIndex(e => new { e.Namespace, e.Tag, e.UserId }, "userrole_ns_tag_uid");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuidv7()")
                .HasColumnName("id");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");

            entity.Property(e => e.Namespace).HasColumnName("namespace");
            entity.Property(e => e.Tag)
                .HasMaxLength(256)
                .HasColumnName("tag");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");
            entity.Property(e => e.UserId).HasColumnName("user_id");

            entity.HasOne(d => d.User).WithMany(p => p.Tags)
                .HasForeignKey(d => d.UserId)
                .HasConstraintName("user_roles_user_id_fkey");
        });

        modelBuilder.Entity<UserRoleHistory>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("user_role_history_pkey");

            entity.ToTable("user_role_history");

            entity.HasIndex(e => new { e.UserId, e.RevisionNumber }, "user_role_history_user_rev_key")
                .IsUnique();

            entity.HasIndex(e => e.UserId, "user_role_history_userid");

            entity.HasIndex(e => e.AuthorId, "user_role_history_authorid");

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
            entity.Property(e => e.AuthorId).HasColumnName("author_id");
            entity.Property(e => e.RevisionNumber)
                .HasDefaultValue(1)
                .HasColumnName("rev_num");

            entity.HasOne(d => d.User).WithMany(p => p.RoleHistories)
                .HasForeignKey(d => d.UserId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("user_role_history_user_id_fkey");

            entity.HasOne(d => d.Author).WithMany(p => p.AuthoredRoleHistories)
                .HasForeignKey(d => d.AuthorId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("user_role_history_author_id_fkey");
        });

        modelBuilder.Entity<UserRoleHistoryItem>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("user_role_history_items_pkey");

            entity.ToTable("user_role_history_items");

            entity.HasIndex(e => e.Hist, "user_role_history_item_hist");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuidv7()")
                .HasColumnName("id");
            entity.Property(e => e.Hist).HasColumnName("hist");
            entity.Property(e => e.Namespace).HasColumnName("namespace");
            entity.Property(e => e.Tag)
                .HasMaxLength(256)
                .HasColumnName("tag");
            entity.Property(e => e.Type).HasColumnName("type");

            entity.HasOne(d => d.HistNavigation).WithMany(p => p.Items)
                .HasForeignKey(d => d.Hist)
                .HasConstraintName("user_role_history_items_hist_fkey");
        });
    }
}
