using Microsoft.AspNetCore.Builder;

using CsSsg.Src.Auth;
using CsSsg.Src.Filters;

namespace CsSsg.Src.SharedTypes;

/// <summary>
/// Route filter registration shared by the post and media slices.
/// </summary>
internal static class ContentFilterExtensions
{
    extension(RouteHandlerBuilder route)
    {
        internal RouteHandlerBuilder AddContentAccessPermissionsFilter(
            ContentAccessPermissionFilterConfigurator config)
        {
            route.WithMetadata(ContentAccessValidatesAuthVersionMetadata.Instance);
            route.AddEndpointFilter(config);
            route.AddEndpointFilter<ContentAccessPermissionFilter>();
            return route;
        }

        internal RouteHandlerBuilder AddWritePermissionsFilter(WritePermissionFilterConfigurator config)
        {
            route.AddEndpointFilter(config);
            route.AddEndpointFilter<WritePermissionFilter>();
            return route;
        }

        internal RouteHandlerBuilder AddWriteMetadataPermissionsFilter(WritePermissionFilterConfigurator config)
        {
            route.AddEndpointFilter(config);
            route.AddEndpointFilter<WritePermissionFilter>();
            return route;
        }

        internal RouteHandlerBuilder AddCommentsAccessPermissionsFilter(
            CommentsAccessPermissionFilterConfigurator config)
        {
            route.AddEndpointFilter(config);
            route.AddEndpointFilter<CommentsAccessPermissionFilter>();
            return route;
        }

        internal RouteHandlerBuilder AddIfModifiedSinceFilter(IfModifiedSinceFilterConfigurator config,
            bool variesByAuthentication = false)
        {
            var selected = variesByAuthentication
                ? config with { VariesByAuthentication = true }
                : config;
            route.AddEndpointFilter(selected);
            route.AddEndpointFilter<IfModifiedSinceFilter>();
            return route;
        }
    }
}
