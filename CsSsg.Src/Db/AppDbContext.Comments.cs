using Microsoft.EntityFrameworkCore;

namespace CsSsg.Src.Db;

public partial class AppDbContext
{
    private static void ConfigureCommentModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PostComment>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("post_comments_pkey");

            entity.ToTable("post_comments");

            entity.HasIndex(e => e.AuthorId, "post_comments_authorid");

            entity.HasIndex(e => e.PostId, "post_comments_pid");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("gen_random_uuid()")
                .HasColumnName("id");
            entity.Property(e => e.AuthorId).HasColumnName("author_id");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.InReplyToId).HasColumnName("in_reply_to_id");
            entity.Property(e => e.IsRedacted)
                .HasDefaultValue(false)
                .HasColumnName("is_redacted");
            entity.Property(e => e.LatestContentRevisionId).HasColumnName("latest_revision_id");
            entity.Property(e => e.NumberOfRevisions)
                .HasDefaultValueSql("1")
                .HasColumnType("integer")
                .HasColumnName("num_revs");
            entity.ToTable(t =>
                t.HasCheckConstraint("post_comments_num_revs_check", "num_revs > 0"));
            entity.Property(e => e.PostId).HasColumnName("post_id");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");

            entity.HasOne(d => d.Author).WithMany(p => p.PostComments)
                .HasForeignKey(d => d.AuthorId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("post_comments_author_id_fkey");

            entity.HasOne(d => d.Post).WithMany(p => p.Comments)
                .HasForeignKey(d => d.PostId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("post_comments_post_id_fkey");

            entity.HasOne(d => d.InReplyTo).WithMany(p => p.Replies)
                .HasForeignKey(d => d.InReplyToId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("post_comments_in_reply_to_id_fkey");

            entity.HasOne(d => d.LatestContentRevision).WithMany(p => p.Comments)
                .HasForeignKey(d => d.LatestContentRevisionId)
                .OnDelete(DeleteBehavior.SetNull)
                .HasConstraintName("post_comments_latest_revision_id_fkey");
        });

        modelBuilder.Entity<PostCommentRevision>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("post_comment_revisions_pkey");

            entity.ToTable("post_comment_revisions");

            entity.HasIndex(e => e.CommentId, "post_comment_revisions_cid");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("gen_random_uuid()")
                .HasColumnName("id");
            entity.Property(e => e.CommentId).HasColumnName("comment_id");
            entity.Property(e => e.Contents).HasColumnName("contents");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.RevisionNumber)
                .HasDefaultValue("1")
                .HasColumnType("integer")
                .HasColumnName("rev_num");
            entity.Property(e => e.UpdatedAt)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");

            entity.HasOne(d => d.Comment).WithMany(p => p.ContentRevisions)
                .HasForeignKey(d => d.CommentId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("post_comment_revisions_comment_id_fkey");
        });
    }
}
