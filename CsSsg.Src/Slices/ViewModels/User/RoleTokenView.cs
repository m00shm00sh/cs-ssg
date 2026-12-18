using CsSsg.Src.Db;
using CsSsg.Src.User;

namespace CsSsg.Src.Slices.ViewModels.User;
using Role = (RoleNamespace, string);

/// <summary>
/// A role rendered in the HTML API. The token text stays complete and the namespace drives
/// the highlight class.
/// </summary>
/// <param name="Token">formatted namespace:tag token</param>
/// <param name="Namespace">formatted namespace name (for example view or edit-comment)</param>
/// <param name="Link">optional filter link for the token</param>
public sealed record RoleTokenView(string Token, string Namespace, string? Link = null)
{
    internal static RoleTokenView FromRole(Role role, string? link = null)
        => new(RoleTokens.Format(role), RoleTokens.FormatNamespace(role.Item1), link);

    internal static RoleTokenView FromAssignment(RoleAssignment assignment, string? link = null)
        => RoleTokens.TryParseAssignment(assignment, out var role)
            ? FromRole(role, link)
            : new($"{assignment.Namespace}:{assignment.Tag}", "unknown", link);

    internal static RoleTokenView FromToken(string token, string? link = null)
        => RoleTokens.TryParseToken(token, out var role)
            ? new(RoleTokens.Format(role), RoleTokens.FormatNamespace(role.Item1), link)
            : new(token, "unknown", link);
}
