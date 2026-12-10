namespace CsSsg.Src.Db;

public class UserRoleHistory
{
    public Guid Id { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }

    public Guid UserId { get; set; }

    public Guid? AuthorId { get; set; }

    public int RevisionNumber { get; set; }

    public virtual User User { get; set; } = null!;

    public virtual User? Author { get; set; }

    public virtual ICollection<UserRoleHistoryItem> Items { get; set; } = new List<UserRoleHistoryItem>();
}
