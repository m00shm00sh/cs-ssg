using CsSsg.Src.Auth;
using Microsoft.Extensions.DependencyInjection;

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
    public async Task Argon2IdPasswordHasher_RejectsMalformedHash()
    {
        var hasher = new Argon2IdPasswordHasher();

        Assert.False(await hasher.VerifyHashString("password", "not a hash"));
        Assert.False(await hasher.VerifyHashString("password", "$other$password"));
        Assert.False(await hasher.VerifyHashString("password", ""));
    }

    [Fact]
    public void GetSinglePasswordHasher_AcceptsSingleRegistration()
    {
        var hasher = new TestPasswordHasher();
        var services = new ServiceCollection();
        services.AddSingleton<IPasswordHasher>(hasher);
        using var provider = services.BuildServiceProvider();

        Assert.Same(hasher, provider.GetSinglePasswordHasher());
    }

    [Fact]
    public void GetSinglePasswordHasher_RejectsZeroRegistrations()
    {
        var services = new ServiceCollection();
        using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetSinglePasswordHasher());
    }

    [Fact]
    public void GetSinglePasswordHasher_RejectsMultipleRegistrations()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IPasswordHasher, TestPasswordHasher>();
        services.AddSingleton<IPasswordHasher, TestPasswordHasher>();
        using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() => provider.GetSinglePasswordHasher());
    }
}
