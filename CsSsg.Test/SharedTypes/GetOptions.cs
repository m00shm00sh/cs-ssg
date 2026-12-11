using System.Net.Http;

namespace CsSsg.Test.SharedTypes;

/// <summary>
/// Common request options for the HTML and JSON API test clients.
/// </summary>
internal record GetOptions(
    string? Cookie = null,
    string? Bearer = null,
    DateTimeOffset? IfModifiedSince = null);

internal static class RequestOptions
{
    extension(HttpRequestMessage request)
    {
        internal HttpRequestMessage ApplyIfModifiedSince(DateTimeOffset? ifModifiedSince)
        {
            if (ifModifiedSince is not null)
                request.Headers.IfModifiedSince = ifModifiedSince;
            return request;
        }
    }
}
