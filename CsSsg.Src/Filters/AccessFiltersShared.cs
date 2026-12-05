using System.Diagnostics.CodeAnalysis;

namespace CsSsg.Src.Filters;

/// <summary>
/// Access levels for content.
/// </summary>
public enum AccessLevel
{
    /// no permissions
    None = 1,
    /// permitted to read
    Read,
    /// permitted to modify
    Write,
    [SuppressMessage("ReSharper", "InconsistentNaming")] _reserved0 = 4,
    /// full control including change author and tags
    FullControl = 5,
}

internal static class AccessLevelExtensions
{
    extension(AccessLevel al)
    {
        public bool IsWrite => al is AccessLevel.Write or AccessLevel.FullControl;
    }
}

internal static class ExceptionHelpers
{
    public static InvalidOperationException MissingExpectedMiddlewareException(string filterName)
        => new($"{filterName} middleware expects its corresponding {filterName}Configurator to run"
               + " before Filter invocation");

    public static InvalidOperationException MissingExpectedAccessLevelException(string filterName)
        => new($"{filterName} middleware expects ContentAccessPermissionFilter to run before Filter invocation");
}
