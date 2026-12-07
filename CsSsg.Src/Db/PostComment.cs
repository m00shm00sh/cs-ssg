namespace CsSsg.Src.Db;

public class PostComment : IIdTable, IHasAuthor, IHasRevision<PostCommentRevision>
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public Guid PostId { get; set; }

    public Guid? InReplyToId { get; set; }

    public Guid AuthorId { get; set; }

    public Guid? LatestContentRevisionId { get; set; }

    public int NumberOfRevisions { get; set; }

    public bool IsRedacted { get; set; }

    public virtual Post Post { get; set; } = null!;

    public virtual PostComment? InReplyTo { get; set; }

    public virtual User Author { get; set; } = null!;

    public virtual PostCommentRevision? LatestContentRevision { get; set; }

    public virtual ICollection<PostComment> Replies { get; set; } = new List<PostComment>();

    public virtual ICollection<PostCommentRevision> ContentRevisions { get; set; } = new List<PostCommentRevision>();
}
