using Microsoft.EntityFrameworkCore;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigureMediaBlobModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<MediaBlob>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("media_blobs_pkey");

            entity.ToTable("media_blobs");

            entity.HasIndex(e => e.CreatedAt, "media_blobs_created_at");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuidv7()")
                .HasColumnName("id");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
        });
    }
}
