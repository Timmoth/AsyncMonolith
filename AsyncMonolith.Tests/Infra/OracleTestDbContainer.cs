using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.Oracle;

namespace AsyncMonolith.Tests.Infra;

public class OracleTestDbContainer : TestDbContainerBase
{
    public override async Task InitializeContainerAsync()
    {
        var container = new OracleBuilder("gvenzl/oracle-free:23-slim-faststart").Build();
        // Kept before starting, so a container that fails to start is still cleaned up.
        DbContainer = container;
        await container.StartAsync();
        ConnectionString = container.GetConnectionString();
    }

    public override void AddDb(IServiceCollection services)
    {
        services.AddDbContext<TestDbContext>((sp, options) => { options.UseOracle(ConnectionString); }
        );
    }

    public override DbType GetDbType()
    {
        return DbType.Oracle;
    }
}
