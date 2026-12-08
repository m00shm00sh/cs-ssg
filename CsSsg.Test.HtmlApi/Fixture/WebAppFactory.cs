using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

using CsSsg.Src.Auth;
using CsSsg.Src.Program;

using CsSsg.Test.Fixtures;

namespace CsSsg.Test.HtmlApi.Fixture;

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
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DbUrl"] = dbFixture.ConnectionString,
                ["Features"] = string.Join(",", Features.HtmlApi, Features.DbMediaStorage)
            });
        });
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IPasswordHasher>();
            services.AddSingleton(hashingFixture.Handler);
            services.AddDataProtection()
                .PersistKeysToFileSystem(new DirectoryInfo("./keys"))
                .SetApplicationName("csssg-htmlapitest");
        });
        return base.CreateHost(builder);
    }
}