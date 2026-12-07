namespace CsSsg.Src.Db;

public interface IHasAuthorAndSlug : IHasAuthor
{
    public string Slug { get; set; }
}
