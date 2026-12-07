using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;
using LanguageExt;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;
using CsSsg.Src.Exceptions;

namespace CsSsg.Src.Filters;

/// <summary>
/// Saves the category and callback for a WritePermissionFilter to do its work.
/// </summary>
/// <param name="Category">filter's content category (eg media, post)</param>
/// <param name="GetCreatePermissionsAsync">callback for access permissions check</param>
internal record WritePermissionFilterConfigurator(
    string Category,
    WritePermissionFilterConfigurator.DoesUserHaveCreatePermissionsFromClaimsAsync GetCreatePermissionsAsync,
    AccessLevel[] AllowedAccessLevelsForExistingContent,
    bool ForbidCreate = false)
    : IEndpointFilter
{
    private static readonly AccessLevel[] DefaultAllowedAccess = [AccessLevel.Write, AccessLevel.FullControl];
    private static readonly AccessLevel[] ForbiddenAccess = [AccessLevel.None, AccessLevel.Read];

    public AccessLevel[] AllowedAccessLevelsForExistingContent
    {
        get;
        init => field = CheckAccessLevels(value);
    } = CheckAccessLevels(AllowedAccessLevelsForExistingContent);

    internal WritePermissionFilterConfigurator(
        string category, DoesUserHaveCreatePermissionsFromClaimsAsync getCreatePermissions)
        : this(category, getCreatePermissions, DefaultAllowedAccess)
    { }

    [SuppressMessage("Usage", "CA2208:Instantiate argument exceptions correctly")]
    private static AccessLevel[] CheckAccessLevels(AccessLevel[] accessLevels)
    {
        var forbidden = accessLevels.Intersect(ForbiddenAccess).ToList();
        if (forbidden.Count != 0)
            throw new ArgumentException("the access levels allow list contains forbidden value(s): "
                + string.Join(", ", forbidden)
                , nameof(AllowedAccessLevelsForExistingContent));
        return accessLevels;
    }

    internal delegate ValueTask<bool> DoesUserHaveCreatePermissionsFromClaimsAsync
        (AppDbContext db, ClaimsPrincipal? user, CancellationToken token);

    /// <summary>
    /// Injects the <see cref="WritePermissionFilterConfigurator"/> into the current context.
    /// </summary>
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        context.HttpContext.SetWritePermissionFilterConfigurator(this);
        return await next(context);
    }
}

file static class WritePermissionsConfigExtensions
{
    private const string WRITE_CONFIG_KEY = "WritePermissionsConfig";
    extension(HttpContext ctx)
    {
        internal WritePermissionFilterConfigurator? TryGetWritePermissionFilterConfigurator()
        {
            if (!ctx.Items.TryGetValue(WRITE_CONFIG_KEY, out var obj))
                return null;
            return obj as WritePermissionFilterConfigurator ?? null;
        }

        internal void SetWritePermissionFilterConfigurator(WritePermissionFilterConfigurator config)
            => ctx.Items[WRITE_CONFIG_KEY] = config;
    }
}

/// <summary>
/// A per-request filter that checks for write access or create permissions before allowing the request to proceed.
/// It checks for the following:
/// <list type="termdef">
///     <item>
///         <term>can write or create</term>
///         <description>proceed</description>
///     </item>
///     <item>
///         <term>attempt to create without permission</term>
///         <description>HTTP 404</description>
///     </item>
///     <item>
///         <term>attempt to write (for update) without permission</term>
///         <description>HTTP 403</description>
///     </item>
/// </list>
/// </summary>
/// <param name="logger">class logger</param>
/// <param name="repo">per-request database context</param>
internal partial class WritePermissionFilter(
    ILogger<WritePermissionFilter> logger, AppDbContext repo)
    : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var user = http.User;
        user.RequireUid();
        var config = http.TryGetWritePermissionFilterConfigurator()
            ?? throw ExceptionHelpers.MissingExpectedMiddlewareException("WritePermissionFilter");
        var permission = http.TryGetAccessLevel();
        var updateSlug = http.GetRouteValue("name") as string;
        if (updateSlug is null && permission.HasValue)
            throw new InvalidOperationException(
                "unexpected: could not find route param \"name\" but we have existing permissions");
        var token = http.RequestAborted;

        return await (await VerifyPermissionAsync(config, permission, updateSlug, user, token)).MatchAsync(
            /* IResult */ errorCode => errorCode,
            async () => await next(context)
        );
    }

    internal async ValueTask<Option<IResult>> VerifyPermissionAsync(WritePermissionFilterConfigurator config,
        AccessLevel? existingPermission, string? updateSlugNameForLogger, ClaimsPrincipal? user, CancellationToken token)
    {
        var hasCreatePermission = existingPermission is null
                        && !config.ForbidCreate && await config.GetCreatePermissionsAsync(repo, user, token);

        // only used for logger so (null ?? default) is sensical here
        var uid = user.TryGetUid() ?? Guid.Empty;
        LogWritePermissionsInvocation(logger, updateSlugNameForLogger, uid, existingPermission, hasCreatePermission);

        var hasWritePermission = config.AllowedAccessLevelsForExistingContent
            .Contains(existingPermission ?? AccessLevel.None);

        if (existingPermission.HasValue)
            UnexpectedEnumValueException.VerifyOrThrow(existingPermission.Value);

        var contentWasFoundButAccessWasForbidden = existingPermission.HasValue && !hasWritePermission;

        return existingPermission switch
        {
            null when !hasCreatePermission =>
                Option<IResult>.Some(Results.NotFound()),
            null when hasCreatePermission =>
                Option<IResult>.None,
            _ when contentWasFoundButAccessWasForbidden =>
                Option<IResult>.Some(Results.Forbid()),
            _ when hasWritePermission =>
                Option<IResult>.None,
            _ =>
                throw new InvalidOperationException(
                    "unexpected: content not found and no forbid and no write permission")
        };
    }

    [LoggerMessage(LogLevel.Information,
        "write access permissions: name={name}, uid={uid}, perm={perm} canCreate={canCreate}")]
    static partial void LogWritePermissionsInvocation(ILogger<WritePermissionFilter> logger,
        string? name, Guid uid, AccessLevel? perm, bool canCreate);
}
