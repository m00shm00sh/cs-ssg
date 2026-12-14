using CsSsg.Src.Auth;
using CsSsg.Test.Auth;

namespace CsSsg.Test.Fixtures;

public class PasswordHashingFixture
{
    public IPasswordHasher Hasher { get; } = new TestPasswordHasher();
}
