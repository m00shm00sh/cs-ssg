using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Media;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;
using MObject = CsSsg.Src.Media.Object;

using CsSsg.Test.Fixtures;
using CsSsg.Test.StreamSupport;
using CsSsg.Test.User;

namespace CsSsg.Test.Media;

public partial class ApiTests
{
    #region scaffolding

    private readonly Func<AppDbContext> _contextFactory;
    private readonly PasswordHasherRegistry _passwordSvc;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ApiTests> _logger;

    private readonly IFusionCache _cache = new FusionCache(new FusionCacheOptions());

    // these two must be static for adequate sharing as xunit seems to be producing multiple instances
    private static int _userCounter;
    private static int _fileCounter;

    const string IMPOSSIBLE_SLUG = "-"; // this slug can never appear because it is invalid

    /// <summary>
    /// Media routing with database-backed storage enabled.
    /// </summary>
    private CsSsg.Src.Media.RoutingExtensionsImpl MediaRouting { get; }

    /// <summary>
    /// Media routing without any storage handler available.
    /// </summary>
    private CsSsg.Src.Media.RoutingExtensionsImpl MediaRoutingNoStorage { get; }

    public ApiTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture,
        ITestOutputHelper outputHelper)
    {
        _loggerFactory = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper));
        fixture.DbContextOptionsBuilder.UseLoggerFactory(_loggerFactory);
        _contextFactory = fixture.CreateContext;
        _passwordSvc = hashingFixture.PasswordSvc;
        _logger = _loggerFactory.CreateLogger<ApiTests>();

        var mediaRouting = new CsSsg.Test.Media.MediaRouting(_loggerFactory);
        MediaRouting = mediaRouting.Shared;
        MediaRoutingNoStorage = mediaRouting.NoStorage;
    }

    private static int _nextUserId => Interlocked.Increment(ref _userCounter);
    private static int _nextFileId => Interlocked.Increment(ref _fileCounter);

    private async Task<(string, ClaimsPrincipal)> _nextUserAsync(AppDbContext continueContext)
    {
        var next = _nextUserId;
        var nextUserId = $"{next:00}";
        _logger.LogInformation("Create user {nextUserId}", nextUserId);
        var user = new Request(Email: $"{nextUserId}@test!media", Password: $"test{nextUserId}");
        var (signupResult, signupClaims) = await DoPostUserSignupActionAsync(continueContext, user,
            _passwordSvc, TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);
        return (user.Email, signupClaims.ToIdentity());
    }

    private static MObject _makeMediaObject(string cType, RepeatingByteStream stream)
        => new(cType, ":inline:", stream.DeclaredLength);

    #endregion
}
