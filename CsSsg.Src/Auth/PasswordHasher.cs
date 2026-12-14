using static Soenneker.Hashing.Argon2.Argon2HashingUtil;

namespace CsSsg.Src.Auth;

/// <summary>
/// Creates and verifies password hashes.
/// </summary>
public interface IPasswordHasher
{
    /// <summary>
    /// Creates a new encoded hash for <paramref name="plainText"/>.
    /// </summary>
    /// <param name="plainText">password to hash</param>
    /// <returns>the encoded password hash</returns>
    ValueTask<string> CreateHashString(string plainText);

    /// <summary>
    /// Verifies <paramref name="plainText"/> against an encoded <paramref name="hash"/>.
    /// </summary>
    /// <param name="plainText">password to verify</param>
    /// <param name="hash">encoded password hash</param>
    /// <returns>
    /// whether the password matches the hash; <see langword="false"/> when the hash is malformed or
    /// unsupported by this hasher
    /// </returns>
    ValueTask<bool> VerifyHashString(string plainText, string hash);
}

internal sealed class Argon2IdPasswordHasher : IPasswordHasher
{
    public ValueTask<bool> VerifyHashString(string plainText, string hash)
        => Verify(plainText, hash);

    public ValueTask<string> CreateHashString(string plainText)
        => Hash(plainText);
}
