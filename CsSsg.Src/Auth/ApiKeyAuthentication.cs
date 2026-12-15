using System.Security.Claims;
using System.Text.Encodings.Web;

using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.ApiKeys;
using CsSsg.Src.Db;
using CsSsg.Src.Observability;
using CsSsg.Src.User;

namespace CsSsg.Src.Auth;

internal static class ApiKeyAuthenticationDefaults
{
    internal const string Scheme = "ApiKey";
    internal const string HeaderName = "X-Api-Key";
    internal const string KeyIdClaimName = "api_key_id";
    internal const string AuthFailureItemKey = "ApiKeyAuthFailed";
}

/// <summary>
/// Non-secret request context for an authenticated API key. It is consumed by the permit filter and the
/// rate-limit override resolver.
/// </summary>
internal sealed record ApiKeyContext(
    Guid KeyId,
    string Name,
    string Prefix,
    Guid UserId,
    IReadOnlyDictionary<string, ApiKeyPermitPolicy> Permits)
{
    internal const string ItemKey = "ApiKeyContext";

    internal bool TryGetPermit(string permit, out ApiKeyPermitPolicy policy)
        => Permits.TryGetValue(permit, out policy!);
}

internal readonly record struct ApiKeyPermitPolicy(
    string Permit,
    ApiKeyPermitMode Mode,
    int? PermitLimit,
    int? WindowSeconds,
    int? MaxBatchSize);

/// <summary>
/// Cached authentication data. Role changes are detected through the user's PVer; key revocation and permit
/// changes invalidate the entry by tag.
/// </summary>
internal sealed record ApiKeyAuthSnapshot(
    Guid KeyId,
    string Name,
    string Prefix,
    Guid UserId,
    int PVer,
    DateTime? ExpiresAt,
    DateTime? RevokedAt,
    DateTime? LastUsedAt,
    IReadOnlyList<(RoleNamespace Namespace, string Tag)> Roles,
    IReadOnlyDictionary<string, ApiKeyPermitPolicy> Permits);

internal static class ApiKeyContextExtensions
{
    extension(HttpContext context)
    {
        internal ApiKeyContext? TryGetApiKeyContext()
            => context.Items.TryGetValue(ApiKeyContext.ItemKey, out var value)
                ? value as ApiKeyContext
                : null;

        internal ApiKeyContext RequireApiKeyContext()
            => context.TryGetApiKeyContext()
               ?? throw new InvalidOperationException("API-key context not found");

        internal bool IsApiKeyAuthentication
            => context.User.Identity?.AuthenticationType == ApiKeyAuthenticationDefaults.Scheme;

        internal bool ApiKeyAuthenticationFailed
            => context.Items.ContainsKey(ApiKeyAuthenticationDefaults.AuthFailureItemKey);
    }
}

/// <summary>
/// Authenticates <c>X-Api-Key</c> requests and projects the key owner's current roles into the same claims used
/// by cookie/JWT authentication. The plaintext token is never logged.
/// </summary>
internal sealed partial class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(ApiKeyAuthenticationDefaults.HeaderName, out var header)
            || header.Count == 0)
        {
            return AuthenticateResult.NoResult();
        }

        if (header.Count != 1 || string.IsNullOrWhiteSpace(header[0]))
            return AuthenticateResult.Fail("invalid API key");

        var token = header[0]!;
        var metrics = Context.RequestServices.GetRequiredService<AppMetrics>();
        using var operation = AuthOperation.Start(metrics, "api_key");
        var services = Context.RequestServices;
        var db = services.GetRequiredService<AppDbContext>();
        var cache = services.GetRequiredService<IFusionCache>();
        var tracker = services.GetRequiredService<ApiKeyLastUsedTracker>();
        var now = ApiKeyTime.UtcNow();
        var hash = ApiKeyGenerator.Hash(token);
        var cacheKey = ApiKeyAuthCache.Key(hash);
        var cached = await cache.TryGetAsync<ApiKeyAuthSnapshot>(cacheKey,
            token: Context.RequestAborted);
        var snapshot = cached.HasValue ? cached.Value : null;

        if (snapshot is not null)
        {
            var currentPVer = await UserSnapshotCache.GetPVerAsync(cache, db, snapshot.UserId,
                Context.RequestAborted);
            if (currentPVer != snapshot.PVer
                || snapshot.RevokedAt is not null
                || (snapshot.ExpiresAt is { } expiry && expiry <= now))
            {
                await cache.RemoveAsync(cacheKey, token: Context.RequestAborted);
                snapshot = null;
            }
        }

        if (snapshot is null)
        {
            snapshot = await _loadSnapshotAsync(db, hash, now, Context.RequestAborted);
            if (snapshot is not null)
            {
                await cache.SetAsync(cacheKey, snapshot,
                    new FusionCacheEntryOptions { Duration = ApiKeyAuthCache.Duration },
                    tags: [ApiKeyAuthCache.AllTag, ApiKeyAuthCache.KeyTag(hash)],
                    token: Context.RequestAborted);
            }
        }

        if (snapshot is null)
        {
            operation.SetResult("invalid");
            return AuthenticateResult.Fail("invalid API key");
        }

        Context.Items[ApiKeyContext.ItemKey] = new ApiKeyContext(
            snapshot.KeyId,
            snapshot.Name,
            snapshot.Prefix,
            snapshot.UserId,
            snapshot.Permits);

        var claims = new List<Claim>
        {
            new(AuthenticationExtensions.UID_CLAIM_NAME, snapshot.UserId.ToString()),
            new(AuthenticationExtensions.AUTH_VERSION_CLAIM_NAME, snapshot.PVer.ToString()),
            new(ApiKeyAuthenticationDefaults.KeyIdClaimName, snapshot.KeyId.ToString())
        };
        claims.AddRange(AuthenticationExtensions.EncodeRoles(
            snapshot.Roles.Select(role => (role.Namespace, role.Tag))));

        var identity = new ClaimsIdentity(claims, ApiKeyAuthenticationDefaults.Scheme);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name);

        await _tryRecordLastUseAsync(db, tracker, snapshot, now);
        operation.SetResult("success");
        return AuthenticateResult.Success(ticket);
    }

    private static async Task<ApiKeyAuthSnapshot?> _loadSnapshotAsync(AppDbContext db, byte[] hash,
        DateTime now, CancellationToken token)
    {
        var row = await db.ApiKeys.AsNoTracking()
            .Where(key => key.KeyHash == hash
                          && key.RevokedAt == null
                          && (key.ExpiresAt == null || key.ExpiresAt > now))
            .Select(key => new
            {
                key.Id,
                key.Name,
                key.KeyPrefix,
                key.UserId,
                key.User.PVer,
                key.ExpiresAt,
                key.RevokedAt,
                key.LastUsedAt,
                Roles = key.User.Tags
                    .Select(role => new { role.Namespace, role.Tag })
                    .ToList(),
                Permits = key.Permits
                    .Select(permit => new
                    {
                        permit.Permit,
                        permit.PermitMode,
                        permit.PermitLimit,
                        permit.WindowSeconds,
                        permit.MaxBatchSize
                    })
                    .ToList()
            })
            .SingleOrDefaultAsync(token);

        if (row is null)
            return null;

        return new ApiKeyAuthSnapshot(
            row.Id,
            row.Name,
            row.KeyPrefix,
            row.UserId,
            row.PVer,
            row.ExpiresAt,
            row.RevokedAt,
            row.LastUsedAt,
            row.Roles.Select(role => (role.Namespace, role.Tag)).ToArray(),
            row.Permits.ToDictionary(
                permit => permit.Permit,
                permit => new ApiKeyPermitPolicy(
                    permit.Permit,
                    permit.PermitMode,
                    permit.PermitLimit,
                    permit.WindowSeconds,
                    permit.MaxBatchSize),
                StringComparer.OrdinalIgnoreCase));
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = ApiKeyAuthenticationDefaults.Scheme;
        await base.HandleChallengeAsync(properties);
    }

    private async Task _tryRecordLastUseAsync(AppDbContext db, ApiKeyLastUsedTracker tracker,
        ApiKeyAuthSnapshot snapshot, DateTime now)
    {
        var cutoff = now.AddMinutes(-5);
        if (snapshot.LastUsedAt is not null && snapshot.LastUsedAt >= cutoff)
            return;
        if (!tracker.TryBeginAttempt(snapshot.KeyId, now))
            return;

        try
        {
            await db.ApiKeys
                .Where(key => key.Id == snapshot.KeyId
                              && (key.LastUsedAt == null || key.LastUsedAt < cutoff))
                .ExecuteUpdateAsync(setters => setters.SetProperty(key => key.LastUsedAt, now),
                    Context.RequestAborted);
        }
        catch (Exception exception)
        {
            Logger.LogWarning(exception, "API-key last-used update failed: key={keyId}", snapshot.KeyId);
        }
    }
}

internal static class ApiKeyAuthenticationExtensions
{
    extension(WebApplicationBuilder builder)
    {
        internal void ConfigureApiKeys()
            => builder.Services.AddAuthentication()
                .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
                    ApiKeyAuthenticationDefaults.Scheme, _ => { });
    }

    extension(IApplicationBuilder app)
    {
        /// <summary>
        /// Authenticates API-key requests before rate limiting so the subject resolver can see the key.
        /// Missing headers remain a no-op and are left to the endpoint's authentication policy.
        /// </summary>
        internal void UseApiKeyAuthenticationMiddleware()
            => app.Use(async (context, next) =>
            {
                if (context.Request.Headers.ContainsKey(ApiKeyAuthenticationDefaults.HeaderName))
                {
                    var result = await context.AuthenticateAsync(ApiKeyAuthenticationDefaults.Scheme);
                    if (result.Succeeded)
                    {
                        context.User = result.Principal ?? context.User;
                    }
                    else
                    {
                        // Let the rate limiter run first so invalid-token floods are limited per IP. A later
                        // middleware converts the failure into 401 before authorization.
                        context.Items[ApiKeyAuthenticationDefaults.AuthFailureItemKey] = true;
                    }
                }

                await next(context);
            });
    }
}
