using System.Diagnostics.CodeAnalysis;

namespace CsSsg.Src.Media;

/// <summary>
/// Route path and pattern constants shared by the media routing classes.
/// </summary>
internal static class RoutingConstants
{
    internal const string MEDIA_PREFIX = "/media";
    internal const string LIST_SUFFIX = "/-list";

    private const string RX_OPT_UUID = @"(\.[0-9a-f]{{32}})?";
    private const string SLUG = @"\w+(-\w+)*";
    private const string RX_SLUG_WITH_OPT_UUID = $@"^{SLUG}{RX_OPT_UUID}(\.{SLUG})?$";
    [StringSyntax("Route")] internal const string NAME_SLUG = $"/{{name:regex({RX_SLUG_WITH_OPT_UUID})}}";

    internal const string EDIT_SUFFIX = "/edit";
    internal const string NEW_SLUG = "/-new";
    internal const string MANAGE_SUFFIX = "/manage";
    internal const string SUBMIT_RENAME_SUFFIX = "/rename";
    internal const string SUBMIT_TAGS_SUFFIX = "/tags";
    internal const string SUBMIT_AUTHOR_SUFFIX = "/author";
    internal const string SUBMIT_DELETE_SUFFIX = "/delete";

    internal const string STATS_SUFFIX = "/stats";
    internal const string RENAME_SUFFIX = "/rename";
    internal const string TAGS_SUFFIX = "/tags";
    internal const string CHANGE_AUTHOR_SUFFIX = "/chauthor";
}
