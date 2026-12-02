namespace CsSsg.Src.Db;

public interface IRevision
{
    public int RevisionNumber { get; set; }
}

public interface IRevisionWithAuthor : IRevision
{
    public Guid? AuthorId { get; set; }
}

public interface IHasRevision<TRevision>
where TRevision : IRevision
{
    public ICollection<TRevision> ContentRevisions { get; set; }

    public Guid? LatestContentRevisionId { get; set; }

    public TRevision? LatestContentRevision { get; set; }

    public int NumberOfRevisions { get; set; }
}

public interface IHasRevisionWithAuthor<TRevision> : IHasRevision<TRevision>
where TRevision : IRevisionWithAuthor
{
    public Guid? LatestRevisionAuthorId { get; set; }

    public User? LatestRevisionAuthor { get; set; }
}
