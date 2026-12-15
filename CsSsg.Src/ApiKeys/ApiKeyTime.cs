namespace CsSsg.Src.ApiKeys;

/// <summary>
/// UTC clock used by the API-key lifecycle. The database stores timestamp without time zone, so values are
/// normalized to <see cref="DateTimeKind.Unspecified"/> before they are compared or persisted.
/// </summary>
internal static class ApiKeyTime
{
    internal static DateTime UtcNow()
        => DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);

    internal static DateTime Normalize(DateTime value)
        => value.Kind switch
        {
            DateTimeKind.Utc => DateTime.SpecifyKind(value, DateTimeKind.Unspecified),
            DateTimeKind.Local => DateTime.SpecifyKind(value.ToUniversalTime(), DateTimeKind.Unspecified),
            _ => value
        };
}
