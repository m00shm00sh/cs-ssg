namespace CsSsg.Src.Db;

public class PostCommentRevision : IIdTable, IRevision
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public Guid CommentId { get; set; }

    public string Contents { get; set; } = null!;

    public int RevisionNumber { get; set; }

    public virtual PostComment Comment { get; set; } = null!;

    public virtual ICollection<PostComment> Comments { get; set; } = new List<PostComment>();
}
