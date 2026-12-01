namespace CsSsg.Src.Db;

public enum RoleNamespace
{
    Search,
    View,
    Edit,
    Special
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