using Microsoft.AspNetCore.Antiforgery;

namespace CsSsg.Src.Slices.ViewModels.ApiKeys;

/// <summary>
/// One permit row rendered by the shared API-key permit fields partial.
/// </summary>
public sealed record ApiKeyPermitOption(
    string Permit,
    bool Selected,
    int? PermitLimit,
    int? WindowSeconds,
    int? MaxBatchSize,
    int DefaultPermitLimit,
    int DefaultWindowSeconds);

/// <summary>
/// Non-secret presentation metadata for one API key.
/// </summary>
public sealed record ApiKeyRowView(
    Guid Id,
    string Name,
    string Prefix,
    string Status,
    string CreatedAt,
    string? ExpiresAt,
    string? LastUsedAt,
    string? RevokedAt,
    string DetailLink,
    IReadOnlyCollection<string> Permits);

/// <summary>
/// The API-key list and create page for one target user.
/// </summary>
public sealed record ApiKeysPage(
    AntiforgeryTokenSet Antiforgery,
    string TargetEmail,
    string BackLink,
    string CreateDestination,
    IReadOnlyCollection<ApiKeyPermitOption> PermitOptions,
    IReadOnlyCollection<ApiKeyRowView> Keys);

/// <summary>
/// The API-key metadata, permit replacement, and revoke page.
/// </summary>
public sealed record ApiKeyDetailPage(
    AntiforgeryTokenSet Antiforgery,
    string TargetEmail,
    string BackLink,
    ApiKeyRowView Key,
    bool IsRevoked,
    string PermitsDestination,
    string RevokeDestination,
    IReadOnlyCollection<ApiKeyPermitOption> PermitOptions);

/// <summary>
/// The one-time plaintext-token page returned directly from the create POST.
/// </summary>
public sealed record ApiKeyCreatedPage(
    string TargetEmail,
    string Token,
    ApiKeyRowView Key,
    string DetailLink,
    string ListLink);
