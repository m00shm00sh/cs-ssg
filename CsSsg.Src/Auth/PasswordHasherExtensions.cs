using Microsoft.Extensions.DependencyInjection;

namespace CsSsg.Src.Auth;

internal static class PasswordHasherExtensions
{
    /// <summary>
    /// Resolves the single registered <see cref="IPasswordHasher"/>.
    /// </summary>
    /// <param name="services">service provider to query</param>
    /// <returns>the only registered password hasher</returns>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the service provider does not contain exactly one <see cref="IPasswordHasher"/> registration.
    /// </exception>
    public static IPasswordHasher GetSinglePasswordHasher(this IServiceProvider services)
    {
        var hashers = services.GetServices<IPasswordHasher>().ToArray();
        if (hashers.Length != 1)
            throw new InvalidOperationException(
                $"expected exactly one {nameof(IPasswordHasher)} registration, found {hashers.Length}");
        return hashers[0];
    }
}
