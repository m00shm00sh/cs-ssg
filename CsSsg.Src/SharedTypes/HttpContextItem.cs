using Microsoft.AspNetCore.Http;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Strongly typed access to a reference value stored in <see cref="HttpContext.Items"/>.
/// </summary>
internal sealed class HttpContextItem<T>(string key) where T : class
{
    internal T? TryGet(HttpContext context)
        => context.Items.TryGetValue(key, out var value) ? value as T : null;

    internal void Set(HttpContext context, T value)
        => context.Items[key] = value;
}
