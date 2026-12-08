using System.Security.Cryptography;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Program;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.JsonApi.Fixture;

internal class WebAppFactory(
    ITestOutputHelper outputHelper, PostgresFixture dbFixture, PasswordHashingFixture hashingFixture)
    : WebApplicationFactory<Program>
{
    protected override IHost CreateHost(IHostBuilder builder)
    {
        builder.ConfigureLogging(logging =>
        {
            logging.AddXUnit(outputHelper);
        });
        // see https://github.com/dotnet/aspnetcore/issues/37680#issuecomment-1032922656
        builder.ConfigureHostConfiguration(config =>
        {
            var randomBytes = RandomNumberGenerator.GetBytes(64);
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DbUrl"] = dbFixture.ConnectionString,
                ["Features"] = string.Join(",", Features.JsonApi, Features.DbMediaStorage),
                ["Jwt:Issuer"] = "csssg-v1-jsonapitest",
                ["Jwt:Secret"]  = Convert.ToBase64String(randomBytes)
            });
        });
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPasswordHasher>();
            services.AddSingleton(hashingFixture.Handler);
        });
        return base.CreateHost(builder);
    }
}