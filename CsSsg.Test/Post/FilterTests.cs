using System.Security.Claims;
using CsSsg.Src.Auth;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Db;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;
using static CsSsg.Src.Post.FilterConfigurationExtensions;
using static CsSsg.Src.Post.RoutingExtensions;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;

using CsSsg.Test.Fixtures;
using CsSsg.Test.User;
using RepositoryConstants = CsSsg.Src.Post.RepositoryConstants;

namespace CsSsg.Test.Post;

public class FilterTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>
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
    
    public FilterTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture,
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
    
    private static int _nextUserId =>  Interlocked.Increment(ref _userCounter);
    private static int _nextPostId =>  Interlocked.Increment(ref _postCounter);

    private async Task<(string, ClaimsPrincipal)> _nextUserAsync(AppDbContext continueContext)
    {
        var next = _nextUserId;
        var nextUserId = $"{next:00}";
        _logger.LogInformation("Create user {nextUserId}", nextUserId);
        var user = new Request(Email: $"{nextUserId}@test!post.filter", Password: $"test{nextUserId}");
        var (signupResult, signupClaims) = await UserRouting.DoPostUserSignupActionAsync(continueContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);
        return (user.Email, signupClaims.ToIdentity());
    }
#endregion
#region ContentAccessPermissionFilter
    [Fact]
    public async Task TestCreatePost_ThenCheckPermissionsExistOnlyForCreator()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var cfLogger = _loggerFactory.CreateLogger<ContentAccessPermissionFilter>();
        var cfConfig = ContentAccessFilterConfig;
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        var nullUser = AuthenticationExtensions.NullUser;

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug = insertResult.RequireSuccess(_logger, "create-post");
        
        _logger.LogInformation("Fetch permissions");
        var filter = new ContentAccessPermissionFilter(cfLogger, _cache, dbContext);
        var perms = await filter.GetPermissionsAsync(cfConfig, slug, user, TestContext.Current.CancellationToken);
        perms.Match(
            p => Assert.Multiple(
                () => Assert.Equal(AccessLevel.FullControl, p.Item1),
                () => Assert.DoesNotContain(RepositoryConstants.TAG_PUBLIC, p.Item2)),
            () => Assert.Fail("expected permissions but got none"));
        
        _logger.LogInformation("Fetch public permissions");
        var perms2 = await filter.GetPermissionsAsync(cfConfig, slug, nullUser, TestContext.Current.CancellationToken);
        perms2.Match(p => Assert.Equal(AccessLevel.None, p.Item1),
            () => Assert.Fail("expected permissions but got none"));
    }
    
    [Fact]
    public async Task TestCreatePost_ThenMakeItPublic_ThenCheckPermissionsExistForAll()
    {
        await using var dbContext = _contextFactory();
        var rLogger = _loggerFactory.CreateLogger<Routing>();
        var cfLogger = _loggerFactory.CreateLogger<ContentAccessPermissionFilter>();
        var (_, user) = await _nextUserAsync(dbContext);
        var uid = user.RequireUid();
        var nullUser = AuthenticationExtensions.NullUser;

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var insertResult = await PostRouting.DoSubmitBlogEntryCreationAsync(post, uid, dbContext,
            TestContext.Current.CancellationToken);
        var slug = insertResult.RequireSuccess(_logger, "create-post");
        var cToken = new SharedContent.ConcurrencyToken();

        _logger.LogInformation("Set permissions");
        var newTags = new IManageCommand.PostTags(visibility: IManageCommand.PostVisibility.Public);
        var permsResult = await PostRouting.DoSubmitChangeTagsForNameAsync(slug, uid,
            new IManageCommand.SetTags(newTags), cToken, dbContext,
                TestContext.Current.CancellationToken);
        permsResult.IfSome(failCode => Assert.Fail($"expected no error but got {failCode}"));
        
        _logger.LogInformation("Fetch permissions");
        var filter = new ContentAccessPermissionFilter(cfLogger, _cache, dbContext);
        var cfConfig = ContentAccessFilterConfig;
        var perms = await filter.GetPermissionsAsync(cfConfig, slug, user, TestContext.Current.CancellationToken);
        perms. Match(
            p => Assert.Multiple(
                () =>  Assert.Equal(AccessLevel.FullControl, p.Item1),
                () => Assert.Contains(RepositoryConstants.TAG_PUBLIC, p.Item2)),
            () => Assert.Fail("expected permissions but got none"));
        
        _logger.LogInformation("Fetch public permissions");
        var perms2 = await filter.GetPermissionsAsync(cfConfig, slug, nullUser, TestContext.Current.CancellationToken);
        perms2.Match(
            p => Assert.Multiple(
                () =>  Assert.Equal(AccessLevel.Read, p.Item1),
                () => Assert.Contains(RepositoryConstants.TAG_PUBLIC, p.Item2)),
            () => Assert.Fail("expected permissions but got none"));
    }
#endregion
#region WritePermissionFilter
    public static IList<object?[]> TestDataForWritePermissionFilter()
    {
        List<object?[]> l = 
        [ // [ AccessLevel? existingAccess, bool createUser, Type<? : IResult>? ExpectedResult ]
            [ null, false, typeof(NotFound)], // anonymous user attempts to create new post
            [null, true, null], // known user attempts to create new post
        ];
        l.AddRange(
            ((AccessLevel[])[AccessLevel.Read, AccessLevel.None]).SelectMany(a => 
                    (bool[])[false, true],
                // (b=anonymous|known) user attempts to edit post given (a=RO|None) perms
                (a, b) => (object?[])[a, b, typeof(ForbidHttpResult)])
        );
        
        l.AddRange(
            ((AccessLevel[])[AccessLevel.Write, AccessLevel.FullControl]).SelectMany(a => 
                    (bool[])[false, true],
                        // (b=anonymous|known) user attempts to edit post given (a=Wwrite|WritePublic) perms
                        (a, b) => (object?[])[a, b, null])
        );
        return l;
    }

    [Theory]
    [MemberData(nameof(TestDataForWritePermissionFilter))]
    public async Task TestDefaultWritePermissionFilter(object? oExistingAccessLevel, bool createUser, Type? expectedResult)
    {
        await using var dbContext = _contextFactory();
        var user = AuthenticationExtensions.NullUser;
        if (createUser)
            user = (await _nextUserAsync(dbContext)).Item2;
        var wfLogger = _loggerFactory.CreateLogger<WritePermissionFilter>();
        var filter = new WritePermissionFilter(wfLogger, dbContext);
        var wfConfig = WriteFilterConfig;
        var existingAccessLevel = (AccessLevel?)oExistingAccessLevel;
        var result = await filter.VerifyPermissionAsync(wfConfig, existingAccessLevel, "unittest.", user,
            TestContext.Current.CancellationToken);
        if (expectedResult is null)
            result.IfSome(r => Assert.Fail($"expected None but got {r}"));
        else
            result.Match(r => Assert.Equal(expectedResult, r.GetType()),
                () => Assert.Fail("expected {expectedResult} but got None"));
    }

    [InlineData(null, typeof(NotFound))]
    [InlineData(AccessLevel.Read, typeof(ForbidHttpResult))]
    [InlineData(AccessLevel.Write, null)]
    [Theory]
    public async Task TestForbidCreateWritePermissionFilter(object? oExistingAccessLevel, Type? expectedResult)
    {
        await using var dbContext = _contextFactory();
        var user = (await _nextUserAsync(dbContext)).Item2;
        var wfLogger = _loggerFactory.CreateLogger<WritePermissionFilter>();
        var filter = new WritePermissionFilter(wfLogger, dbContext);
        var wfConfig = WriteFilterConfig 
            with { ForbidCreate = true };
        var existingAccessLevel = (AccessLevel?)oExistingAccessLevel;
        var result = await filter.VerifyPermissionAsync(wfConfig, existingAccessLevel, "unittest.", user,
            TestContext.Current.CancellationToken);
        if (expectedResult is null)
            result.IfSome(r => Assert.Fail($"expected None but got {r}"));
        else
            result.Match(r => Assert.Equal(expectedResult, r.GetType()),
                () => Assert.Fail("expected {expectedResult} but got None"));
    }
    
    [InlineData(AccessLevel.Read, typeof(ForbidHttpResult))]
    [InlineData(AccessLevel.Write, typeof(ForbidHttpResult))]
    [InlineData(AccessLevel.FullControl, null)]
    [Theory]
    public async Task TestRestrictedWritePermissionFilter(object? oExistingAccessLevel, Type? expectedResult)
    {
        await using var dbContext = _contextFactory();
        var user = (await _nextUserAsync(dbContext)).Item2;
        var wfLogger = _loggerFactory.CreateLogger<WritePermissionFilter>();
        var filter = new WritePermissionFilter(wfLogger, dbContext);
        var wfConfig = WriteFilterConfig 
            with { AllowedAccessLevelsForExistingContent = [AccessLevel.FullControl] };
        var existingAccessLevel = (AccessLevel?)oExistingAccessLevel;
        var result = await filter.VerifyPermissionAsync(wfConfig, existingAccessLevel, "unittest.", user,
            TestContext.Current.CancellationToken);
        if (expectedResult is null)
            result.IfSome(r => Assert.Fail($"expected None but got {r}"));
        else
            result.Match(r => Assert.Equal(expectedResult, r.GetType()),
                () => Assert.Fail("expected {expectedResult} but got None"));
    }
#endregion
}
