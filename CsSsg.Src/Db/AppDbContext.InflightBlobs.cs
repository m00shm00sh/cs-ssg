using Microsoft.EntityFrameworkCore;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigureInflightBlobModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<InflightBlob>(entity =>
        {
            entity.HasKey(e => e.Location).HasName("inflight_blobs_pkey");

            entity.ToTable("inflight_blobs");

            entity.HasIndex(e => new { e.StartedAt, e.Location }, "inflight_blobs_started_at_location");

            entity.Property(e => e.Location)
                .HasMaxLength(255)
                .HasColumnName("location");
            entity.Property(e => e.State).HasColumnName("state");
            entity.Property(e => e.StartedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("started_at");
        });
    }
}
