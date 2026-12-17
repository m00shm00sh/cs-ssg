using System.Security.Claims;
using Microsoft.AspNetCore.Http;

using CsSsg.Src.Auth;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.RateLimiting;

namespace CsSsg.Test.RateLimiting;

public class BulkAdmissionServiceTests
{
    [Fact]
    public void Admit_PartialGrantSetsRetryAfterAndRefundReleasesUnused()
    {
        var options = new RateLimitOptions();
        options.Buckets[RateLimitBuckets.PostContentWrites] = new BucketLimitOptions
        {
            PermitLimit = 2,
            AdminPermitLimit = 2,
            GlobalPermitLimit = 10,
            WindowSeconds = 60
        };
        var gate = new InMemoryRateLimitGate();
        var service = new BulkAdmissionService(gate, options, DefaultRateLimitSubjectResolver.Instance,
            new ApiKeyRateLimitOverrides(), new BulkOperationOptions { MaxBatchSize = 10 });
        var http = _apiKeyContext();
        var metadata = new BulkApiMetadata("POST /api/v1/bulk/blog/create", RateLimitBuckets.PostContentWrites,
            10, 300, 60);

        var first = service.Admit(http, metadata, 3);
        Assert.NotNull(first.Lease);
        Assert.Equal(2, first.Lease.Granted);
        Assert.Equal(1, first.Lease.NotGranted);
        Assert.NotNull(first.Lease.RetryAfter);
        Assert.Single(http.Response.Headers.RetryAfter);
        first.Lease.Dispose();

        var second = service.Admit(http, metadata, 2);
        Assert.NotNull(second.Lease);
        Assert.Equal(2, second.Lease.Granted);
        second.Lease.Dispose();

        var capped = service.Admit(http, metadata, 11);
        Assert.Null(capped.Lease);
        Assert.NotNull(capped.Error);
    }

    private static DefaultHttpContext _apiKeyContext()
    {
        var http = new DefaultHttpContext();
        http.User = new ClaimsPrincipal(new ClaimsIdentity([], ApiKeyAuthenticationDefaults.Scheme));
        http.Items[ApiKeyContext.ItemKey] = new ApiKeyContext(
            Guid.NewGuid(), "key", "cssg_test", Guid.NewGuid(),
            new Dictionary<string, ApiKeyPermitPolicy>(StringComparer.OrdinalIgnoreCase)
            {
                [RateLimitBuckets.PostContentWrites] = new(
                    RateLimitBuckets.PostContentWrites, ApiKeyPermitMode.Inherit, null, null, null)
            });
        return http;
    }
}
