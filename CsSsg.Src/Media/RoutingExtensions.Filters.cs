using KotlinScopeFunctions;

using CsSsg.Src.Auth;
using CsSsg.Src.Filters;
using CsSsg.Src.Post;
using CsSsg.Src.SharedTypes;
using static CsSsg.Src.Post.RepositoryExtensions;
using CsSsg.Src.User;

namespace CsSsg.Src.Media;

internal static class FilterConfigurationExtensions
{
    internal static readonly ContentAccessPermissionFilterConfigurator ContentAccessFilterConfig = new("media",
        async (db, slug, viewerUid, token) =>
            await db.GetPermissionsForMediaWithAuthVersionAsync(slug, viewerUid, token)
    );
    
    internal static readonly WritePermissionFilterConfigurator WriteFilterConfig = new("media",
        (db, user, token) =>
        {
            if (user is null)
                return new ValueTask<bool>(false);
            return db.DoesUserHaveCreateMediaPermissionAsync(user, token);
        });
    
    internal static readonly WritePermissionFilterConfigurator WriteMetadataFilterConfig = WriteFilterConfig with
    {
        AllowedAccessLevelsForExistingContent = [AccessLevel.FullControl],
        ForbidCreate = true
    };

    internal static readonly IfModifiedSinceFilterConfigurator IfModifiedSinceFilterConfig = new("media",
        async (db, slug, token) =>
            (await db.GetModifyTimeForMediaAsync(slug, token)).ToNullable()
        );
    
    extension(RouteHandlerBuilder route)
    {
        internal RouteHandlerBuilder AddContentAccessPermissionsFilter()
            => route.AddContentAccessPermissionsFilter(ContentAccessFilterConfig);

        internal RouteHandlerBuilder AddWritePermissionsFilter()
            => route.AddWritePermissionsFilter(WriteFilterConfig);

        internal RouteHandlerBuilder AddWriteMetadataPermissionsFilter()
            => route.AddWriteMetadataPermissionsFilter(WriteMetadataFilterConfig);

        internal RouteHandlerBuilder AddIfModifiedSinceFilter()
            => route.AddIfModifiedSinceFilter(IfModifiedSinceFilterConfig);
    }
}
