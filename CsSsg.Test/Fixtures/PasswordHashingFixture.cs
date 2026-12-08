using CsSsg.Src.Auth;
using CsSsg.Test.Auth;

namespace CsSsg.Test.Fixtures;

public class PasswordHashingFixture
{
    public IPasswordHasher Handler { get; } = new TestPasswordHasher();
    public PasswordHasherRegistry PasswordSvc { get; }

    public PasswordHashingFixture()
    {
        PasswordSvc = new PasswordHasherRegistry([Handler]);
    }
}
