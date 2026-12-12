using AsyncMonolith.Tests.Infra;
using Shouldly;

namespace AsyncMonolith.Tests;

public class ClaimCommandCountTests
{
    [Fact]
    public async Task Two_successful_parallel_deliveries_use_five_database_commands()
    {
        var commands = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var host = await SqliteTestHost.Create(fileDatabase: true, onCommand: commands.Enqueue);
        await host.Produce(new SingleConsumerMessage { Name = "one" });
        await host.Produce(new SingleConsumerMessage { Name = "two" });
        commands.Clear();
        (await host.ConsumerProcessor.ProcessBatch(TestContext.Current.CancellationToken)).ShouldBe(2);
        // One fetch, two conditional claims and two guarded deletes. Excludes transaction boundaries.
        commands.Count.ShouldBe(5);
    }
}
