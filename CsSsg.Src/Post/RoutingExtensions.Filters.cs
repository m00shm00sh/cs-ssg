using CsSsg.Src.Auth;
using CsSsg.Src.Filters;
using CsSsg.Src.SharedTypes;
using CsSsg.Src.User;

namespace CsSsg.Src.Post;

internal static class FilterConfigurationExtensions
{
    internal static readonly ContentAccessPermissionFilterConfigurator ContentAccessFilterConfig = new("post",
        async (db, slug, viewerUid, token) =>
            await db.GetPermissionsForContentWithAuthVersionAsync(slug, viewerUid, token));

    internal static readonly WritePermissionFilterConfigurator WriteFilterConfig = new("post",
        (db, user, token) =>
        {
            if (user is null)
                return new ValueTask<bool>(false);
            return db.DoesUserHaveCreatePermissionAsync(user, token);
        });

    internal static readonly WritePermissionFilterConfigurator WriteMetadataFilterConfig = WriteFilterConfig with
    {
        AllowedAccessLevelsForExistingContent = [AccessLevel.FullControl],
        ForbidCreate = true
    };

    internal static readonly IfModifiedSinceFilterConfigurator IfModifiedSinceConfig = new("post",
        async (db, slug, token) =>
            (await db.GetModifyTimeAsync(slug, token)).ToNullable()
    );

    internal static readonly CommentsAccessPermissionFilterConfigurator CommentsAccessFilterConfig = new("post",
        CommentsAccessPermissionsLevelExtensions.GetAccessContextAsync);

    extension(RouteHandlerBuilder route)
    {
        internal RouteHandlerBuilder AddContentAccessPermissionsFilter()
            => route.AddContentAccessPermissionsFilter(ContentAccessFilterConfig);

        internal RouteHandlerBuilder AddWritePermissionsFilter()
            => route.AddWritePermissionsFilter(WriteFilterConfig);

        internal RouteHandlerBuilder AddCommentsAccessPermissionsFilter()
            => route.AddCommentsAccessPermissionsFilter(CommentsAccessFilterConfig);

        internal RouteHandlerBuilder AddWriteMetadataPermissionsFilter()
            => route.AddWriteMetadataPermissionsFilter(WriteMetadataFilterConfig);

        internal RouteHandlerBuilder AddIfModifiedSinceFilter(bool variesByAuthentication = false)
            => route.AddIfModifiedSinceFilter(IfModifiedSinceConfig, variesByAuthentication);
    }
}