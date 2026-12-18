using System.IdentityModel.Tokens.Jwt;
using System.Text.Json;
using Microsoft.AspNetCore.Routing.Constraints;
using Microsoft.EntityFrameworkCore;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Auth;
using CsSsg.Src.ApiKeys;
using CsSsg.Src.Bulk;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;
using CsSsg.Src.Media;
using CsSsg.Src.Observability;
using CsSsg.Src.Post;
using CsSsg.Src.Program;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.Static;
using CsSsg.Src.User;

const string API_PREFIX = "/api/v1";

// solves flakey System.IO.IOException:
// The configured user limit (128) on the number of inotify instances has been reached, or the per-process limit
// on the number of open file descriptors has been reached.
Environment.SetEnvironmentVariable("DOTNET_hostBuilder:reloadConfigOnChange", "false");

var builder = WebApplication.CreateSlimBuilder(args);
var flags = Features.ParseFeatureFlagsString(
    builder.Configuration.GetFromEnvironmentOrConfig("FEATURES", "Features"));
var envGate = EnvironmentFeature.FromEnvironment(builder.Environment);
builder.Services.Configure<RouteOptions>(options =>
    options.SetParameterPolicy<RegexInlineRouteConstraint>("regex")
);
flags.Gate(Features.JsonApi, () =>
{
    builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(options =>
    {
        options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    });
    builder.ConfigureJwt();
    builder.ConfigureApiKeys();
    builder.Services.AddScoped<TokenService>();
    builder.Services.AddSingleton<ApiKeyLastUsedTracker>();
    JwtSecurityTokenHandler.DefaultMapInboundClaims = false;
});
builder.Services.AddFusionCache()
    .WithDefaultEntryOptions(new FusionCacheEntryOptions
    {
        Duration = TimeSpan.FromMinutes(1)
    });
builder.Services.AddScoped<ApiKeyService>();
builder.AddDefaultForbid();
flags.Gate(Features.HtmlApi, () =>
{
    builder.Services.AddAntiforgery();
    builder.ConfigureCookies();
});
builder.Services.AddAuthorization();
builder.AddAppObservability();
builder.AddAppRateLimiting();
builder.Services.AddSingleton<IPasswordHasher, Argon2IdPasswordHasher>();
builder.Services.AddExceptionHandler<ExceptionHandler>();
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetFromEnvironmentOrConfig(
        "DB_URL", "ConnectionStrings:DbUrl"),
        PostgresSupportExtensions.OptionsBuilder)
        .ApplyOptions());
builder.Services.AddScoped<StorageConnections>(sp =>
    new StorageConnections(sp.GetRequiredService<AppDbContext>()));
builder.Services.AddSingleton<Features>(flags);
// NOTE: order handler registrations by manual preference so that the first available is the best one
flags.Gate(Features.DbMediaStorage, () =>
    builder.Services.AddSingleton<IStorageHandler, DbStorageHandler>());
builder.Services.AddSingleton<Resolver>();
builder.Services.AddOptions<MediaBlobGcOptions>()
    .Bind(builder.Configuration.GetSection("MediaBlobGc"))
    .Validate(o => o.Interval > TimeSpan.Zero, "MediaBlobGc:Interval must be positive")
    .Validate(o => o.GracePeriod > TimeSpan.Zero, "MediaBlobGc:GracePeriod must be positive")
    .Validate(o => o.BatchSize > 0, "MediaBlobGc:BatchSize must be positive");
// The cleaner is storage-handler agnostic, so it must not be gated on any particular storage backend. It
// exits immediately when the resolver has no handlers, so registering it unconditionally is safe.
builder.Services.AddHostedService<MediaBlobGarbageCollector>();
envGate.Gate(EnvironmentFeature.Dev, () =>
{
    builder.Logging.AddConsole();
    builder.Logging.AddDebug();
});
envGate.Gate(EnvironmentFeature.Dev, () =>
{
    builder.Services.AddOpenApi();
    builder.Services.AddSwaggerGen(options =>
        options.CustomSchemaIds(type => type.FullName!.Replace('+', '.')));
});

var app = builder.Build();
app.UseAppObservability();
envGate.Gate(EnvironmentFeature.Dev, () =>
{
    app.MapOpenApi();
    app.UseSwagger();
    app.UseSwaggerUI();
});
app.UseAuthentication();
flags.Gate(Features.JsonApi, () =>
{
    app.UseApiKeyAuthenticationMiddleware();
    app.UseBulkApiRouteRateLimit();
    app.UseApiKeyPermitMiddleware();
});
app.UseRateLimiter();
flags.Gate(Features.JsonApi, () =>
{
    app.UseApiKeyAuthenticationFailureMiddleware();
});
app.UseAuthorization();
flags.Gate(Features.HtmlApi, () =>
{
    app.UseAntiforgery();
    app.UseMiddleware<AntiforgeryFailureHandlerMiddleware>(envGate);
});
app.UseExceptionHandler(_ => { });
app.AddStaticRoutes("s");
var cache = app.Services.GetRequiredService<IFusionCache>();
var loggerFactory = app.Services.GetRequiredService<ILoggerFactory>();
var appMetrics = app.Services.GetRequiredService<AppMetrics>();
app.AddBlogRoutes(flags, loggerFactory, cache, appMetrics, API_PREFIX);
app.AddMediaRoutes(flags, loggerFactory, app.Services.GetRequiredService<Resolver>(), cache, appMetrics,
    API_PREFIX);
app.AddUserRoutes(flags, envGate, app.Services.GetSinglePasswordHasher(), cache,
    loggerFactory, app.Services.GetRequiredService<ILoginAttemptLimiter>(), appMetrics, API_PREFIX);
flags.Gate(Features.JsonApi, () => ApiKeyRoutes.AddApiKeyRoutes(app, API_PREFIX));
flags.Gate(Features.HtmlApi, () => ApiKeyHtmlRoutes.AddApiKeyHtmlRoutes(app));
app.Run();