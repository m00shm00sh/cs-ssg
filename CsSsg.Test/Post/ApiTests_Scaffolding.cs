using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using LanguageExt;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MoreLinq;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;
using RepositoryExtensions = CsSsg.Src.Post.RepositoryExtensions;
using static CsSsg.Src.Post.IManageCommand;
using IRevision = CsSsg.Src.Post.IRevisionWithAuthor;
using static CsSsg.Src.Post.RoutingExtensions;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;

using CsSsg.Test.Fixtures;
using CsSsg.Test.SharedTypes;
using CsSsg.Test.User;

namespace CsSsg.Test.Post;

public partial class ApiTests
{
    #region scaffolding

    private readonly Func<AppDbContext> _contextFactory;
    private readonly PasswordHasherRegistry _passwordSvc;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ApiTests> _logger;

    private readonly IFusionCache _cache = new FusionCache(new FusionCacheOptions());

    private CsSsg.Src.Post.RoutingImpl PostRouting { get; }
    private CsSsg.Src.User.RoutingImpl UserRouting { get; }

    // these two must be static for adequate sharing as xunit seems to be producing multiple instances
    private static int _userCounter;
    private static int _postCounter;

    const string IMPOSSIBLE_SLUG = "-"; // this slug can never appear because it is invalid

    public ApiTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture,
        ITestOutputHelper outputHelper)
    {
        _loggerFactory = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper));
        fixture.DbContextOptionsBuilder.UseLoggerFactory(_loggerFactory);
        _contextFactory = fixture.CreateContext;
        _passwordSvc = hashingFixture.PasswordSvc;
        _logger = _loggerFactory.CreateLogger<ApiTests>();

        PostRouting = new CsSsg.Test.Post.PostRouting(_loggerFactory, _cache).Shared;
        UserRouting = new CsSsg.Test.User.UserRouting(_passwordSvc, _cache).Shared;
    }

    private static int _nextUserId => Interlocked.Increment(ref _userCounter);
    private static int _nextPostId => Interlocked.Increment(ref _postCounter);

    private async Task<(string, ClaimsPrincipal)> _nextUserAsync(AppDbContext continueContext)
    {
        var next = _nextUserId;
        var nextUserId = $"{next:00}";
        _logger.LogInformation("Create user {nextUserId}", nextUserId);
        var user = new Request(Email: $"{nextUserId}@test!post", Password: $"test{nextUserId}");
        var (signupResult, signupClaims) = await UserRouting.DoPostUserSignupActionAsync(continueContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);
        return (user.Email, signupClaims.ToIdentity());
    }

    private async Task _changePostTagsAsync(string slug, Guid uid, SharedContent.ConcurrencyToken cToken,
        AppDbContext dbContext, ILogger<Routing> rLogger)
    {
        (await PostRouting.DoSubmitChangeTagsForNameAsync(slug, uid,
                new SetTags(new PostTags(PostVisibility.Public)), cToken, dbContext,
                TestContext.Current.CancellationToken))
            .RequireSuccess(_logger, "chtag");
    }

    #endregion
}

internal static class ResultExtensions
{
    private static void CheckType<T>()
    {
        if (!(typeof(T).IsEnum || typeof(T).IsValueType || typeof(T) == typeof(string)))
            throw new InvalidOperationException(
                "this validator is broken because it uses Assert.True(==, failMessage) instead of " +
                "Assert.Equal as for custom message in order to preserve parameter op");
    }

    extension<TR>(Either<Failure, TR> eitherResult)
    {
        internal TR RequireSuccess(ILogger logger, string op)
        {
            TR result = default!;
            eitherResult.Match(
                succ => result = succ,
                fail => Assert.Fail($"{op} failed: {fail}")
            );
            logger.LogInformation("{op} success: {insertResult}", op, result);
            return result;
        }

        internal void RequireFailure(ILogger logger, string op, Failure expCode)
        {
            CheckType<Failure>();
            eitherResult.Match(
                succ => Assert.Fail($"{op}: expected fail={expCode} but got success={succ}"),
                fail => Assert.True(fail == expCode, $"{op}: expected fail={expCode} but got {fail}")
            );
        }
    }

    extension(Option<Failure> maybeResult)
    {
        internal void RequireSuccess(ILogger logger, string op)
        {
            maybeResult.Match(
                f => Assert.Fail($"{op} failed: {f}"),
                () => logger.LogInformation($"{op} success"));
        }

        internal void RequireFailure(ILogger logger, string op, Failure expCode)
        {
            CheckType<Failure>();
            maybeResult.Match(
                f => Assert.True(f == expCode, "${op} failed but with code ${f}"),
                () => Assert.Fail($"{op} succeeded but expected fail={expCode}"));
        }
    }
}
