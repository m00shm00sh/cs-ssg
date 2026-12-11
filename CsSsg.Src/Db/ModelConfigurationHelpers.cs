using System.Linq.Expressions;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CsSsg.Src.Db;

/// <summary>
/// Common property configuration shared by the post and media entities.
/// </summary>
internal static class ModelConfigurationHelpers
{
    extension<T>(EntityTypeBuilder<T> entity) where T : class
    {
        internal EntityTypeBuilder<T> HasUuidV7Id(Expression<Func<T, Guid>> property)
        {
            entity.Property(property).HasDefaultValueSql("uuidv7()").HasColumnName("id");
            return entity;
        }

        internal EntityTypeBuilder<T> HasCreatedAt(Expression<Func<T, DateTime>> property)
        {
            entity.Property(property)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            return entity;
        }

        internal EntityTypeBuilder<T> HasUpdatedAt(Expression<Func<T, DateTime>> property)
        {
            entity.Property(property)
                .HasDefaultValueSql("now()")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("updated_at");
            return entity;
        }

        internal EntityTypeBuilder<T> HasPVer(Expression<Func<T, int>> property)
        {
            entity.Property(property).HasDefaultValue(1).IsConcurrencyToken().HasColumnName("pver");
            return entity;
        }

        internal EntityTypeBuilder<T> HasRowVersion(Expression<Func<T, uint>> property)
        {
            entity.Property(property).IsRowVersion();
            return entity;
        }

        internal EntityTypeBuilder<T> HasSlug(Expression<Func<T, string>> property, int maxLength)
        {
            entity.Property(property).HasMaxLength(maxLength).HasColumnName("slug");
            return entity;
        }

        internal EntityTypeBuilder<T> HasTag(Expression<Func<T, string>> property)
        {
            entity.Property(property).HasMaxLength(256).HasColumnName("tag");
            return entity;
        }

        internal EntityTypeBuilder<T> HasRevisionNumber(Expression<Func<T, int>> property)
        {
            entity.Property(property).HasDefaultValue(1).HasColumnName("rev_num");
            return entity;
        }
    }
}
