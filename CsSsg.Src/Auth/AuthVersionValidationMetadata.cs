namespace CsSsg.Src.Auth;

/// <summary>
/// Marks an endpoint whose content access lookup validates the caller's auth version in the same query.
/// The authentication handlers skip their standalone auth-version lookup for these endpoints.
/// </summary>
internal sealed class ContentAccessValidatesAuthVersionMetadata
{
    internal static readonly ContentAccessValidatesAuthVersionMetadata Instance = new();

    private ContentAccessValidatesAuthVersionMetadata() { }
}
