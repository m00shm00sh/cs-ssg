namespace CsSsg.Src.Post;

/// <summary>
/// Tag and sentinel constants shared by the post repository classes.
/// </summary>
internal static class RepositoryConstants
{
    internal const string TAG_PUBLIC = "public";
    internal const string TAG_UNLISTED = "unlisted";
    internal const string REDACTED_COMMENT_CONTENTS = "[redacted]";

    internal const int POST_SLUG_MAXLEN = 250;
    internal const int POST_DISPLAYTITLE_MAXLEN = 250;
}
