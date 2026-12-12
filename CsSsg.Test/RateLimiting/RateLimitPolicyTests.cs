using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

using CsSsg.Src.Auth;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.User;

namespace CsSsg.Test.RateLimiting;

public class RateLimitPolicyTests
{
    [Fact]
    public void Load_UsesDefaultsAndAppliesPartialOverrides()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:Enabled"] = "false",
                ["RateLimiting:Buckets:view-posts:PermitLimit"] = "7",
                ["RateLimiting:LoginEmail:FailureLimit"] = "3"
            })
            .Build();

        var options = RateLimitOptions.Load(configuration);

        Assert.False(options.Enabled);
        Assert.Equal(7, options.For(RateLimitBuckets.ViewPosts).PermitLimit);
        Assert.Equal(1200, options.For(RateLimitBuckets.ViewPosts).AdminPermitLimit);
        Assert.Equal(60, options.For(RateLimitBuckets.LoginSignup).WindowSeconds);
        Assert.Equal(60, options.Unmatched.PermitLimit);
        Assert.Equal(3, options.LoginEmail.FailureLimit);
        Assert.Equal(900, options.LoginEmail.FailureWindowSeconds);
    }

    [Theory]
    [InlineData(RateLimitBuckets.AdminRoleActions, "AdminUsers")]
    [InlineData(RateLimitBuckets.PostContentWrites, "AdminContent")]
    [InlineData(RateLimitBuckets.PostMetadataWrites, "AdminContent")]
    public void AdminRoleFor_UsesExpectedAdministrativeTier(string bucket, string expected)
        => Assert.Equal(expected, RateLimitBuckets.AdminRoleFor(bucket).ToString());

    [Fact]
    public void BucketPolicy_UsesStandardLimitForRegularUser()
    {
        var options = OptionsWithViewPostLimits(permitLimit: 1, adminPermitLimit: 2);
        using var limiter = CreateLimiter(options, UserWithRoles(isAdminContent: false));

        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.False(limiter.AttemptAcquire().IsAcquired);
    }

    [Fact]
    public void BucketPolicy_UsesAdminLimitForAdminContent()
    {
        var options = OptionsWithViewPostLimits(permitLimit: 1, adminPermitLimit: 2);
        using var limiter = CreateLimiter(options, UserWithRoles(isAdminContent: true));

        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.False(limiter.AttemptAcquire().IsAcquired);
    }

    [Fact]
    public void BucketPolicy_NoLimiterWhenDisabled()
    {
        var options = OptionsWithViewPostLimits(permitLimit: 1, adminPermitLimit: 2);
        options.Enabled = false;

        var partition = RateLimitingExtensions.CreateBucketPartition(options, RateLimitBuckets.ViewPosts,
            ContextFor(UserWithRoles(isAdminContent: false)));
        using var limiter = partition.Factory(partition.PartitionKey);

        for (var i = 0; i < 10; i++)
            Assert.True(limiter.AttemptAcquire().IsAcquired);
    }

    private static RateLimitOptions OptionsWithViewPostLimits(int permitLimit, int adminPermitLimit)
    {
        var options = new RateLimitOptions();
        options.Buckets[RateLimitBuckets.ViewPosts] = new BucketLimitOptions
        {
            PermitLimit = permitLimit,
            AdminPermitLimit = adminPermitLimit,
            GlobalPermitLimit = 100,
            WindowSeconds = 60
        };
        return options;
    }

    private static RateLimiter CreateLimiter(RateLimitOptions options, ClaimsPrincipal user)
    {
        var partition = RateLimitingExtensions.CreateBucketPartition(options, RateLimitBuckets.ViewPosts,
            ContextFor(user));
        return partition.Factory(partition.PartitionKey);
    }

    private static DefaultHttpContext ContextFor(ClaimsPrincipal user) => new()
    {
        User = user,
        RequestServices = new ServiceCollection().BuildServiceProvider()
    };

    private static ClaimsPrincipal UserWithRoles(bool isAdminContent)
    {
        List<Claim> claims = [new(AuthenticationExtensions.UID_CLAIM_NAME, Guid.NewGuid().ToString())];
        if (isAdminContent)
            claims.Add(new Claim("special", RepositoryConstants.TAG_ADMIN_CONTENT));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }
}
