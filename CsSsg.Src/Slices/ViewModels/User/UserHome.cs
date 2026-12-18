namespace CsSsg.Src.Slices.ViewModels.User;

public record UserHome(
    string CurrentEmail,
    string ToManagePage,
    string ToSignoutPage,
    string? AdminUsersLink = null);
