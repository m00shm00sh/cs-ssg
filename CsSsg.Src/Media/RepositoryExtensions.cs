namespace CsSsg.Src.Media;

internal static partial class RepositoryExtensions
{
    /// <summary>
    /// The lifecycle columns are <c>timestamp without time zone</c>, so the DateTime kind must be stripped
    /// before Npgsql will write them. Values are produced from <see cref="DateTime.UtcNow"/>, so this
    /// preserves the UTC wall clock.
    /// </summary>
    private static DateTime AsUnspecified(DateTime value)
        => value.Kind == DateTimeKind.Unspecified ? value : DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
}
