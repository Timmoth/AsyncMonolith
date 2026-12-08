using AsyncMonolith.Consumers;
using AsyncMonolith.Scheduling;
using AsyncMonolith.Tests.Infra;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>The rail check's queries on every supported database.</summary>
[Trait("Category", "Integration")]
public class RailMaintenanceDbTests : DbTestsBase
{
    private static ConsumerMessage Pending(string id, string consumerType, int railId, long now) => new()
    {
        Id = id, CreatedAt = now, AvailableAfter = now, Attempts = 0, ConsumerType = consumerType, RailId = railId,
        PayloadType = nameof(RailConsumerMessage), Payload = "{\"name\":\"x\"}", DeduplicationKey = id,
        TraceId = null, SpanId = null
    };

    [Theory]
    [MemberData(nameof(GetTestDbContainers))]
    public async Task Moves_pending_messages_to_their_consumers_current_rail(TestDbContainerBase dbContainer)
    {
        try
        {
            var serviceProvider = await Setup(dbContainer);
            var now = FakeTime.GetUtcNow().ToUnixTimeSeconds();
            using (var scope = serviceProvider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                db.ConsumerMessages.Add(Pending("moved", nameof(RailConsumer2), 9, now));
                db.ConsumerMessages.Add(Pending("in-place", nameof(RailConsumer2), 2, now));
                db.ConsumerMessages.Add(Pending("unknown", "RemovedConsumer", 9, now));
                await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            var processor = serviceProvider.GetRequiredService<ScheduledMessageProcessor<TestDbContext>>();
            (await processor.CheckRailsIfDue(TestContext.Current.CancellationToken)).ShouldBe(1);

            using (var scope = serviceProvider.CreateScope())
            {
                var rails = await scope.ServiceProvider.GetRequiredService<TestDbContext>().ConsumerMessages
                    .ToDictionaryAsync(m => m.Id, m => m.RailId, TestContext.Current.CancellationToken);
                rails["moved"].ShouldBe(2);
                rails["in-place"].ShouldBe(2);
                rails["unknown"].ShouldBe(9);
            }
        }
        finally
        {
            await dbContainer.DisposeAsync();
        }
    }
}
