using System.Security.Claims;

using CsSsg.Src.Auth;
using CsSsg.Src.Db;

namespace CsSsg.Src.Filters;

/// <summary>
/// Per-comment access flags. There is deliberately no <c>None</c> value: a comment is always readable once the
/// post-level access filter has granted access to the post.
/// </summary>
[Flags]
public enum CommentAccessLevel
{
    /// permitted to read the comment
    Read = 1 << 0,
    /// permitted to edit the comment contents
    Edit = 1 << 1,
    /// permitted to delete the comment (and its replies)
    Delete = 1 << 2,
    /// permitted to redact the comment
    Redact = 1 << 3,
    /// all comment permissions (used by the post write/full-control override)
    All = Read | Edit | Delete | Redact,
}

/// <summary>
/// The per-request inputs needed to compute access for any comment on a post.
/// </summary>
/// <param name="UserId">current user id, or <c>null</c> for anonymous access</param>
/// <param name="PostGrantsEdit">true if the user has post write or full-control access</param>
/// <param name="IsCommentEditor">true if the user's edit-comment roles intersect the post's tags</param>
public readonly record struct CommentsAccessContext(
    Guid? UserId,
    bool PostGrantsEdit,
    bool IsCommentEditor)
{
    internal CommentAccessLevel GetAccessLevel(Guid commentAuthorId, bool isRedacted)
    {
        // post-level write/full-control is the moderator override
        if (PostGrantsEdit)
            return CommentAccessLevel.All;

        if (isRedacted)
            // the redaction lock suppresses edit (and therefore un-redaction) for everyone except the post
            // write/full-control override. The author may still delete their own redacted comment.
            return UserId == commentAuthorId
                ? CommentAccessLevel.Read | CommentAccessLevel.Delete
                : CommentAccessLevel.Read;

        if (UserId == commentAuthorId)
            return CommentAccessLevel.All;

        // edit-comment grants content editing, but not deletion or redaction of someone else's comment
        return IsCommentEditor
            ? CommentAccessLevel.Read | CommentAccessLevel.Edit
            : CommentAccessLevel.Read;
    }

    internal bool CanReadHistory(Guid commentAuthorId, bool isRedacted)
        => !isRedacted || PostGrantsEdit || IsCommentEditor;
}

/// <summary>
/// Saves the category and callback for a <see cref="CommentsAccessPermissionFilter"/> to do its work.
/// </summary>
/// <param name="Category">filter's content category (eg media, post)</param>
/// <param name="GetAccessContextAsync">callback that derives the comment access context for the request</param>
internal record CommentsAccessPermissionFilterConfigurator(
    string Category,
    CommentsAccessPermissionFilterConfigurator.GetCommentsAccessContextAsync GetAccessContextAsync)
    : IEndpointFilter
{
    internal delegate ValueTask<CommentsAccessContext> GetCommentsAccessContextAsync
        (HttpContext http, ClaimsPrincipal user, AccessLevel postAccessLevel, CancellationToken token);

    /// <summary>
    /// Injects the <see cref="CommentsAccessPermissionFilterConfigurator"/> into the current context.
    /// </summary>
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        context.HttpContext.SetCommentsAccessPermissionFilterConfigurator(this);
        return await next(context);
    }
}

file static class CommentsAccessPermissionsConfigExtensions
{
    private const string COMMENTS_ACCESS_CONFIG_KEY = "CommentsAccessPermissionsConfig";

    extension(HttpContext ctx)
    {
        internal CommentsAccessPermissionFilterConfigurator? TryGetCommentsAccessPermissionFilterConfigurator()
        {
            if (!ctx.Items.TryGetValue(COMMENTS_ACCESS_CONFIG_KEY, out var obj))
                return null;
            return obj as CommentsAccessPermissionFilterConfigurator ?? null;
        }

        internal void SetCommentsAccessPermissionFilterConfigurator(
            CommentsAccessPermissionFilterConfigurator config)
            => ctx.Items[COMMENTS_ACCESS_CONFIG_KEY] = config;
    }
}

internal static class CommentsAccessPermissionsLevelExtensions
{
    private const string COMMENTS_ACCESS_CONTEXT_KEY = "CommentsAccessPermissionsContext";

    extension(HttpContext ctx)
    {
        internal CommentsAccessContext? TryGetCommentsAccessContext()
        {
            if (!ctx.Items.TryGetValue(COMMENTS_ACCESS_CONTEXT_KEY, out var obj))
                return null;
            if (obj is CommentsAccessContext context)
                return context;
            return null;
        }

        internal CommentsAccessContext RequireCommentsAccessContext()
            => ctx.TryGetCommentsAccessContext()
               ?? throw new InvalidOperationException("comment access context not found");

        internal void SetCommentsAccessContext(CommentsAccessContext context)
            => ctx.Items[COMMENTS_ACCESS_CONTEXT_KEY] = context;

        internal CommentAccessLevel GetCommentAccessLevel(Guid commentAuthorId, bool isRedacted)
            => ctx.RequireCommentsAccessContext().GetAccessLevel(commentAuthorId, isRedacted);

        internal bool CanReadCommentHistory(Guid commentAuthorId, bool isRedacted)
            => ctx.RequireCommentsAccessContext().CanReadHistory(commentAuthorId, isRedacted);
    }

    /// <summary>
    /// Default access-context derivation: intersect the user's edit-comment roles with the post's tags and
    /// derive post-level edit rights from the content access level.
    /// </summary>
    internal static ValueTask<CommentsAccessContext> GetAccessContextAsync(HttpContext http, ClaimsPrincipal user,
        AccessLevel postAccessLevel, CancellationToken token)
    {
        var postTags = http.TryGetTags() ?? [];
        var isCommentEditor = postTags.Length != 0
                              && user.GetRoles(RoleNamespace.EditComment).Any(postTags.Contains);

        return ValueTask.FromResult(new CommentsAccessContext(
            UserId: user.TryGetUid(),
            PostGrantsEdit: postAccessLevel.IsWrite,
            IsCommentEditor: isCommentEditor));
    }
}

/// <summary>
/// A per-request filter that builds and stores the per-comment access context. It must run after
/// <see cref="ContentAccessPermissionFilter"/> and before <see cref="IfModifiedSinceFilter"/>.
/// </summary>
/// <param name="logger">class logger</param>
internal partial class CommentsAccessPermissionFilter(ILogger<CommentsAccessPermissionFilter> logger)
    : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context,
        EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var config = http.TryGetCommentsAccessPermissionFilterConfigurator()
            ?? throw ExceptionHelpers.MissingExpectedMiddlewareException("CommentsAccessPermissionFilter");

        // A missing access level means the comments filter was attached without its content-access dependency.
        // Let the exception logger see this filter-nesting misconfiguration rather than guessing a permission.
        var postAccessLevel = http.TryGetAccessLevel()
            ?? throw ExceptionHelpers.MissingExpectedAccessLevelException("CommentsAccessPermissionFilter");

        if (postAccessLevel == AccessLevel.None)
        {
            LogCommentsAccessForbidden(logger, config.Category, http.GetRouteValue("name") as string,
                http.User.TryGetUid());
            return Results.Forbid();
        }

        var user = http.User;
        if (user.TryGetUid() is null)
            user = AuthenticationExtensions.NullUser;

        var token = http.RequestAborted;
        var commentsAccess = await config.GetAccessContextAsync(http, user, postAccessLevel, token);
        http.SetCommentsAccessContext(commentsAccess);
        return await next(context);
    }

    [LoggerMessage(LogLevel.Information,
        "{category}: comment access denied because post access is None: name={name}, uid={uid}")]
    static partial void LogCommentsAccessForbidden(ILogger<CommentsAccessPermissionFilter> logger,
        string category, string? name, Guid? uid);
}
