using CsSsg.Src.Post;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Read-only content entry shape shared by posts and media.
/// </summary>
public interface IContentEntry : IHasTags, IHasRevisionList, IHasRevisionsWithAuthor
{
    string Slug { get; }

    string AuthorHandle { get; }

    DateTimeOffset LastModified { get; }
}
