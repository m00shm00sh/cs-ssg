namespace CsSsg.Src.Slices.ViewModels.User;

public record UserHome(
    string CurrentEmail,
    string ToManagePage,
    string ToSignoutPage,
    string ToApiKeysPage,
    string? AdminUsersLink = null);
