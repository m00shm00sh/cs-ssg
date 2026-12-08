using static Soenneker.Hashing.Argon2.Argon2HashingUtil;

namespace CsSsg.Src.Auth;

/// <summary>
/// Marks the password hash handler used to create new hashes.
/// Exactly one registered handler must have this attribute.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class DefaultHashHandlerAttribute : Attribute;

/// <summary>
/// Creates and verifies password hashes.
/// </summary>
public interface IPasswordHasher
{
    /// <summary>
    /// Queries whether the encoded <paramref name="hash"/> is in a format this hasher can verify.
    /// </summary>
    /// <param name="hash">encoded password hash</param>
    /// <returns>whether the hash can be verified by this hasher</returns>
    bool CanHandleHashString(string hash);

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
    /// <returns>whether the password matches the hash</returns>
    ValueTask<bool> VerifyHashString(string plainText, string hash);
}

/// <summary>
/// Selects among registered password hash handlers.
/// New hashes use the handler marked with <see cref="DefaultHashHandlerAttribute"/>,
/// while existing hashes are verified by the handler that recognizes their format.
/// </summary>
public sealed class PasswordHasherRegistry
{
    private readonly IReadOnlyList<IPasswordHasher> _handlers;

    private readonly IPasswordHasher _defaultHandler;

    public PasswordHasherRegistry(IEnumerable<IPasswordHasher> handlers)
    {
        _handlers = handlers.Distinct().ToList();

        var defaultHandlers = _handlers
            .Where(h => h.GetType().IsDefined(typeof(DefaultHashHandlerAttribute), inherit: false))
            .ToList();
        if (defaultHandlers.Count != 1)
            throw new InvalidOperationException(
                $"expected exactly one password hash handler marked with {nameof(DefaultHashHandlerAttribute)}, " +
                $"found {defaultHandlers.Count}");
        _defaultHandler = defaultHandlers[0];
    }

    /// <summary>
    /// Creates a new hash using the default handler.
    /// </summary>
    /// <param name="plainText">password to hash</param>
    /// <returns>the encoded password hash</returns>
    public ValueTask<string> CreateHashString(string plainText)
        => _defaultHandler.CreateHashString(plainText);

    /// <summary>
    /// Queries whether any registered handler recognizes <paramref name="hash"/>.
    /// </summary>
    /// <param name="hash">encoded password hash</param>
    /// <returns>whether the hash can be verified</returns>
    public bool CanHandleHashString(string hash)
        => FindHandlerByHash(hash) is not null;

    /// <summary>
    /// Verifies <paramref name="plainText"/> using the handler that recognizes <paramref name="hash"/>.
    /// </summary>
    /// <param name="plainText">password to verify</param>
    /// <param name="hash">encoded password hash</param>
    /// <returns>whether the password matches the hash</returns>
    public ValueTask<bool> VerifyHashString(string plainText, string hash)
        => FindHandlerByHashOrThrow(hash).VerifyHashString(plainText, hash);

    internal IPasswordHasher? FindHandlerByHash(string hash)
        => _handlers.FirstOrDefault(h => h.CanHandleHashString(hash));

    internal IPasswordHasher FindHandlerByHashOrThrow(string hash)
        => FindHandlerByHash(hash) ?? throw new InvalidOperationException("couldn't find hash handler");
}

[DefaultHashHandler]
internal sealed class Argon2IdPasswordHasher : IPasswordHasher
{
    public bool CanHandleHashString(string hash)
        => hash.StartsWith("$argon2", StringComparison.Ordinal);

    public ValueTask<bool> VerifyHashString(string plainText, string hash)
        => Verify(plainText, hash);

    public ValueTask<string> CreateHashString(string plainText)
        => Hash(plainText);
}
