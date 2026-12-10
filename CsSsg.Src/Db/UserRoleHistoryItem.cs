namespace CsSsg.Src.Db;

public class UserRoleHistoryItem : ITagHistoryItem
{
    public Guid Id { get; set; }

    public TagHistoryItemType Type { get; set; }

    public RoleNamespace Namespace { get; set; }

    public string Tag { get; set; } = null!;

    public Guid Hist { get; set; }

    public virtual UserRoleHistory HistNavigation { get; set; } = null!;
}
