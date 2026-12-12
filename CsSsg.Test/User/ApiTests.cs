using CsSsg.Src.Auth;
using KotlinScopeFunctions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Db;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;
using static CsSsg.Src.User.RoutingExtensions;

using CsSsg.Test.Fixtures;
using CsSsg.Test.SharedTypes;

namespace CsSsg.Test.User;

public partial class ApiTests : IClassFixture<PostgresFixture>, IClassFixture<PasswordHashingFixture>
{
#region scaffolding
    private readonly Func<AppDbContext> _contextFactory;
    private readonly PasswordHasherRegistry _passwordSvc;
    private readonly ILoggerFactory _loggerFactory;
    private readonly ILogger<ApiTests> _logger;
    private readonly IFusionCache _cache = new FusionCache(new FusionCacheOptions());
    private CsSsg.Src.Post.RoutingImpl PostRouting { get; }
    private CsSsg.Src.User.RoutingImpl UserRouting { get; }
    public ApiTests(PostgresFixture fixture, PasswordHashingFixture hashingFixture,
        ITestOutputHelper outputHelper)
    {
        _loggerFactory = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper));
        fixture.DbContextOptionsBuilder.UseLoggerFactory(_loggerFactory);
        _contextFactory = fixture.CreateContext;
        _passwordSvc = hashingFixture.PasswordSvc;
        _logger = _loggerFactory.CreateLogger<ApiTests>();

        PostRouting = new CsSsg.Test.Post.PostRouting(_loggerFactory, _cache).Shared;
        UserRouting = new CsSsg.Test.User.UserRouting(_passwordSvc, _cache, _loggerFactory).Shared;
    }
    
    private Request _nextDetails()
    {
        var details = TestUserFactory.NextDetails("user");
        _logger.LogInformation("Create user {nextUserId}", details.Email);
        return details;
    }
#endregion
#region Signup and login
    [Fact]
    public async Task TestUserSignupThenLoginFlow()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var (signupResult, signupUid) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);

        _logger.LogInformation("Login user");
        var (loginResult, loginUid) = await UserRouting.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(loginResult as RedirectHttpResult);
        
        Assert.Equal(signupUid, loginUid, UserClaimsEqualityComparer.Instance);
    }
    
    [Fact]
    public async Task TestUserSignup_ForbidsDoubleRegistration()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var (signupResult, _) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);
        
        _logger.LogInformation("Attempt to create duplicate user");
        var (signupResult2, _) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        var signupResult2BrF = signupResult2 as BadRequest<Failure>;
        Assert.Equal(Failure.Conflict, signupResult2BrF?.Value);
    }
    
    [Fact]
    public async Task TestUserSignup_ForbidsEmptyEmail()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = new Request(Email: "", Password: "test02a");
        Assert.False(user.IsValid());
        var (signupResult, _) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as BadRequest);
    }
    
    [Fact]
    public async Task TestUserSignup_ForbidsEmptyPassword()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = new Request(Email: "a", Password: "");
        Assert.False(user.IsValid());
        var (signupResult, _) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as BadRequest);
    }
    
    [Fact]
    public async Task TestUserSignup_ForbidsTooLongEmail()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = new Request(Email: new string('a', 260), Password: "test02a");
        var (signupResult, _) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as BadRequest<Failure>);
    }

    [Fact]
    public async Task TestUserLogin_ForbidsFailedLogin_MissingUser()
    {
        await using var dbContext = _contextFactory();
        var user = _nextDetails();

        _logger.LogInformation("Login user");
        var (loginResult, _) = await UserRouting.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(loginResult as ForbidHttpResult);
    }
    
    [Fact]
    public async Task TestUserLogin_ForbidsEmptyEmail()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = new Request(Email: "", Password: "test02a");
        Assert.False(user.IsValid());
        var (signupResult, _) = await UserRouting.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as BadRequest);
    }
    
    [Fact]
    public async Task TestUserLogin_ForbidsEmptyPassword()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = new Request(Email: "a", Password: "");
        Assert.False(user.IsValid());
        var (signupResult, _) = await UserRouting.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as BadRequest);
    }
    
    [Fact]
    public async Task TestUserSignupThenLogin_ForbidsFailedLogin_BadPassword()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var (signupResult, _) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);

        _logger.LogInformation("Login user");
        var (loginResult, _) = await UserRouting.DoPostUserLoginActionAsync(
            dbContext, user with { Password = "test04b" }, TestContext.Current.CancellationToken);
        Assert.NotNull(loginResult as ForbidHttpResult);
    }

    [Fact]
    public async Task TestUserLogin_LocksOutAfterFailureLimit()
    {
        await using var dbContext = _contextFactory();
        var user = _nextDetails();
        var (signupResult, _) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);

        for (var i = 0; i < 5; i++)
        {
            var (failed, _) = await UserRouting.DoPostUserLoginActionAsync(dbContext,
                user with { Password = "wrong" }, TestContext.Current.CancellationToken);
            Assert.NotNull(failed as ForbidHttpResult);
        }

        var (locked, _) = await UserRouting.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        var http = new DefaultHttpContext();
        await locked.ExecuteAsync(http);
        Assert.Equal(StatusCodes.Status429TooManyRequests, http.Response.StatusCode);
        Assert.NotNull(http.Response.Headers.RetryAfter);
    }

    [Fact]
    public async Task TestUserLogin_SuccessfulLoginClearsFailureCounter()
    {
        var options = new RateLimitOptions();
        options.LoginEmail.FailureLimit = 2;
        var routing = new CsSsg.Test.User.UserRouting(_passwordSvc, _cache, _loggerFactory, options).Shared;
        await using var dbContext = _contextFactory();
        var user = _nextDetails();
        var (signupResult, _) = await routing.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);

        var (failed, _) = await routing.DoPostUserLoginActionAsync(dbContext,
            user with { Password = "wrong" }, TestContext.Current.CancellationToken);
        Assert.NotNull(failed as ForbidHttpResult);

        var (firstSuccess, _) = await routing.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(firstSuccess as RedirectHttpResult);

        var (secondFailure, _) = await routing.DoPostUserLoginActionAsync(dbContext,
            user with { Password = "wrong" }, TestContext.Current.CancellationToken);
        Assert.NotNull(secondFailure as ForbidHttpResult);

        var (secondSuccess, _) = await routing.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(secondSuccess as RedirectHttpResult);
    }

    [Fact]
    public async Task TestUserLogin_LockoutExpires()
    {
        var options = new RateLimitOptions();
        options.LoginEmail.FailureLimit = 1;
        options.LoginEmail.FailureWindowSeconds = 1;
        var routing = new CsSsg.Test.User.UserRouting(_passwordSvc, _cache, _loggerFactory, options).Shared;
        await using var dbContext = _contextFactory();
        var user = _nextDetails();
        var (signupResult, _) = await routing.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);

        var (failed, _) = await routing.DoPostUserLoginActionAsync(dbContext,
            user with { Password = "wrong" }, TestContext.Current.CancellationToken);
        Assert.NotNull(failed as ForbidHttpResult);

        var (locked, _) = await routing.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        var lockedHttp = new DefaultHttpContext();
        await locked.ExecuteAsync(lockedHttp);
        Assert.Equal(StatusCodes.Status429TooManyRequests, lockedHttp.Response.StatusCode);

        await Task.Delay(TimeSpan.FromMilliseconds(1200), TestContext.Current.CancellationToken);

        var (afterExpiry, _) = await routing.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(afterExpiry as RedirectHttpResult);
    }

    [Fact]
    public async Task TestUserLogin_LockoutNormalizesEmail()
    {
        var options = new RateLimitOptions();
        options.LoginEmail.FailureLimit = 1;
        var routing = new CsSsg.Test.User.UserRouting(_passwordSvc, _cache, _loggerFactory, options).Shared;
        await using var dbContext = _contextFactory();
        var user = _nextDetails();
        var (signupResult, _) = await routing.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);

        var variant = user with { Email = " " + user.Email.ToUpperInvariant() + " ", Password = "wrong" };
        var (failed, _) = await routing.DoPostUserLoginActionAsync(dbContext, variant,
            TestContext.Current.CancellationToken);
        Assert.NotNull(failed as ForbidHttpResult);

        var (locked, _) = await routing.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        var http = new DefaultHttpContext();
        await locked.ExecuteAsync(http);
        Assert.Equal(StatusCodes.Status429TooManyRequests, http.Response.StatusCode);
    }
#endregion
#region user details
    [Fact]
    public async Task TestUserSignupThenLoginThenModifyFlow()
    {
        var utcNow = DateTime.UtcNow;
        
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var (signupResult, signupUser) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);

        _logger.LogInformation("Login user");
        var (loginResult, loginUser) = await UserRouting.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(loginResult as RedirectHttpResult);
        var loginUid = loginUser.Id;
        
        Assert.Equal(signupUser, loginUser, UserClaimsEqualityComparer.Instance);
        
        _logger.LogInformation("Get user details");
        var detailsResult = await DoGetUserModifyPageAsync(loginUid, dbContext, TestContext.Current.CancellationToken);
        var detailsEntry = (detailsResult.Result as Ok<UserEntry>)?.Value;
        Assert.NotNull(detailsEntry);
        
        // compensate for system load by assuming that the database is within an hour of app
        var cTimeDiff = ((detailsEntry.Value.CreatedAt.DateTime - utcNow).TotalHours).Let(Math.Abs);
        Assert.InRange(cTimeDiff, 0, 1);
        var mTimeDiff = detailsEntry.Value.Let(d => d.UpdatedAt - d.CreatedAt);
        
        // we should only have nonzero time delta after *update* not *insert*
        Assert.Equal(0, mTimeDiff.TotalSeconds);
        
        _logger.LogInformation("Modify user");
        var modifyResult = await UserRouting.DoPostUserModifyActionAsync(loginUid, user with { Password = "test04a" },
            dbContext, TestContext.Current.CancellationToken);
        Assert.NotNull(modifyResult.Result as RedirectHttpResult);
    }
    
    [Fact]
    public async Task TestUserSignup_ThenLogin_ThenModify_Commits()
    {
        var utcNow = DateTime.UtcNow;
        
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var (signupResult, signupUC) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        signupUC.Roles.Sort();
        Assert.NotNull(signupResult as RedirectHttpResult);

        _logger.LogInformation("Login user");
        var (loginResult, loginUC) = await UserRouting.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(loginResult as RedirectHttpResult);
        loginUC.Roles.Sort();
        var uid = loginUC.Id;
        
        Assert.Equal(signupUC, loginUC, UserClaimsEqualityComparer.Instance);
        
        _logger.LogInformation("Get user details");
        var detailsResult = await DoGetUserModifyPageAsync(uid, dbContext, TestContext.Current.CancellationToken);
        var detailsEntry = (detailsResult.Result as Ok<UserEntry>)?.Value;
        Assert.NotNull(detailsEntry);
        
        // compensate for system load by assuming that the database is within an hour of app
        var cTimeDiff = ((detailsEntry.Value.CreatedAt.DateTime - utcNow).TotalHours).Let(Math.Abs);
        Assert.InRange(cTimeDiff, 0, 1);
        var mTimeDiff = detailsEntry.Value.Let(d => d.UpdatedAt - d.CreatedAt);
        
        // we should only have nonzero time delta after *update* not *insert*
        Assert.Equal(0, mTimeDiff.TotalSeconds);
        
        _logger.LogInformation("Modify user");
        var u2 = _nextDetails();
        var modifyResult = await UserRouting.DoPostUserModifyActionAsync(uid, u2, dbContext,
            TestContext.Current.CancellationToken);
        Assert.NotNull(modifyResult.Result as RedirectHttpResult);
        
        _logger.LogInformation("Login as new user");
        var (loginResult2, loginUC2) = await UserRouting.DoPostUserLoginActionAsync(dbContext, u2,
            TestContext.Current.CancellationToken);
        Assert.NotNull(loginResult2 as RedirectHttpResult);
        Assert.Equal(signupUC, loginUC2, UserClaimsEqualityComparer.Instance);
        
        _logger.LogInformation("Attempt login as old user");
        var (login3, _) = await UserRouting.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(login3 as ForbidHttpResult);
    }

    [Fact]
    public async Task TestGetUserDetails_FailsForMissingUser()
    {
        await using var dbContext = _contextFactory();
        var invalidUser = Guid.Empty;

        var detailsResult = await DoGetUserModifyPageAsync(invalidUser, dbContext,
            TestContext.Current.CancellationToken);
        var exp403 = detailsResult.Result as ForbidHttpResult;
        Assert.NotNull(exp403);
    }

    [Fact]
    public async Task TestSetUserDetails_ForbidsTooLongEmail()
    {
        await using var dbContext = _contextFactory();
        var uid = Guid.Empty;
        var user = new Request(Email: new string('b', 260), Password: "test06");
        _logger.LogInformation("Modify user");
        var detailsResult = await UserRouting.DoPostUserModifyActionAsync(uid, user, dbContext,
            TestContext.Current.CancellationToken);
        var exp400 = detailsResult.Result as BadRequest;
        Assert.NotNull(exp400);
    }  
    
    [Fact]
    public async Task TestSetUserDetails_ForbidsInvalidUid()
    {
        await using var dbContext = _contextFactory();
        var uid = Guid.Empty;
        _logger.LogInformation("Modify user");
        var user = _nextDetails();
        var detailsResult = await UserRouting.DoPostUserModifyActionAsync(uid, user, dbContext,
            TestContext.Current.CancellationToken);
        var exp400 = detailsResult.Result as BadRequest;
        Assert.NotNull(exp400);
    }
#endregion
#region Create new post permissions
    [Fact]
    public async Task TestCreatedUser_ShouldBeAbleToCreateNewPost()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var uReq = _nextDetails();
        var (signupResult, signupUC) = await UserRouting.DoPostUserSignupActionAsync(dbContext, uReq,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);
        var user = signupUC.ToIdentity();
            
        _logger.LogInformation("Check perms");
        var perms = await dbContext.DoesUserHaveCreatePermissionAsync(user, TestContext.Current.CancellationToken);
        Assert.True(perms);
    }
    
    [Fact]
    public async Task TestEmptyUser_ShouldNotBeAbleToCreateNewPost()
    {
        await using var dbContext = _contextFactory();
        var nullUser = AuthenticationExtensions.NullUser;
        var perms = await dbContext.DoesUserHaveCreatePermissionAsync(nullUser, TestContext.Current.CancellationToken);
        Assert.False(perms);
    }
#endregion
#region Delete user
    [Fact]
    public async Task TestUserSignup_ThenDeletionFlow()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var uReq = _nextDetails();
        var (signupResult, signupUC) = await UserRouting.DoPostUserSignupActionAsync(dbContext, uReq,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);
                
        var deleteResult = await DoDeleteUserAsync(signupUC.ToIdentity(), uReq.Email, dbContext,
            TestContext.Current.CancellationToken);
        Assert.NotNull(deleteResult as NoContent);
    }
    
    [Fact]
    public async Task TestUserSignup_ThenDeletion_Commits()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var (signupResult, signupUC) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);
        _logger.LogInformation("Delete user");
        var deleteResult = await DoDeleteUserAsync(signupUC.ToIdentity(), user.Email, dbContext,
            TestContext.Current.CancellationToken);
        Assert.NotNull(deleteResult as NoContent);
        _logger.LogInformation("Attempt login");
        var (loginResult, _) = await UserRouting.DoPostUserLoginActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(loginResult as ForbidHttpResult);
    }
    
    [Fact]
    public async Task TestUserDelete_FailsForMissingEmail()
    {
        await using var dbContext = _contextFactory();
        var emptyUser = new RepositorySupport.UserClaims(Guid.Empty, []).ToIdentity();
        var deleteResult = await DoDeleteUserAsync(emptyUser, "@/", dbContext, TestContext.Current.CancellationToken);
        Assert.NotNull(deleteResult as NotFound);
    }
    
    [Fact]
    public async Task TestUserDelete_FailsForInvalidUid()
    {
        await using var dbContext = _contextFactory();
        _logger.LogInformation("Create user");
        var user = _nextDetails();
        var (signupResult, signupUid) = await UserRouting.DoPostUserSignupActionAsync(dbContext, user,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);
            
        var emptyUser = new RepositorySupport.UserClaims(Guid.Empty, []).ToIdentity();
        var deleteResult = await DoDeleteUserAsync(emptyUser, user.Email, dbContext,
            TestContext.Current.CancellationToken);
        Assert.NotNull(deleteResult as ForbidHttpResult);
    }
#endregion
#region Admin users
    private async Task<(Request, RepositorySupport.UserClaims)> _signupUserAsync(AppDbContext dbContext)
    {
        var request = _nextDetails();
        var (signupResult, claims) = await UserRouting.DoPostUserSignupActionAsync(dbContext, request,
            TestContext.Current.CancellationToken);
        Assert.NotNull(signupResult as RedirectHttpResult);
        return (request, claims);
    }

    [Fact]
    public async Task TestAdminUsers_CanDeleteAnotherUser()
    {
        await using var dbContext = _contextFactory();
        var (_, adminClaims) = await _signupUserAsync(dbContext);
        var (target, _) = await _signupUserAsync(dbContext);
        var admin = await dbContext.GrantRolesAndRefreshClaimsAsync(adminClaims.ToIdentity(),
            TestContext.Current.CancellationToken,
            (RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_USERS));

        var deleteResult = await DoDeleteUserAsync(admin, target.Email, dbContext,
            TestContext.Current.CancellationToken);
        Assert.NotNull(deleteResult as NoContent);
    }

    [Fact]
    public async Task TestAdminUsers_CannotDeleteAnotherUserWithoutRole()
    {
        await using var dbContext = _contextFactory();
        var (_, userClaims) = await _signupUserAsync(dbContext);
        var (target, _) = await _signupUserAsync(dbContext);

        var deleteResult = await DoDeleteUserAsync(userClaims.ToIdentity(), target.Email, dbContext,
            TestContext.Current.CancellationToken);
        Assert.NotNull(deleteResult as ForbidHttpResult);
    }

    [Fact]
    public async Task TestAdminUsers_ReplacesNonAdminRolesAndPreservesAdminRoles()
    {
        await using var dbContext = _contextFactory();
        var (_, adminClaims) = await _signupUserAsync(dbContext);
        var (target, targetClaims) = await _signupUserAsync(dbContext);
        var admin = await dbContext.GrantRolesAndRefreshClaimsAsync(adminClaims.ToIdentity(),
            TestContext.Current.CancellationToken,
            (RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_USERS));
        _ = await dbContext.GrantRolesAndRefreshClaimsAsync(targetClaims.ToIdentity(),
            TestContext.Current.CancellationToken,
            (RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_CONTENT));

        var desiredRoles = new List<(RoleNamespace, string)>
        {
            (RoleNamespace.View, "public"),
            (RoleNamespace.Edit, "editors"),
            (RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_USERS)
        };
        var updateResult = await DoReplaceUserRolesAsync(admin, target.Email, desiredRoles, dbContext,
            TestContext.Current.CancellationToken);
        Assert.True(updateResult.IsNone, $"role update failed: {updateResult}");

        var entry = (await dbContext.FindEntryForUserByEmailAsync(target.Email,
            TestContext.Current.CancellationToken)).Match(e => e, () => throw new InvalidOperationException());
        Assert.Contains((RoleNamespace.View, "public"), entry.Roles);
        Assert.Contains((RoleNamespace.Edit, "editors"), entry.Roles);
        Assert.DoesNotContain((RoleNamespace.Search, "public"), entry.Roles);
        // the desired admin grant was filtered out, but the existing admin role was preserved
        Assert.Contains((RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_CONTENT), entry.Roles);
        Assert.DoesNotContain((RoleNamespace.Special, RepositoryConstants.TAG_ADMIN_USERS), entry.Roles);
    }

    [Fact]
    public async Task TestUserSnapshotCache_StaysStaleUntilExplicitlyInvalidated()
    {
        await using var dbContext = _contextFactory();
        var (request, claims) = await _signupUserAsync(dbContext);
        var uid = claims.Id;

        var initial = await UserSnapshotCache.GetAsync(_cache, dbContext, uid,
            TestContext.Current.CancellationToken);
        Assert.NotNull(initial);
        Assert.Equal(1, initial.PVer);

        var currentRoles = (await dbContext.FindEntryForUserAsync(uid,
                TestContext.Current.CancellationToken))
            .Match(e => e.Roles, () => throw new InvalidOperationException("user disappeared"));
        var grantResult = await dbContext.SetUserRolesAsync(uid,
            [..currentRoles, (RoleNamespace.Edit, "cached-role")],
            TestContext.Current.CancellationToken);
        Assert.True(grantResult.IsNone);

        var stillCached = await UserSnapshotCache.GetAsync(_cache, dbContext, uid,
            TestContext.Current.CancellationToken);
        Assert.NotNull(stillCached);
        Assert.Equal(initial.PVer, stillCached.PVer);
        Assert.DoesNotContain((RoleNamespace.Edit, "cached-role"), stillCached.Roles);

        await UserCacheInvalidation.InvalidateAllForEmailAsync(_cache, dbContext, request.Email,
            TestContext.Current.CancellationToken);
        var refreshed = await UserSnapshotCache.GetAsync(_cache, dbContext, uid,
            TestContext.Current.CancellationToken);
        Assert.NotNull(refreshed);
        Assert.Equal(initial.PVer + 1, refreshed.PVer);
        Assert.Contains((RoleNamespace.Edit, "cached-role"), refreshed.Roles);
    }

    [Fact]
    public async Task TestUserCacheInvalidation_RemovesAllPerUserCaches()
    {
        var uid = Guid.NewGuid();
        var cache = new FusionCache(new FusionCacheOptions());
        var keys = new[]
        {
            ($"auth-user/{uid}", $"auth-user/{uid}"),
            ($"listing/{uid}", $"listing/{uid}"),
            ($"listing-media/{uid}", $"listing-media/{uid}")
        };
        foreach (var (key, tag) in keys)
            await cache.SetAsync(key, "cached", tags: [tag], token: TestContext.Current.CancellationToken);

        await UserCacheInvalidation.InvalidateAllForUserAsync(cache, uid,
            TestContext.Current.CancellationToken);

        foreach (var (key, _) in keys)
        {
            var entry = await cache.TryGetAsync<string>(key, token: TestContext.Current.CancellationToken);
            Assert.False(entry.HasValue);
        }
    }

    [Fact]
    public async Task TestAdminUsers_NonAdminCannotChangeRoles()
    {
        await using var dbContext = _contextFactory();
        var (_, userClaims) = await _signupUserAsync(dbContext);
        var (target, _) = await _signupUserAsync(dbContext);

        var updateResult = await DoReplaceUserRolesAsync(userClaims.ToIdentity(), target.Email,
            [(RoleNamespace.View, "public")], dbContext, TestContext.Current.CancellationToken);
        Assert.True(updateResult.IsSome, "expected the role update to be rejected");
    }
#endregion
}
