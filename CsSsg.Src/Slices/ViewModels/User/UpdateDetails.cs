using Microsoft.AspNetCore.Antiforgery;

namespace CsSsg.Src.Slices.ViewModels.User;

public record UpdateDetails(AntiforgeryTokenSet Antiforgery,
    string CurrentEmail,
    bool CanEditDetails,
    string Destination,
    string DeleteActionLink,
    bool CanChangeRoles,
    string RoleDestination,
    string Roles,
    string EditableRoles)
    : Form(Destination, "Update Details", Antiforgery);
