namespace CsSsg.Src.Db;

public enum RoleNamespace
{
    Search,
    View,
    Edit,
    Special,
    EditComment
}

public enum TagHistoryItemType
{
    Add,
    Del
}

public enum InflightBlobState
{
    PendingWrite,
    PendingDelete
}

public enum ApiKeyPermitMode
{
    Inherit,
    Limit
}