## AsyncMonolith.Tests

Install the .NET 11 SDK specified in `global.json`. Run `dotnet test --project AsyncMonolith.Tests` during development. The default run includes in-process SQLite tests and needs no Docker. xUnit reports the Docker cases as skipped.

| What to run | Command |
| --- | --- |
| One class while iterating | `dotnet test --project AsyncMonolith.Tests --filter-class AsyncMonolith.Tests.ConsumerProcessingTests` |
| Fast suite without skipped-test output | `dotnet test --project AsyncMonolith.Tests --filter-not-trait Category=Integration` |
| Docker tests only | `dotnet test --project AsyncMonolith.Tests --explicit on --filter-trait Category=Integration` |
| Full release suite | `dotnet test --project AsyncMonolith.Tests -c Release --explicit on` |

CI runs the fast suite on pull requests and pushes to main. It also runs Docker tests on pushes to main, nightly, and on pull requests that change the library, schema scripts, test infrastructure, package versions, SDK or test workflow, or carry the `run-integration` label. For changes to provider SQL, locking or schema mapping, run the Docker tests locally or select **integration** when manually running the **Test** workflow. The **Release** workflow runs both groups before packaging, including during dry runs.

Use `[IntegrationTheory]` for new Docker theories. It sets both xUnit's explicit flag and the integration category. Add `--explicit on` even when selecting a Docker test by class or method.

On Apple Silicon, SQL Server runs under emulation and needs about 2 GB per container. If SQL Server containers exit with code 114, give Docker more memory or run the tests one class at a time with `--parallel none` (about 9 minutes for the whole suite).

Add `--coverage --coverage-output-format cobertura` to a test command for a coverage report. CI uploads one for each run as an artifact.


## AsyncMonolith.TestHelpers

[![NuGet](https://img.shields.io/nuget/v/AsyncMonolith.TestHelpers)](https://www.nuget.org/packages/AsyncMonolith.TestHelpers)

Install the TestHelpers package to help with unit / integration tests. It targets xunit v3 (`xunit.v3`).

### FakeIdGenerator

Generates sequential fake id's of the format `$"fake-id-{invocationCount}"`

### ConsumerMessageTestHelpers

Static methods for asserting messages have been inserted into the `consumer_messages` table.

### FakeProducerService

Provides a fake `IProducerService` implementation, which is useful for asserting messages have been published without using a database.

### FakeScheduleService

Provides a fake `IScheduleService` implementation, which is useful for asserting messages have been scheduled without using a database.

### SetupTestHelpers

Includes two methods to configure your `IServiceCollection` without including the background services for processing messages. 

- `AddFakeAsyncMonolithBaseServices` configures fake services which don't depend on a database
- `AddRealAsyncMonolithBaseServices` configures real services without registering the background processors

### TestConsumerMessageProcessor

Static methods for invoking and testing your consumers.

### ConsumerTestBase

The `ConsumerTestBase` offers a way to write simple tests for your consumers

```cs
public class CancelShipmentTests : ConsumerTestBase
{
    public CancelShipmentTests(ITestOutputHelper testOutputHelper) : base(testOutputHelper)
    {
    }
    private readonly string _inMemoryDatabaseName = Guid.NewGuid().ToString();
    protected override Task Setup(IServiceCollection services)
    {
        services.AddDbContext<ApplicationDbContext>((sp, options) =>
            {
                options.UseInMemoryDatabase(_inMemoryDatabaseName);
            }
        );

        services.AddRealAsyncMonolithBaseServices<ApplicationDbContext>(options =>
            options.RegisterTypesFromAssemblyContaining<Program>());
        return Task.CompletedTask;
    }

    [Fact]
    public async Task OrderCancelled_Sets_Shipment_Status_To_Cancelled()
    {
        // Given
        var model = new Shipment
        {
            Id = "test-shipment-id",
            OrderId = "test-order-id",
            Status = "pending",
        };

        using (var scope = Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            dbContext.Shipments.Add(model);
            await dbContext.SaveChangesAsync();
        }

        // When
        await Process<CancelShipmentConsumer, OrderCancelled>(new OrderCancelled()
        {
            OrderId = model.OrderId
        });

        // Then
        using (var scope = Services.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var shipment = await dbContext.Shipments.FirstOrDefaultAsync(c => c.Id == model.Id);
            shipment.Status.Should().Be("cancelled");
            await dbContext.SaveChangesAsync();
        }
    }
}
```