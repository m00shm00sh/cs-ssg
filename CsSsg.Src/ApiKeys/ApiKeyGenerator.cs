using System.Security.Cryptography;
using System.Text;

namespace CsSsg.Src.ApiKeys;

/// <summary>
/// Generates opaque API-key tokens. Only the token hash is persisted by the caller; the plaintext token is
/// returned exactly once at creation.
/// </summary>
internal static class ApiKeyGenerator
{
    private const string TokenPrefix = "cssg";
    private const int PrefixBytes = 6;
    private const int SecretBytes = 32;

    internal static GeneratedApiKey Generate()
    {
        var prefix = _base64Url(RandomNumberGenerator.GetBytes(PrefixBytes));
        var secret = _base64Url(RandomNumberGenerator.GetBytes(SecretBytes));
        var token = $"{TokenPrefix}_{prefix}_{secret}";
        return new GeneratedApiKey(token, $"{TokenPrefix}_{prefix}", Hash(token));
    }

    internal static byte[] Hash(string token)
        => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string _base64Url(byte[] value)
        => Convert.ToBase64String(value)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}

internal readonly record struct GeneratedApiKey(string Token, string Prefix, byte[] Hash);
