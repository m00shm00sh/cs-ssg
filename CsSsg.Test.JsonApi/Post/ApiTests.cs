using System.Diagnostics.CodeAnalysis;
using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using AppDbContext = CsSsg.Src.Db.AppDbContext;
using CsSsg.Src.Post;
using IRevision = CsSsg.Src.Post.IRevisionWithAuthor;
using static CsSsg.Src.Post.IManageCommand;
using CsSsg.Src.User;
using Request = CsSsg.Src.User.Request;

using CsSsg.Test.Db;
using CsSsg.Test.JsonApi.Fixture;
using CsSsg.Test.JsonApi.Http;
using CsSsg.Test.Post;
using LibApiTests = CsSsg.Test.Post.ApiTests;
using CsSsg.Test.SharedTypes;

using static CsSsg.Test.JsonApi.Http.RequestUtils;

namespace CsSsg.Test.JsonApi.Post;

public class ApiTests : IClassFixture<PostgresFixture>
{
    #region scaffolding

    private readonly ILogger<ApiTests> _logger;
    private readonly HttpClient _client;
    private readonly PostgresFixture _dbFixture;

    // this must be static for adequate sharing as xunit seems to be producing multiple instances
    private static int _userCounter;
    private static int _postCounter;

    public ApiTests(PostgresFixture fixture, ITestOutputHelper outputHelper)
    {
        _dbFixture = fixture;
        var factory = new WebAppFactory(outputHelper, fixture);
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions()
        {
            AllowAutoRedirect = false,
            HandleCookies = false
        });
        // the logger for the test function itself, not to be confused with the logger configured for asp.net up above
        _logger = LoggerFactory.Create(builder => builder.AddXUnit(outputHelper)).CreateLogger<ApiTests>();
    }

    private static int _nextUserId => Interlocked.Increment(ref _userCounter);
    private static int _nextPostId => Interlocked.Increment(ref _postCounter);

    private record struct LoggedInUser(Request Details, string Bearer);

    private async Task<LoggedInUser> _nextSignedUpUserAsync(CancellationToken token)
    {
        var user = _nextDetails();
        var response = await _client.ApiPostJsonAsync("/auth/signup", user, token: token);
        response.EnsureSuccessStatusCode();
        var body = await response.ReadAsJsonAsync<LoginResponse>(token);
        Assert.False(string.IsNullOrWhiteSpace(body.Token));
        return new LoggedInUser(user, body.Token);
    }

    private Request _nextDetails()
    {
        var next = _nextUserId;
        var nextUserId = $"{next:00}";
        _logger.LogInformation("Create user {nextUserId}", nextUserId);
        return new Request(Email: $"{nextUserId}@test!json!post", Password: $"test{nextUserId}");
    }

    #endregion

    #region Create and view post

    [Fact]
    public async Task TestCreatePost_RequiresAuth()
    {
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonAsync("/blog", post, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestSignup_ThenCreatePost()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TestSignup_ThenCreatePost_ThenCheckListing()
    {
        var (user, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Fetch listing");
        response = await _client.ApiGetWithOptionsAsync("/blog", new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        var entries = await response.ReadAsJsonAsync<List<Entry>>(TestContext.Current.CancellationToken);
        Assert.NotNull(entries);
        Assert.NotEmpty(entries);
        _ = entries.First(e =>
            e.Slug == slugName
            && e.LatestTitle == post.Title
            && e.AuthorHandle == user.Email
            && e.RevisionCount == 1
            && !e.IsPublic());
    }

    [Fact]
    public async Task TestSignup_ThenCreatePosts_ThenCheckListingForUser()
    {
        var (user1, token1) = await _nextSignedUpUserAsync(CancellationToken.None);
        var (user2, token2) = await _nextSignedUpUserAsync(CancellationToken.None);

        var entries = await AsyncEnumerable.Range(0, 4).Select(async (i, _, _) =>
        {
            var doPublic = (i & 1) != 0;
            var whichBearer = (i & 2) == 0 ? token1 : token2;
            _logger.LogInformation("post {}: create", i);
            var title = $"Hello _{_nextPostId}";
            var response = await _client.ApiPostJsonWithBearerAsync("/blog", whichBearer,
                new Contents(title, "# World"));
            response.EnsureSuccessStatusCode();
            var slugName = await response.ReadAsJsonAsync<string>();

            if (doPublic)
            {
                _logger.LogInformation("post {}: chperm", i);
                var cmd = new SetTags(new PostTags
                {
                    Visibility = PostVisibility.Public
                });
                response = await _client.ApiPostJsonWithBearerAsync(
                    $"/blog/{slugName}/tags", whichBearer, cmd);
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            }

            return slugName;
        }).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var blogUrl = "/blog";

        var tab = new[]
        {
            new { name = "listing_u1_uo", cookie = token1, qUser = user1.Email, expIndices = new[] { 0, 1 } },
            new { name = "listing_u1_u2o", cookie = token1, qUser = user2.Email, expIndices = new[] { 3 } }
        };

        await Assert.AllAsync(tab, async arg =>
        {
            var got = await FetchSlugs(arg.cookie, arg.qUser);
            var exp = entries.SelectIndices(arg.expIndices);
            Assert.Equal(exp.Order(), got.Order());
        });
        return;

        [SuppressMessage("ReSharper", "VariableHidesOuterVariable")]
        async Task<IEnumerable<string>> FetchSlugs(string? bearer, string? qUser)
        {
            var uri = blogUrl;
            if (qUser is not null)
                uri += "?user=" + WebUtility.UrlEncode(qUser);
            var response = await _client.ApiGetWithOptionsAsync(uri, new GetOptions { Bearer = bearer });
            var listing = await response.ReadAsJsonAsync<List<Entry>>();
            var got = listing!.Select(s => s.Slug);
            return got.Where(entries.Contains);
        }
    }

    [InlineData(false, HttpStatusCode.OK)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [Theory]
    public async Task TestSignup_ThenCreatePost_ThenViewIt(bool publicFetch, HttpStatusCode expStatus)
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Fetch post");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}", new GetOptions
        {
            Bearer = !publicFetch ? token : null
        }, token: TestContext.Current.CancellationToken);
        if ((int)expStatus is >= 200 and <= 299)
        {
            response.EnsureSuccessStatusCode();
            var contents = await response.ReadAsJsonAsync<Contents>(TestContext.Current.CancellationToken);
            contents = contents.WithDiscardedModifyTime();
            Assert.Equal(post, contents);
        }
        else
            Assert.Equal(expStatus, response.StatusCode);
    }

    [InlineData(false, HttpStatusCode.NotModified)]
    [InlineData(true, HttpStatusCode.Forbidden)]
    [Theory]
    public async Task TestSignup_ThenCreatePost_ThenViewIt_SkipsConditionally(bool publicRefetch,
        HttpStatusCode expStatus)
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);
        var fetchUrl = $"/blog/{slugName}";

        _logger.LogInformation("Fetch post");
        response = await _client.ApiGetWithOptionsAsync(fetchUrl, new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var lastModified = response.Content.Headers.LastModified;

        _logger.LogInformation("Fetch entry conditionally");
        response = await _client.ApiGetWithOptionsAsync(fetchUrl, new GetOptions
        {
            Bearer = !publicRefetch ? token : null,
            IfModifiedSince = lastModified
        }, token: TestContext.Current.CancellationToken);
        Assert.Equal(expStatus, response.StatusCode);
    }

    [Fact]
    public async Task TestSignup_ThenCreatePost_ThenFetchAfterOutOfBandUpdate_Recovers()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);
        Assert.NotNull(slugName);
        var fetchUrl = $"/blog/{slugName}";

        // hitting the stats endpoint primes access-post/{slug} but leaves md/ and html.body/ cold
        _logger.LogInformation("Prime access cache");
        response = await _client.ApiGetWithOptionsAsync($"{fetchUrl}/stats", new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        _logger.LogInformation("Advance pver out-of-band to leave the cached permissions stale");
        await using (var db = new AppDbContext(_dbFixture.DbContextOptionsBuilder.Options))
        {
            await db.Posts
                .Where(p => p.Slug == slugName)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.PVer, p => p.PVer + 1), cancellationToken: TestContext.Current.CancellationToken);
        }

        _logger.LogInformation("Fetch post with stale permissions");
        response = await _client.ApiGetWithOptionsAsync(fetchUrl, new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var contents = await response.ReadAsJsonAsync<Contents>(TestContext.Current.CancellationToken);
        Assert.Equal(post.Title, contents.Title);
    }

    [Fact]
    public async Task TestSignup_ThenCreatePost_ThenStatsAfterOutOfBandDelete_ReturnsNotFound()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);
        Assert.NotNull(slugName);
        var fetchUrl = $"/blog/{slugName}";

        // a content GET primes access-post/{slug} but not the revisions cache used by the stats endpoint
        _logger.LogInformation("Prime access cache");
        response = await _client.ApiGetWithOptionsAsync(fetchUrl, new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        _logger.LogInformation("Delete post out-of-band without invalidating the access cache");
        await using (var db = new AppDbContext(_dbFixture.DbContextOptionsBuilder.Options))
        {
            await db.Posts.Where(p => p.Slug == slugName).ExecuteDeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
        }

        _logger.LogInformation("Stats for deleted post with stale permissions");
        response = await _client.ApiGetWithOptionsAsync($"{fetchUrl}/stats", new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    #endregion

    #region Update post

    [Fact]
    public async Task TestSignup_ThenCreatePost_ThenUpdatePostWithoutAuth_Fails()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Attempt to publicly update");
        post = new Contents($"Hello {_nextPostId}", "# Universe");
        response = await _client.ApiPutJsonAsync($"/blog/{slugName}", post, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestSignup_ThenCreatePost_ThenUpdateIt()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Update");
        post = new Contents($"Hello {_nextPostId}", "# Universe");
        response = await _client.ApiPutJsonWithBearerAsync($"/blog/{slugName}", token, post, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task TestSignup_ThenCreatePost_ThenUpdateIt_ThenCheckListing()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Update");
        post = new Contents($"Hello {_nextPostId}", "# Universe");
        response = await _client.ApiPutJsonWithBearerAsync($"/blog/{slugName}", token, post, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Check listing");
        response = await _client.ApiGetWithOptionsAsync("/blog", new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var entries = await response.ReadAsJsonAsync<List<Entry>>(TestContext.Current.CancellationToken);
        Assert.NotNull(entries);
        Assert.NotEmpty(entries);
        _ = entries.First(e =>
            e.Slug == slugName
            && e.LatestTitle == post.Title
            && e.RevisionCount == 2
            && !e.IsPublic());
    }

    [Fact]
    public async Task TestSignup_ThenCreatePost_ThenUpdateIt_ThenViewIt()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Update");
        post = new Contents($"Hello {_nextPostId}", "# Universe");
        response = await _client.ApiPutJsonWithBearerAsync($"/blog/{slugName}", token, post, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Fetch post");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}", new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var contents = await response.ReadAsJsonAsync<Contents>(TestContext.Current.CancellationToken);
        contents = contents.WithDiscardedModifyTime();
        Assert.Equal(post, contents);
    }

    [Fact]
    public async Task TestSignup_ThenCreatePost_ThenUpdateIt_ThenFetchRevisions()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);
        var slugRef = RefBox.Create("");

        var sentData = await AsyncEnumerable.Range(1, 2).Select(async (r, _, _) =>
        {
            switch (r)
            {
                case 1:
                    _logger.LogInformation("Create post");
                    var post = new Contents($"Hello {_nextPostId}", "# World");
                    var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post);
                    response.EnsureSuccessStatusCode();
                    var slugName = await response.ReadAsJsonAsync<string>();
                    slugRef.Value = slugName!;
                    return post;
                case 2:
                    var slug = slugRef.AssertedValue(string.IsNullOrEmpty, invert: true);
                    _logger.LogInformation("Update");
                    var post2 = new Contents($"Hello {_nextPostId}", "# Universe");
                    response = await _client.ApiPutJsonWithBearerAsync($"/blog/{slug}", token, post2);
                    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                    return post2;
                default:
                    throw new InvalidOperationException($"unexpected case {r}");
            }
        }).ToListAsync(cancellationToken: TestContext.Current.CancellationToken);

        var tab = new[]
        {
            new { Revision = 1, ExpStatus = HttpStatusCode.OK },
            new { Revision = 3, ExpStatus = HttpStatusCode.NotFound }
        };

        await Assert.AllAsync(tab, async arg =>
        {
            _logger.LogInformation("Fetch revision {}", arg.Revision);
            var slug = slugRef.AssertedValue(string.IsNullOrEmpty, invert: true);

            var response = await _client.ApiGetWithOptionsAsync($"/blog/{slug}?revision={arg.Revision}",
                new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
            switch (arg.ExpStatus)
            {
                case HttpStatusCode.OK:
                    response.EnsureSuccessStatusCode();
                    var contents = await response.ReadAsJsonAsync<Contents>(TestContext.Current.CancellationToken);
                    contents = contents.WithDiscardedModifyTime();
                    Assert.Equal(sentData[arg.Revision - 1], contents);
                    break;
                default:
                    Assert.Equal(arg.ExpStatus, response.StatusCode);
                    break;
            }
        });
    }

    #endregion

    #region Post stats tests

    [Fact]
    public async Task TestCreatePost_ThenGetItsStats()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Fetch stats");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}/stats", new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var stats = await response.ReadAsJsonAsync<Stats>(TestContext.Current.CancellationToken);
        // reminder: revision fetch has order by descending
        var lastRev = stats.Revisions
            .OfType<Revision>()
            .First();
        Assert.Equal(post.Title, lastRev.Title);
        Assert.Equal(post.Body.Length, lastRev.ContentLength);
        Assert.Equal(new PostTags(), stats.Tags, PostTagsEqualityComparer.Instance);
    }

    [Fact]
    public async Task TestCreatePost_ThenGetItsStats_RequiresAuth()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Attempt to fetch stats");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}/stats", token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [InlineData(PostVisibility.Public)]
    [InlineData(PostVisibility.Unlisted)]
    [Theory]
    public async Task TestCreatePost_ThenChangeItsVisibility_ThenViewItsStatsPublicly(PostVisibility newVisibility)
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Change perms");
        var cmd = new SetTags(new PostTags
        {
            Visibility = newVisibility
        });
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/tags", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("View stats publicly");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}/stats", token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
    
    #endregion

    #region Rename post tests

    [Fact]
    public async Task TestCreatePost_ThenRenameIt()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Rename entry");
        var newSlug = $"<Hello -{_nextPostId}>";
        var cmd = new IManageCommand.Rename(newSlug);
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/rename", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenRenameIt_RequiresAuth()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Attempt to rename entry");
        var newSlug = $"<Hello -{_nextPostId}>";
        var cmd = new IManageCommand.Rename(newSlug);
        response = await _client.ApiPostJsonAsync($"/blog/{slugName}/rename", cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenRename_ThenFetchIt_FailsForOldName()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Rename entry");
        var newSlug = $"<Hello -{_nextPostId}>";
        var cmd = new IManageCommand.Rename(newSlug);
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/rename", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Attempt to fetch post");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}", new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenRenameIt_ThenViewIt()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Rename entry");
        var newSlug = $"<Hello -{_nextPostId}>";
        var cmd = new IManageCommand.Rename(newSlug);
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/rename", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Fetch post");
        slugName = Contents.ComputeSlugName(newSlug);
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}", new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var contents = await response.ReadAsJsonAsync<Contents>(TestContext.Current.CancellationToken);
        contents = contents.WithDiscardedModifyTime();
        Assert.Equal(post, contents);
    }

    #endregion

    #region Change post tags tests

    [InlineData(PostVisibility.Public)]
    [InlineData(PostVisibility.Unlisted)]
    [Theory]
    public async Task TestCreatePost_ThenChangeItsVisibility(PostVisibility newVisibility)
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Change perms");
        var cmd = new SetTags(new PostTags
        {
            Visibility = newVisibility
        });
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/tags", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenMakeItPublic_RequiresAuth()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Change perms");
        var cmd = new SetTags(new PostTags
        {
            Visibility = PostVisibility.Public
        });
        response = await _client.ApiPostJsonAsync($"/blog/{slugName}/tags", cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [InlineData(PostVisibility.Public)]
    [InlineData(PostVisibility.Unlisted)]
    [Theory]
    public async Task TestCreatePost_ThenChangeItsVisibility_ThenViewItPublicly(PostVisibility newVisibility)
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Change perms");
        var cmd = new SetTags(new PostTags
        {
            Visibility = newVisibility
        });
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/tags", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("View post publicly");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}", token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenMakeItPublic_ThenMakeItPrivateAgain()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Change perms");
        var cmd = new SetTags(new PostTags
        {
            Visibility = PostVisibility.Public
        });
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/tags", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Change perms back");
        cmd = new SetTags(new PostTags());
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/tags", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Attempt to view post publicly");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}", token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [InlineData(PostVisibility.Public, true)]
    [InlineData(PostVisibility.Unlisted, false)]
    [Theory]
    public async Task TestCreatePost_ThenChangeItsVisibility_ThenCheckPublicListing(
        PostVisibility newVisibility, bool shouldExistInListing)
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Change entry permissions");
        var cmd = new SetTags(new PostTags
        {
            Visibility = newVisibility
        });
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/tags", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Check public listing");
        response = await _client.ApiGetWithOptionsAsync("/blog", token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var entries = await response.ReadAsJsonAsync<List<Entry>>(TestContext.Current.CancellationToken);
        if (shouldExistInListing)
        {
            Assert.NotNull(entries);
            Assert.NotEmpty(entries);
            _ = entries.First(e => e.Slug == slugName && e.LatestTitle == post.Title);
        }
        else
        {
            Assert.NotNull(entries);
            Assert.Throws<InvalidOperationException>(() =>
                entries.First(e => e.Slug == slugName && e.LatestTitle == post.Title));
        }
    }

    [Fact]
    public async Task TestCreatePost_ThenSetTags_ThenFilterByExtraTags()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        ICollection<string> auxTags = ["X"];

        _logger.LogInformation("Create posts and apply permissions");
        var entries = await AsyncEnumerable.Range(0, 2).Select(async (i, _, _) =>
        {
            _logger.LogInformation("Create post");
            var post = new Contents($"Hello {_nextPostId}", "# World");
            var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post);
            response.EnsureSuccessStatusCode();
            var slugName = await response.ReadAsJsonAsync<string>();

            if (i % 2 == 1)
            {
                _logger.LogInformation("Change tags");
                var cmd = new SetTags(new PostTags { Tags = auxTags });
                response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/tags", token, cmd);
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            }

            return new { post.Title, slugName };
        }).ToListAsync(CancellationToken.None);

        _logger.LogInformation("Fetch listing");
        var utcNow = DateTime.UtcNow;
        var response = await _client.ApiGetWithOptionsAsync("/blog", new GetOptions { Bearer = token },
            auxTags.Select(t => ("xtags", t)), TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var gotEntries = (await response.ReadAsJsonAsync<List<Entry>>(TestContext.Current.CancellationToken))!
            .Select(e => e.LatestTitle)
            .ToList();
        Assert.Contains(entries[1].Title, gotEntries);
        Assert.DoesNotContain(entries[0].Title, gotEntries);
    }

    #endregion

    #region Change post author tests

    [Fact]
    public async Task TestCreatePost_ThenChangeAuthor()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        var (u2, _) = await _nextSignedUpUserAsync(CancellationToken.None);
        _logger.LogInformation("Change author");
        var cmd = new IManageCommand.SetAuthor(u2.Email);
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/chauthor", token, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenChangeAuthor_RequiresAuth()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        var (u2, _) = await _nextSignedUpUserAsync(CancellationToken.None);
        _logger.LogInformation("Attempt to change author");
        var cmd = new IManageCommand.SetAuthor(u2.Email);
        response = await _client.ApiPostJsonAsync($"/blog/{slugName}/chauthor", cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenChangeAuthor_FailsForInvalidNewAuthor()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Attempt to change author");
        var cmd = new IManageCommand.SetAuthor("@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@@");
        response = await _client.ApiPostJsonAsync($"/blog/{slugName}/chauthor", cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenChangeAuthor_TransfersOwnership()
    {
        var (_, token1) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token1, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        var (u2, token2) = await _nextSignedUpUserAsync(CancellationToken.None);
        _logger.LogInformation("Change author");
        var cmd = new IManageCommand.SetAuthor(u2.Email);
        response = await _client.ApiPostJsonWithBearerAsync($"/blog/{slugName}/chauthor", token1, cmd, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Fetch post");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}", new GetOptions { Bearer = token2 }, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();

        _logger.LogInformation("Attempt to fetch post with old uid");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}", new GetOptions { Bearer = token1 }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion

    #region Delete post tests

    [Fact]
    public async Task TestCreatePost_ThenDeleteIt()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Delete post");
        response = await _client.ApiDeleteWithBearerAsync($"/blog/{slugName}", token, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenDeleteIt_RequiresAuth()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Delete post");
        response = await _client.ApiDeleteAsync($"/blog/{slugName}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TestCreatePost_ThenDeleteIt_DeletesIt()
    {
        var (_, token) = await _nextSignedUpUserAsync(CancellationToken.None);

        _logger.LogInformation("Create post");
        var post = new Contents($"Hello {_nextPostId}", "# World");
        var response = await _client.ApiPostJsonWithBearerAsync("/blog", token, post, token: TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
        var slugName = await response.ReadAsJsonAsync<string>(TestContext.Current.CancellationToken);

        _logger.LogInformation("Delete post");
        response = await _client.ApiDeleteWithBearerAsync($"/blog/{slugName}", token, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        _logger.LogInformation("Attempt to fetch");
        response = await _client.ApiGetWithOptionsAsync($"/blog/{slugName}", new GetOptions { Bearer = token }, token: TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    #endregion
    
    #region Mixed revision types

    // internal because shared by Media/ApiTest
    internal readonly record struct RevisionMakerContextForWebApitest(ILogger Logger, HttpClient Client)
        : LibApiTests.IRevisionMakerContext;

    // internal because shared by Media/ApiTest
    internal readonly record struct RevisionMakerJsonApitestUserContext(string Bearer)
        : LibApiTests.IRevisionMakerUserSession;

    [MemberData(nameof(Test.Post.ApiTests.RevisionSequencePermutations), MemberType = typeof(Test.Post.ApiTests))]
    [Theory]
    public async Task TestCreatePost_ThenPerformMixedOperationsToGetPolymorphicRevisionHistory(
        IList<LibApiTests.RevisionType> revisionSequence)
    {
        var baseContext = new RevisionMakerContextForWebApitest(_logger, _client);
        LibApiTests.RevisionType[] seq = [default, ..revisionSequence];
        var token = CancellationToken.None;

        await LibApiTests.PolymorphicRevisionHistoryWorker(baseContext, CreateNextUser, MakePostRevision, seq,
            FetchPostRevisionMetadata, null, token);
        return;

        async Task<(string, LibApiTests.IRevisionMakerUserSession)> CreateNextUser(LibApiTests.IRevisionMakerContext ctx,
            CancellationToken _)
        {
            var (email, bearer) = await _nextSignedUpUserAsync(token);
            var userSession = new RevisionMakerJsonApitestUserContext(bearer);
            return (email.Email, userSession);
        }

        static async Task<IRevision> MakePostRevision(LibApiTests.RevisionMakerSession sess,
            LibApiTests.RevisionType revT, int revIdx, CancellationToken token)
        {
            var (logger, client) = (RevisionMakerContextForWebApitest)sess.Context;
            var uSess = (RevisionMakerJsonApitestUserContext)sess.UserSession;
            var bearer = uSess.Bearer;
            var userEmail = sess.UserEmail;
            var slugRef = sess.SlugRef;

            if (revIdx == 0)
            {
                logger.LogInformation("Create post");
                var post = new Contents($"Hello {_nextPostId}", "# World");
                var response = await client.ApiPostJsonWithBearerAsync("/blog", bearer, post);
                response.EnsureSuccessStatusCode();
                var slugName = await response.ReadAsJsonAsync<string>();
                slugRef.Value = slugName!;
                
                return new Revision
                {
                    AuthorHandle = userEmail,
                    Number = 1
                };
            }

            var slug = slugRef.AssertedValue(string.IsNullOrEmpty, invert: true);
            switch (revT)
            {
                case LibApiTests.RevisionType.Content:
                {
                    logger.LogInformation("Update");
                    var post = new Contents($"Hello {_nextPostId}", "# Universe");
                    var response = await client.ApiPutJsonWithBearerAsync($"/blog/{slug}", bearer, post);
                    response.EnsureSuccessStatusCode();
                    return new Revision
                    {
                        AuthorHandle = userEmail,
                        Number = revIdx + 1
                    };
                }
                case LibApiTests.RevisionType.Tag:
                {
                    logger.LogInformation("Change tags");
                    var tags = new PostTags { Tags = [$"r{revIdx}"] };
                    var cmd = new SetTags(tags);
                    var response = await client.ApiPostJsonWithBearerAsync($"/blog/{slug}/tags", bearer, cmd);
                    Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                    return new TagRevision
                    {
                        AuthorHandle = userEmail,
                        Number = revIdx + 1
                    };
                }
            }

            throw new ArgumentOutOfRangeException(nameof(revT), revT, "unhandled case");
        }

        static async Task<IEnumerable<IRevision>> FetchPostRevisionMetadata(LibApiTests.RevisionMakerSession sess,
            CancellationToken token)
        {
            var (logger, client) = (RevisionMakerContextForWebApitest)sess.Context;
            var uSess = (RevisionMakerJsonApitestUserContext)sess.UserSession;
            var bearer = uSess.Bearer;
            var slug = sess.SlugRef.Value;

            logger.LogInformation("Fetch stats");
            var response = await client.ApiGetWithOptionsAsync($"/blog/{slug}/stats", 
                new GetOptions { Bearer = bearer });
            response.EnsureSuccessStatusCode();
            var stats = await response.ReadAsJsonAsync<Stats>();
            return stats.Revisions;
        }
    }

    #endregion
}

file static class TestHelpers
{
    extension(Contents c)
    {
        public Contents WithDiscardedModifyTime()
            => c with { LastModified = null };
    }
}