namespace CsSsg.Src.User;

/// <summary>
/// Special role tag constants shared by the user repository classes.
/// </summary>
internal static class RepositoryConstants
{
    internal const string TAG_SPECIAL_CREATE_POST = "create-post";
    internal const string TAG_SPECIAL_CREATE_MEDIA = "create-media";

    internal const string TAG_SPECIAL_BIG_UPLOAD = "big-upload/";

    internal const string TAG_ADMIN_CONTENT = "admin-content";
    internal const string TAG_ADMIN_USERS = "admin-users";

    internal const int USER_EMAIL_MAXLEN = 256;
    internal const int USER_PASSV2_MAXLEN = 256;
}
