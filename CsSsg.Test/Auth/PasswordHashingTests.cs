using CsSsg.Src.Auth;

namespace CsSsg.Test.Auth;

public class PasswordHashingTests
{
    [Fact]
    public async Task Argon2IdPasswordHasher_CreatesAndVerifiesHash()
    {
        var hasher = new Argon2IdPasswordHasher();
        const string password = "correct horse battery staple";

        var hash = await hasher.CreateHashString(password);

        Assert.StartsWith("$argon2", hash, StringComparison.Ordinal);
        Assert.True(hasher.CanHandleHashString(hash));
        Assert.True(await hasher.VerifyHashString(password, hash));
    }

    [Fact]
    public async Task Argon2IdPasswordHasher_RejectsWrongPassword()
    {
        var hasher = new Argon2IdPasswordHasher();
        const string password = "correct horse battery staple";

        var hash = await hasher.CreateHashString(password);

        Assert.False(await hasher.VerifyHashString(password + "!", hash));
    }

    [Fact]
    public async Task PasswordHasherRegistry_UsesDefaultForCreationAndFindsHandlerForVerification()
    {
        var registry = new PasswordHasherRegistry([
            new OtherPrefixedPasswordHasher(),
            new DefaultPrefixedPasswordHasher()
        ]);

        var defaultHash = await registry.CreateHashString("password");
        var otherHash = await new OtherPrefixedPasswordHasher().CreateHashString("password");

        Assert.StartsWith(DefaultPrefixedPasswordHasher.Prefix, defaultHash, StringComparison.Ordinal);
        Assert.True(await registry.VerifyHashString("password", otherHash));
    }

    [Fact]
    public async Task PasswordHasherRegistry_AcceptsSingleDefaultHandler()
    {
        var registry = new PasswordHasherRegistry([new DefaultPrefixedPasswordHasher()]);

        var hash = await registry.CreateHashString("password");

        Assert.StartsWith(DefaultPrefixedPasswordHasher.Prefix, hash, StringComparison.Ordinal);
        Assert.True(await registry.VerifyHashString("password", hash));
    }

    [Fact]
    public void PasswordHasherRegistry_RejectsZeroHandlers()
    {
        Assert.Throws<InvalidOperationException>(() => new PasswordHasherRegistry([]));
    }

    [Fact]
    public void PasswordHasherRegistry_RejectsSingleHandlerWithoutDefaultAttribute()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new PasswordHasherRegistry([new OtherPrefixedPasswordHasher()]));
    }

    [Fact]
    public void PasswordHasherRegistry_RejectsMultipleDefaultHandlers()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new PasswordHasherRegistry([new DefaultPrefixedPasswordHasher(), new DefaultPrefixedPasswordHasher()]));
    }

    private sealed class OtherPrefixedPasswordHasher : IPasswordHasher
    {
        private const string Prefix = "$other$";

        public bool CanHandleHashString(string hash)
            => hash.StartsWith(Prefix, StringComparison.Ordinal);

        public ValueTask<string> CreateHashString(string plainText)
            => ValueTask.FromResult(Prefix + plainText);

        public ValueTask<bool> VerifyHashString(string plainText, string hash)
            => ValueTask.FromResult(CanHandleHashString(hash) && hash == Prefix + plainText);
    }

    [DefaultHashHandler]
    private sealed class DefaultPrefixedPasswordHasher : IPasswordHasher
    {
        public const string Prefix = "$default$";

        public bool CanHandleHashString(string hash)
            => hash.StartsWith(Prefix, StringComparison.Ordinal);

        public ValueTask<string> CreateHashString(string plainText)
            => ValueTask.FromResult(Prefix + plainText);

        public ValueTask<bool> VerifyHashString(string plainText, string hash)
            => ValueTask.FromResult(CanHandleHashString(hash) && hash == Prefix + plainText);
    }
}
