using AsyncMonolith.Consumers;
using AsyncMonolith.Producers;
using AsyncMonolith.Tests.Infra;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>The statistics query on every supported database.</summary>
[Trait("Category", "Integration")]
public class QueueStatisticsDbTests : DbTestsBase
{
    [Theory]
    [MemberData(nameof(GetTestDbContainers))]
    public async Task Statistics_are_read_in_one_aggregate_query(TestDbContainerBase dbContainer)
    {
        try
        {
            var serviceProvider = await Setup(dbContainer);
            var ct = TestContext.Current.CancellationToken;

            using (var scope = serviceProvider.CreateScope())
            {
                var statistics = await scope.ServiceProvider.GetRequiredService<IQueueStatisticsService>().Read(ct);
                statistics.ShouldBe(new QueueStatistics(0, 0, 0, 0, 0));

                var producer = scope.ServiceProvider.GetRequiredService<IProducerService>();
                await producer.Produce(new SingleConsumerMessage { Name = "due" }, cancellationToken: ct);
                await producer.Produce(new SingleConsumerMessage { Name = "later" }, TimeSpan.FromMinutes(5),
                    cancellationToken: ct);
                await scope.ServiceProvider.GetRequiredService<TestDbContext>().SaveChangesAsync(ct);
            }

            FakeTime.Advance(TimeSpan.FromSeconds(30));

            using (var scope = serviceProvider.CreateScope())
            {
                var statistics = await scope.ServiceProvider.GetRequiredService<IQueueStatisticsService>().Read(ct);
                statistics.ShouldBe(new QueueStatistics(1, 1, 30, 0, 0));
            }
        }
        finally
        {
            await dbContainer.DisposeAsync();
        }
    }
}
