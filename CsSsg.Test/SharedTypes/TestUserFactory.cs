using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Db;
using CsSsg.Src.User;

using CsSsg.Test.User;

namespace CsSsg.Test.SharedTypes;

internal static class TestUserFactory
{
    private static int _userCounter;

    internal static int NextUserId => Interlocked.Increment(ref _userCounter);

    internal static Request NextDetails(string suffix)
    {
        var next = NextUserId;
        return new Request(Email: $"{next:00}@test!{suffix}", Password: $"test{next:00}");
    }

    internal static async Task<(string, ClaimsPrincipal)> SignUpAsync(CsSsg.Src.User.RoutingImpl routing,
        AppDbContext context, ILogger logger, string suffix, CancellationToken token)
    {
        var details = NextDetails(suffix);
        logger.LogInformation("Create user {nextUserId}", details.Email);
        var (signupResult, signupClaims) = await routing.DoPostUserSignupActionAsync(context, details, token);
        Assert.NotNull(signupResult as RedirectHttpResult);
        return (details.Email, signupClaims.ToIdentity());
    }
}
