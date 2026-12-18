using CsSsg.Src.Post;

namespace CsSsg.Src.Slices.ViewModels.User;

/// <summary>
/// The current roles page for a user.
/// </summary>
/// <param name="TargetEmail">user whose roles are shown</param>
/// <param name="Roles">highlighted role tokens</param>
/// <param name="RoleHistoryLink">link to the role history page, if the viewer may read it</param>
/// <param name="DetailsLink">link to the user details page, if the viewer may read it</param>
public sealed record UserRolesPage(
    string TargetEmail,
    IReadOnlyList<RoleTokenView> Roles,
    string? RoleHistoryLink,
    string? DetailsLink);

/// <summary>
/// The role history page for a user.
/// </summary>
/// <param name="TargetEmail">user whose history is shown</param>
/// <param name="Revisions">role revisions, newest first</param>
/// <param name="RolesLink">link to the current roles page</param>
/// <param name="DetailsLink">link to the user details page, if the viewer may read it</param>
public sealed record UserRoleHistoryPage(
    string TargetEmail,
    IReadOnlyCollection<TagRevision> Revisions,
    string RolesLink,
    string? DetailsLink);
