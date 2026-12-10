using CsSsg.Src.Auth;
using CsSsg.Src.Filters;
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
        {
            route.WithMetadata(ContentAccessValidatesAuthVersionMetadata.Instance);
            route.AddEndpointFilter(ContentAccessFilterConfig);
            route.AddEndpointFilter<ContentAccessPermissionFilter>();
            return route;
        }

        internal RouteHandlerBuilder AddWritePermissionsFilter()
        {
            route.AddEndpointFilter(WriteFilterConfig);
            route.AddEndpointFilter<WritePermissionFilter>();
            return route;
        }

        internal RouteHandlerBuilder AddCommentsAccessPermissionsFilter()
        {
            route.AddEndpointFilter(CommentsAccessFilterConfig);
            route.AddEndpointFilter<CommentsAccessPermissionFilter>();
            return route;
        }

        internal RouteHandlerBuilder AddWriteMetadataPermissionsFilter()
        {
            route.AddEndpointFilter(WriteMetadataFilterConfig);
            route.AddEndpointFilter<WritePermissionFilter>();
            return route;
        }

        internal RouteHandlerBuilder AddIfModifiedSinceFilter(bool variesByAuthentication = false)
        {
            var config = variesByAuthentication
                ? IfModifiedSinceConfig with { VariesByAuthentication = true }
                : IfModifiedSinceConfig;
            route.AddEndpointFilter(config);
            route.AddEndpointFilter<IfModifiedSinceFilter>();
            return route;
        }
    }
}