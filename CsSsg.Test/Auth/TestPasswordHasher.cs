using System.Security.Cryptography;
using System.Text;

using CsSsg.Src.Auth;

namespace CsSsg.Test.Auth;

/// <summary>
/// Deliberately fast and weak password hasher for tests only.
/// <br/>
/// Never use this outside of test projects.
/// </summary>
[DefaultHashHandler]
public sealed class TestPasswordHasher : IPasswordHasher
{
    internal const string Prefix = "$test-sha256$";

    public bool CanHandleHashString(string hash)
        => hash.StartsWith(Prefix, StringComparison.Ordinal);

    public ValueTask<string> CreateHashString(string plainText)
        => ValueTask.FromResult(HashString(plainText));

    public ValueTask<bool> VerifyHashString(string plainText, string hash)
    {
        if (!CanHandleHashString(hash))
            return ValueTask.FromResult(false);
        var expected = Encoding.ASCII.GetBytes(HashString(plainText));
        var actual = Encoding.ASCII.GetBytes(hash);
        return ValueTask.FromResult(CryptographicOperations.FixedTimeEquals(expected, actual));
    }

    private static string HashString(string plainText)
        => Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plainText)));
}
