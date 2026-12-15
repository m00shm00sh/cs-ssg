using CsSsg.Src.Db;

namespace CsSsg.Src.ApiKeys;

/// <summary>
/// One requested permit. Missing limit fields mean the permit inherits the owner/default limit. Supplying
/// either limit field requires both, and is admin-only.
/// </summary>
public sealed record ApiKeyPermitInput(
    string Permit,
    int? PermitLimit = null,
    int? WindowSeconds = null,
    int? MaxBatchSize = null);

/// <summary>
/// Creates a key for the current user or, for administrators, for another user.
/// </summary>
public sealed record CreateApiKeyRequest(
    string Name,
    DateTime? ExpiresAt = null,
    IReadOnlyCollection<ApiKeyPermitInput>? Permits = null);

/// <summary>
/// Replaces the complete permit set of an existing key.
/// </summary>
public sealed record ReplaceApiKeyPermitsRequest(IReadOnlyCollection<ApiKeyPermitInput> Permits);

/// <summary>
/// Permit metadata returned by key-management endpoints.
/// </summary>
public sealed record ApiKeyPermitView(
    string Permit,
    string Mode,
    int? PermitLimit,
    int? WindowSeconds,
    int? MaxBatchSize);

/// <summary>
/// Non-secret API-key metadata. The token and its hash are never returned here.
/// </summary>
public sealed record ApiKeyView(
    Guid Id,
    string Name,
    string Prefix,
    DateTime CreatedAt,
    DateTime? ExpiresAt,
    DateTime? RevokedAt,
    DateTime? LastUsedAt,
    IReadOnlyCollection<ApiKeyPermitView> Permits);

/// <summary>
/// Create response. <see cref="Token"/> is the only time the plaintext key is returned.
/// </summary>
public sealed record CreatedApiKey(ApiKeyView Key, string Token);

internal enum ApiKeyFailure
{
    Invalid,
    NotFound,
    NotPermitted,
    Conflict
}

internal static class ApiKeyViewExtensions
{
    extension(ApiKey key)
    {
        internal ApiKeyView ToView()
            => new(
                key.Id,
                key.Name,
                key.KeyPrefix,
                key.CreatedAt,
                key.ExpiresAt,
                key.RevokedAt,
                key.LastUsedAt,
                key.Permits
                    .OrderBy(permit => permit.Permit, StringComparer.Ordinal)
                    .Select(permit => new ApiKeyPermitView(
                        permit.Permit,
                        permit.PermitMode == ApiKeyPermitMode.Inherit ? "inherit" : "limit",
                        permit.PermitLimit,
                        permit.WindowSeconds,
                        permit.MaxBatchSize))
                    .ToArray());
    }
}
