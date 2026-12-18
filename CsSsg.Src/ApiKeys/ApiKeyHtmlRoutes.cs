using System.Globalization;
using System.Security.Claims;

using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.RateLimiting;
using CsSsg.Src.Slices.ApiKeys;
using CsSsg.Src.Slices.ViewModels.ApiKeys;
using CsSsg.Src.User;

namespace CsSsg.Src.ApiKeys;

using static User.RoutingConstants;

/// <summary>
/// Cookie-authenticated HTML API for managing per-user API keys. All mutations reuse <see cref="ApiKeyService"/>
/// so ownership, permit validation, and cache invalidation behave exactly like the JSON management API.
/// </summary>
internal static partial class ApiKeyHtmlRoutes
{
    private const string PREFIX = API_KEYS_ENDPOINT;
    private const string KEY_PATH = PREFIX + "/{id:guid}";
    private const string PERMITS_PATH = KEY_PATH + "/permits";
    private const string REVOKE_PATH = KEY_PATH + "/revoke";
    private const string LOGGER_CATEGORY = "CsSsg.Src.ApiKeys.HtmlRoutes";

    internal static void AddApiKeyHtmlRoutes(WebApplication app)
    {
        app.MapGet(PREFIX, GetKeysPageAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement);

        app.MapPost(PREFIX, PostCreateKeyAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement);

        app.MapGet(KEY_PATH, GetKeyDetailPageAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement);

        app.MapPost(PERMITS_PATH, PostReplacePermitsAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement);

        app.MapPost(REVOKE_PATH, PostRevokeKeyAsync)
            .UseCookieAuthentication()
            .RequireRateLimiting(RateLimitBuckets.ApiKeyManagement);
    }

    private static async Task<IResult> GetKeysPageAsync(
        HttpContext ctx, ClaimsPrincipal auth, AppDbContext db, ApiKeyService service,
        RateLimitOptions rateLimitOptions, IAntiforgery antiforgery, ILoggerFactory loggerFactory,
        CancellationToken token, [FromQuery] string? user = null)
    {
        SetNoStore(ctx);
        var (target, error) = await ResolveTargetAsync(auth, db, user, token);
        if (error is not null)
            return error;
        target = target ?? throw new InvalidOperationException("target missing after successful resolution");

        var keys = await service.ListAsync(target.Uid, token);
        var rows = keys.Select(key => BuildRow(key, DetailLink(target, key.Id))).ToArray();
        LogListRead(loggerFactory.CreateLogger(LOGGER_CATEGORY), auth.RequireUid(), target.Uid);

        var page = new ApiKeysPage(
            Antiforgery: antiforgery.GetAndStoreTokens(ctx),
            TargetEmail: target.Email,
            BackLink: target.IsSelf ? USER_PREFIX : UPDATE_ENDPOINT + TargetQuery(target),
            CreateDestination: PREFIX,
            PermitOptions: BuildPermitOptions(rateLimitOptions),
            Keys: rows);
        return TypedResults.RazorSlice<ApiKeysView, ApiKeysPage>(page);
    }

    private static async Task<IResult> GetKeyDetailPageAsync(
        HttpContext ctx, Guid id, ClaimsPrincipal auth, AppDbContext db, ApiKeyService service,
        RateLimitOptions rateLimitOptions, IAntiforgery antiforgery, ILoggerFactory loggerFactory,
        CancellationToken token, [FromQuery] string? user = null)
    {
        SetNoStore(ctx);
        var (target, error) = await ResolveTargetAsync(auth, db, user, token);
        if (error is not null)
            return error;
        target = target ?? throw new InvalidOperationException("target missing after successful resolution");

        if (!await service.BelongsToAsync(id, target.Uid, token))
            return TypedResults.NotFound();
        var result = await service.GetAsync(auth.RequireUid(), auth.HasAdminUsersPermission(), id, token);
        if (result.IsLeft)
            return MapFailure(result.Match(_ => throw new InvalidOperationException(), failure => failure));
        var key = result.Match(value => value, _ => throw new InvalidOperationException());
        LogDetailRead(loggerFactory.CreateLogger(LOGGER_CATEGORY), auth.RequireUid(), target.Uid, id);

        var page = new ApiKeyDetailPage(
            Antiforgery: antiforgery.GetAndStoreTokens(ctx),
            TargetEmail: target.Email,
            BackLink: ListLink(target),
            Key: BuildRow(key, DetailLink(target, id)),
            IsRevoked: key.RevokedAt is not null,
            PermitsDestination: $"{PREFIX}/{id}/permits",
            RevokeDestination: $"{PREFIX}/{id}/revoke",
            PermitOptions: BuildPermitOptions(rateLimitOptions, key.Permits));
        return TypedResults.RazorSlice<ApiKeyDetailView, ApiKeyDetailPage>(page);
    }

    private static async Task<IResult> PostCreateKeyAsync(
        HttpContext ctx, ClaimsPrincipal auth, AppDbContext db, ApiKeyService service,
        IFormCollection form, ILoggerFactory loggerFactory, CancellationToken token)
    {
        SetNoStore(ctx);
        var (target, error) = await ResolveTargetAsync(auth, db, form["owner_email"].ToString(), token);
        if (error is not null)
            return error;
        target = target ?? throw new InvalidOperationException("target missing after successful resolution");

        if (!TryParseCreateRequest(form, out var request, out var parseError))
            return TypedResults.BadRequest(parseError ?? "invalid API key request");

        var actorUid = auth.RequireUid();
        var result = await service.CreateAsync(actorUid, auth.HasAdminUsersPermission(), target.Uid,
            request!, token);
        if (result.IsLeft)
            return MapFailure(result.Match(_ => throw new InvalidOperationException(), failure => failure));
        var created = result.Match(value => value, _ => throw new InvalidOperationException());
        LogKeyCreated(loggerFactory.CreateLogger(LOGGER_CATEGORY), actorUid, target.Uid, created.Key.Id);

        var detailLink = DetailLink(target, created.Key.Id);
        var page = new ApiKeyCreatedPage(
            TargetEmail: target.Email,
            Token: created.Token,
            Key: BuildRow(created.Key, detailLink),
            DetailLink: detailLink,
            ListLink: ListLink(target));
        return TypedResults.RazorSlice<ApiKeyCreatedView, ApiKeyCreatedPage>(page);
    }

    private static async Task<IResult> PostReplacePermitsAsync(
        HttpContext ctx, Guid id, ClaimsPrincipal auth, AppDbContext db, ApiKeyService service,
        IFormCollection form, ILoggerFactory loggerFactory, CancellationToken token)
    {
        SetNoStore(ctx);
        var (target, error) = await ResolveTargetAsync(auth, db, form["owner_email"].ToString(), token);
        if (error is not null)
            return error;
        target = target ?? throw new InvalidOperationException("target missing after successful resolution");

        if (!await service.BelongsToAsync(id, target.Uid, token))
            return TypedResults.NotFound();
        if (!TryParsePermits(form, out var permits, out var parseError))
            return TypedResults.BadRequest(parseError ?? "invalid API key permits");

        var actorUid = auth.RequireUid();
        var result = await service.ReplacePermitsAsync(actorUid, auth.HasAdminUsersPermission(), id,
            permits!, token);
        if (result.IsLeft)
            return MapFailure(result.Match(_ => throw new InvalidOperationException(), failure => failure));
        LogPermitsReplaced(loggerFactory.CreateLogger(LOGGER_CATEGORY), actorUid, target.Uid, id);
        return TypedResults.Redirect(DetailLink(target, id));
    }

    private static async Task<IResult> PostRevokeKeyAsync(
        HttpContext ctx, Guid id, ClaimsPrincipal auth, AppDbContext db, ApiKeyService service,
        IFormCollection form, ILoggerFactory loggerFactory, CancellationToken token)
    {
        SetNoStore(ctx);
        var (target, error) = await ResolveTargetAsync(auth, db, form["owner_email"].ToString(), token);
        if (error is not null)
            return error;
        target = target ?? throw new InvalidOperationException("target missing after successful resolution");

        if (!await service.BelongsToAsync(id, target.Uid, token))
            return TypedResults.NotFound();
        var confirmed = string.Equals(form["cb_revoke"].ToString(), "on", StringComparison.OrdinalIgnoreCase);
        if (!confirmed)
            return TypedResults.BadRequest("missing confirmation");

        var actorUid = auth.RequireUid();
        var result = await service.RevokeAsync(actorUid, auth.HasAdminUsersPermission(), id, token);
        if (result.IsLeft)
            return MapFailure(result.Match(_ => throw new InvalidOperationException(), failure => failure));
        LogKeyRevoked(loggerFactory.CreateLogger(LOGGER_CATEGORY), actorUid, target.Uid, id);
        return TypedResults.Redirect(ListLink(target));
    }

    private static async Task<(TargetUser? Target, IResult? Error)> ResolveTargetAsync(
        ClaimsPrincipal auth, AppDbContext db, string? requestedEmail, CancellationToken token)
    {
        var actorUid = auth.RequireUid();
        var actorEntry = await db.FindEntryForUserAsync(actorUid, token);
        if (actorEntry.IsNone)
            return (null, TypedResults.Forbid());
        var actor = actorEntry.Match(entry => entry, () => throw new InvalidOperationException());

        if (string.IsNullOrWhiteSpace(requestedEmail)
            || string.Equals(requestedEmail.Trim(), actor.Email, StringComparison.Ordinal))
            return (new TargetUser(actorUid, actor.Email, IsSelf: true), null);

        var targetIdResult = await db.FindUserByEmailAsync(requestedEmail.Trim(), token);
        if (targetIdResult.IsLeft)
            return (null, TypedResults.NotFound());
        var targetUid = targetIdResult.Match(uid => uid, _ => throw new InvalidOperationException());
        if (targetUid != actorUid && !auth.HasAdminUsersPermission())
            return (null, TypedResults.Forbid());
        if (targetUid == actorUid)
            return (new TargetUser(actorUid, actor.Email, IsSelf: true), null);

        var targetEntry = await db.FindEntryForUserAsync(targetUid, token);
        if (targetEntry.IsNone)
            return (null, TypedResults.NotFound());
        var targetEmail = targetEntry.Match(entry => entry.Email, () => throw new InvalidOperationException());
        return (new TargetUser(targetUid, targetEmail, IsSelf: false), null);
    }

    private static bool TryParseCreateRequest(IFormCollection form, out CreateApiKeyRequest? request,
        out string? error)
    {
        request = null;
        error = null;
        var name = ((string?)form["name"])?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 128)
        {
            error = "name is required and must be at most 128 characters";
            return false;
        }

        var expiresRaw = (string?)form["expires_at"];
        DateTime? expiresAt = null;
        if (!string.IsNullOrWhiteSpace(expiresRaw))
        {
            if (!DateTimeOffset.TryParse(expiresRaw.Trim(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
            {
                error = "invalid expires_at; expected ISO-8601 UTC";
                return false;
            }
            expiresAt = parsed.UtcDateTime;
        }

        if (!TryParsePermits(form, out var permits, out error))
            return false;
        request = new CreateApiKeyRequest(name, expiresAt, permits);
        return true;
    }

    private static bool TryParsePermits(IFormCollection form, out List<ApiKeyPermitInput>? permits,
        out string? error)
    {
        permits = null;
        error = null;
        var selected = new List<string>();
        foreach (var raw in form["permit"])
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var permit = raw.Trim().ToLowerInvariant();
            if (!ApiKeyPermitCatalog.IsAllowed(permit) || selected.Contains(permit, StringComparer.Ordinal))
            {
                error = "invalid or duplicate permit";
                return false;
            }
            selected.Add(permit);
        }

        if (selected.Count == 0)
        {
            error = "select at least one permit";
            return false;
        }

        var parsed = new List<ApiKeyPermitInput>(selected.Count);
        foreach (var permit in selected)
        {
            if (!TryParseOptionalPositiveInt(form, $"permit_limit_{permit}", out var permitLimit, out error)
                || !TryParseOptionalPositiveInt(form, $"window_seconds_{permit}", out var windowSeconds,
                    out error)
                || !TryParseOptionalPositiveInt(form, $"max_batch_size_{permit}", out var maxBatchSize,
                    out error))
                return false;
            if (permitLimit.HasValue != windowSeconds.HasValue)
            {
                error = $"permit {permit} requires both a limit and a window, or neither";
                return false;
            }
            parsed.Add(new ApiKeyPermitInput(permit, permitLimit, windowSeconds, maxBatchSize));
        }

        permits = parsed;
        return true;
    }

    private static bool TryParseOptionalPositiveInt(IFormCollection form, string field, out int? value,
        out string? error)
    {
        error = null;
        var raw = form[field].ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = null;
            return true;
        }
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            || parsed <= 0)
        {
            value = null;
            error = $"invalid positive integer for {field}";
            return false;
        }
        value = parsed;
        return true;
    }

    private static IReadOnlyCollection<ApiKeyPermitOption> BuildPermitOptions(RateLimitOptions rateLimitOptions,
        IReadOnlyCollection<ApiKeyPermitView>? current = null)
    {
        var currentByName = current?.ToDictionary(permit => permit.Permit, StringComparer.Ordinal);
        var options = new List<ApiKeyPermitOption>(ApiKeyPermitCatalog.AllowedPermits.Count);
        foreach (var permit in ApiKeyPermitCatalog.AllowedPermits)
        {
            var defaults = rateLimitOptions.For(permit);
            var existing = currentByName is not null && currentByName.TryGetValue(permit, out var found)
                ? found
                : null;
            options.Add(new ApiKeyPermitOption(
                Permit: permit,
                Selected: existing is not null,
                PermitLimit: existing?.PermitLimit,
                WindowSeconds: existing?.WindowSeconds,
                MaxBatchSize: existing?.MaxBatchSize,
                DefaultPermitLimit: defaults.PermitLimit,
                DefaultWindowSeconds: defaults.WindowSeconds));
        }
        return options;
    }

    private static ApiKeyRowView BuildRow(ApiKeyView key, string detailLink)
    {
        var now = ApiKeyTime.UtcNow();
        var status = key.RevokedAt is not null
            ? "revoked"
            : key.ExpiresAt is { } expiresAt && expiresAt <= now
                ? "expired"
                : "active";
        return new ApiKeyRowView(
            Id: key.Id,
            Name: key.Name,
            Prefix: key.Prefix,
            Status: status,
            CreatedAt: FormatTimestamp(key.CreatedAt),
            ExpiresAt: key.ExpiresAt is { } expires ? FormatTimestamp(expires) : null,
            LastUsedAt: key.LastUsedAt is { } lastUsed ? FormatTimestamp(lastUsed) : null,
            RevokedAt: key.RevokedAt is { } revoked ? FormatTimestamp(revoked) : null,
            DetailLink: detailLink,
            Permits: key.Permits.Select(FormatPermit).ToArray());
    }

    private static string FormatTimestamp(DateTime value)
        => value.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);

    private static string FormatPermit(ApiKeyPermitView permit)
    {
        var mode = permit.Mode == "inherit"
            ? "inherit"
            : $"{permit.PermitLimit} requests/{permit.WindowSeconds}s";
        return permit.MaxBatchSize is { } maxBatch
            ? $"{permit.Permit}: {mode}, max batch {maxBatch}"
            : $"{permit.Permit}: {mode}";
    }

    private static string TargetQuery(TargetUser target)
        => target.IsSelf ? string.Empty : "?user=" + Uri.EscapeDataString(target.Email);

    private static string ListLink(TargetUser target)
        => PREFIX + TargetQuery(target);

    private static string DetailLink(TargetUser target, Guid id)
        => $"{PREFIX}/{id}{TargetQuery(target)}";

    private static IResult MapFailure(ApiKeyFailure failure)
        => failure switch
        {
            ApiKeyFailure.Invalid => TypedResults.BadRequest("invalid API key request"),
            ApiKeyFailure.NotFound => TypedResults.NotFound(),
            ApiKeyFailure.NotPermitted => TypedResults.Forbid(),
            ApiKeyFailure.Conflict => TypedResults.Conflict(),
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, null)
        };

    private static void SetNoStore(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers.Pragma = "no-cache";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    }

    private sealed record TargetUser(Guid Uid, string Email, bool IsSelf);

    [LoggerMessage(LogLevel.Information, "apikey html: list actor={actorUid} target={targetUid}")]
    private static partial void LogListRead(ILogger logger, Guid actorUid, Guid targetUid);

    [LoggerMessage(LogLevel.Information,
        "apikey html: detail actor={actorUid} target={targetUid} key={keyId}")]
    private static partial void LogDetailRead(ILogger logger, Guid actorUid, Guid targetUid, Guid keyId);

    [LoggerMessage(LogLevel.Information, "apikey html: create actor={actorUid} target={targetUid} key={keyId}")]
    private static partial void LogKeyCreated(ILogger logger, Guid actorUid, Guid targetUid, Guid keyId);

    [LoggerMessage(LogLevel.Information,
        "apikey html: replace permits actor={actorUid} target={targetUid} key={keyId}")]
    private static partial void LogPermitsReplaced(ILogger logger, Guid actorUid, Guid targetUid, Guid keyId);

    [LoggerMessage(LogLevel.Information, "apikey html: revoke actor={actorUid} target={targetUid} key={keyId}")]
    private static partial void LogKeyRevoked(ILogger logger, Guid actorUid, Guid targetUid, Guid keyId);
}
