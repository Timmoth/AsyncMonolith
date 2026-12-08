## AsyncMonolith.Tests

Tests are split into two groups:

- **Fast tests** run in-process with no external services. Run them on every change:

  ```bash
  dotnet test --project AsyncMonolith.Tests --filter-not-trait "Category=Integration"
  ```

- **Integration tests** (`[Trait("Category", "Integration")]`) use Testcontainers to run against real databases, so they need Docker and are much slower. CI runs them on every push to `main`, nightly, and on pull requests that change the library, the schema scripts, the test infrastructure or package versions (or that have the `run-integration` label). Run them locally before opening such a pull request:

  ```bash
  dotnet test --project AsyncMonolith.Tests --filter-trait "Category=Integration"
  ```

On Apple Silicon, SQL Server runs under emulation and needs about 2 GB per container. If SQL Server containers exit with code 114, give Docker more memory or run the tests one class at a time with `--parallel none` (about 9 minutes for the whole suite).

Add `--coverage --coverage-output-format cobertura` to either command for a coverage report. CI uploads one for each run as an artifact.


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