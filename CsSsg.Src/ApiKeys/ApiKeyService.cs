using System.Collections.Frozen;

using LanguageExt;
using Microsoft.EntityFrameworkCore;
using ZiggyCreatures.Caching.Fusion;

using CsSsg.Src.Db;
using CsSsg.Src.RateLimiting;

namespace CsSsg.Src.ApiKeys;

/// <summary>
/// Creates, lists, revokes, and re-scopes API keys. Authorization decisions (who may manage a key) are made by
/// the route layer; this service enforces ownership, validation, and the admin/stricter-limit rules.
/// </summary>
internal sealed class ApiKeyService(AppDbContext db, RateLimitOptions rateLimitOptions, IFusionCache cache)
{
    private const int MaxNameLength = 128;
    private const int MaxPermitLength = 64;
    private const int MaxActiveKeysPerUser = 25;
    private const int MaxPermitLimit = 1_000_000;
    private const int MaxWindowSeconds = 86_400;

    // API keys are accepted only by the content JSON routes. User, role, admin, login, and key-management
    // buckets stay JWT-only, so they are not valid key permits.
    private static readonly FrozenSet<string> AllowedPermits = new[]
    {
        RateLimitBuckets.ViewMedia,
        RateLimitBuckets.ViewMediaHistory,
        RateLimitBuckets.ViewMediaObjects,
        RateLimitBuckets.ViewPosts,
        RateLimitBuckets.ViewPostHistory,
        RateLimitBuckets.ViewCommentHistory,
        RateLimitBuckets.PostContentWrites,
        RateLimitBuckets.PostMetadataWrites,
        RateLimitBuckets.MediaWrites,
        RateLimitBuckets.MediaUploads,
        RateLimitBuckets.CommentWrites,
        RateLimitBuckets.BulkOperations
    }.ToFrozenSet(StringComparer.Ordinal);

    internal async Task<Either<ApiKeyFailure, CreatedApiKey>> CreateAsync(Guid actorUid, bool actorIsAdmin,
        Guid ownerUid, CreateApiKeyRequest request, CancellationToken token)
    {
        var name = request.Name.Trim();
        if (name.Length is < 1 or > MaxNameLength)
            return ApiKeyFailure.Invalid;

        var expiresAt = request.ExpiresAt is { } requestedExpiry
            ? ApiKeyTime.Normalize(requestedExpiry)
            : (DateTime?)null;
        if (expiresAt is { } expiry && expiry <= ApiKeyTime.UtcNow())
            return ApiKeyFailure.Invalid;

        if (await _activeKeyCountAsync(ownerUid, token) >= MaxActiveKeysPerUser)
            return ApiKeyFailure.Conflict;

        var permits = _buildPermits(request.Permits, actorIsAdmin);
        if (permits.IsLeft)
            return permits.Match(_ => throw new InvalidOperationException(), failure => failure);

        var generated = ApiKeyGenerator.Generate();
        var key = new ApiKey
        {
            UserId = ownerUid,
            CreatedById = actorUid,
            Name = name,
            KeyPrefix = generated.Prefix,
            KeyHash = generated.Hash,
            ExpiresAt = expiresAt
        };
        foreach (var permit in permits.Match(value => value, _ => throw new InvalidOperationException()))
        {
            key.Permits.Add(permit);
        }

        db.ApiKeys.Add(key);
        await db.SaveChangesAsync(token);
        return new CreatedApiKey(key.ToView(), generated.Token);
    }

    internal async Task<IReadOnlyList<ApiKeyView>> ListAsync(Guid ownerUid, CancellationToken token)
    {
        var keys = await db.ApiKeys.AsNoTracking()
            .Include(key => key.Permits)
            .Where(key => key.UserId == ownerUid)
            .OrderByDescending(key => key.CreatedAt)
            .ToListAsync(token);
        return keys.Select(key => key.ToView()).ToArray();
    }

    internal async Task<Either<ApiKeyFailure, ApiKeyView>> GetAsync(Guid actorUid, bool actorIsAdmin,
        Guid keyId, CancellationToken token)
    {
        var key = await db.ApiKeys.AsNoTracking()
            .Include(k => k.Permits)
            .SingleOrDefaultAsync(k => k.Id == keyId, token);
        if (key is null)
            return ApiKeyFailure.NotFound;
        if (!actorIsAdmin && key.UserId != actorUid)
            return ApiKeyFailure.NotPermitted;
        return key.ToView();
    }

    internal Task<bool> BelongsToAsync(Guid keyId, Guid ownerUid, CancellationToken token)
        => db.ApiKeys.AsNoTracking()
            .AnyAsync(key => key.Id == keyId && key.UserId == ownerUid, token);

    internal async Task<Either<ApiKeyFailure, bool>> RevokeAsync(Guid actorUid, bool actorIsAdmin, Guid keyId,
        CancellationToken token)
    {
        var key = await db.ApiKeys.SingleOrDefaultAsync(k => k.Id == keyId, token);
        if (key is null)
            return ApiKeyFailure.NotFound;
        if (!actorIsAdmin && key.UserId != actorUid)
            return ApiKeyFailure.NotPermitted;

        if (key.RevokedAt is null)
        {
            key.RevokedAt = ApiKeyTime.UtcNow();
            await db.SaveChangesAsync(token);
        }

        await ApiKeyAuthCache.InvalidateKeyAsync(cache, key.KeyHash, token);
        return true;
    }

    internal async Task<Either<ApiKeyFailure, bool>> ReplacePermitsAsync(Guid actorUid, bool actorIsAdmin,
        Guid keyId, IReadOnlyCollection<ApiKeyPermitInput> requestedPermits, CancellationToken token)
    {
        var key = await db.ApiKeys.Include(k => k.Permits)
            .SingleOrDefaultAsync(k => k.Id == keyId, token);
        if (key is null)
            return ApiKeyFailure.NotFound;
        if (!actorIsAdmin && key.UserId != actorUid)
            return ApiKeyFailure.NotPermitted;

        var permits = _buildPermits(requestedPermits, actorIsAdmin);
        if (permits.IsLeft)
            return permits.Match(_ => throw new InvalidOperationException(), failure => failure);

        await using var transaction = await db.Database.BeginTransactionAsync(token);
        db.ApiKeyPermits.RemoveRange(key.Permits);
        await db.SaveChangesAsync(token);

        foreach (var permit in permits.Match(value => value, _ => throw new InvalidOperationException()))
        {
            permit.ApiKeyId = key.Id;
            db.ApiKeyPermits.Add(permit);
        }

        await db.SaveChangesAsync(token);
        await transaction.CommitAsync(token);
        await ApiKeyAuthCache.InvalidateKeyAsync(cache, key.KeyHash, token);
        return true;
    }

    private async Task<int> _activeKeyCountAsync(Guid ownerUid, CancellationToken token)
    {
        var now = ApiKeyTime.UtcNow();
        return await db.ApiKeys.CountAsync(
            key => key.UserId == ownerUid
                   && key.RevokedAt == null
                   && (key.ExpiresAt == null || key.ExpiresAt > now),
            token);
    }

    private Either<ApiKeyFailure, List<ApiKeyPermit>> _buildPermits(
        IReadOnlyCollection<ApiKeyPermitInput>? requested, bool actorIsAdmin)
    {
        if (requested is null || requested.Count == 0)
            return ApiKeyFailure.Invalid;

        var permits = new List<ApiKeyPermit>(requested.Count);
        var seen = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal);
        foreach (var input in requested)
        {
            var permitName = input.Permit.Trim().ToLowerInvariant();
            if (permitName.Length is < 1 or > MaxPermitLength
                || !AllowedPermits.Contains(permitName)
                || !seen.Add(permitName))
            {
                return ApiKeyFailure.Invalid;
            }

            var hasLimit = input.PermitLimit.HasValue || input.WindowSeconds.HasValue;
            if (hasLimit && !actorIsAdmin && !_isStricterThanDefault(permitName, input))
                return ApiKeyFailure.NotPermitted;

            var permit = new ApiKeyPermit
            {
                Permit = permitName,
                PermitMode = hasLimit ? ApiKeyPermitMode.Limit : ApiKeyPermitMode.Inherit,
                PermitLimit = input.PermitLimit,
                WindowSeconds = input.WindowSeconds,
                MaxBatchSize = input.MaxBatchSize
            };

            if (permit.PermitMode == ApiKeyPermitMode.Limit
                && (permit.PermitLimit is null or <= 0 or > MaxPermitLimit
                    || permit.WindowSeconds is null or <= 0 or > MaxWindowSeconds))
            {
                return ApiKeyFailure.Invalid;
            }

            if (permit.MaxBatchSize is <= 0)
                return ApiKeyFailure.Invalid;

            permits.Add(permit);
        }

        return permits;
    }

    private bool _isStricterThanDefault(string permitName, ApiKeyPermitInput input)
    {
        if (input.PermitLimit is not { } permitLimit || input.WindowSeconds is not { } windowSeconds)
            return false;

        var defaults = rateLimitOptions.For(permitName);
        if (defaults.PermitLimit > 0 && permitLimit > defaults.PermitLimit)
            return false;
        if (defaults.WindowSeconds > 0 && windowSeconds < defaults.WindowSeconds)
            return false;
        return true;
    }
}
