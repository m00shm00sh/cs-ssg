using System.Text.RegularExpressions;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Slug computation shared by posts, media, and tags.
/// </summary>
internal static partial class Slug
{
    internal static string Compute(string value)
        => MatchOneOrMoreNonWords().Replace(value, "-").ToLowerInvariant().Trim('-');

    internal static (string Name, string Extension) SplitFilenameComponents(string filename)
    {
        var extension = "";
        var dot = filename.LastIndexOf('.');
        if (dot != -1 && filename.Length > dot + 1)
        {
            extension = filename[(dot + 1)..].ToLowerInvariant();
            filename = filename[..dot];
        }

        filename = Compute(filename);
        if (extension.Length > 0)
            extension = Compute(extension);
        return (filename, extension);
    }

    internal static string SlugifyFilename(string filename)
    {
        var (name, extension) = SplitFilenameComponents(filename);
        return extension.Length > 0 ? name + '.' + extension : name;
    }

    [GeneratedRegex(@"[^\w]+")]
    private static partial Regex MatchOneOrMoreNonWords();
}
