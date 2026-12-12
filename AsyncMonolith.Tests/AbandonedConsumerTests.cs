using AsyncMonolith.Tests.Infra;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>
///     Consumers that ignore their cancellation token: how their runs are tracked, and the limit on how many may
///     still be running on a rail.
/// </summary>
public class AbandonedConsumerTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Each StubbornConsumer run waits on its own gate, released in the order the runs started.</summary>
    private static Queue<TaskCompletionSource> HoldEachRun(SqliteTestHost host)
    {
        var gates = new Queue<TaskCompletionSource>();
        host.Services.GetRequiredService<ConsumerHook>().OnConsume = _ =>
        {
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gates)
            {
                gates.Enqueue(gate);
            }

            return gate.Task;
        };
        return gates;
    }

    [Fact]
    public async Task Already_finished_run_releases_capacity_even_when_persistence_completes_inline()
    {
        await using var host = await SqliteTestHost.Create(o => o.MaxAbandonedConsumersPerRail = 1);
        await host.Produce(new StubbornMessage());
        var processor = host.ConsumerProcessor;
        var claim = (await processor.ClaimBatch(Ct)).ShouldHaveSingleItem();
        processor.TrackAbandoned(claim, "timeout", Task.CompletedTask, System.Diagnostics.Stopwatch.GetTimestamp());
        await processor.WaitForAbandoned().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        processor.AtAbandonedLimit().ShouldBeFalse();
        await host.Produce(new SingleConsumerMessage { Name = "next" });
        (await processor.ProcessBatch(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task Synchronous_consumer_does_not_block_the_rail_past_its_deadline()
    {
        await using var host = await SqliteTestHost.Create(o => o.BatchSize = 1, fileDatabase: true);
        using var gate = new ManualResetEventSlim();
        host.Services.GetRequiredService<ConsumerHook>().OnConsume = _ =>
        {
            gate.Wait(TimeSpan.FromSeconds(15), Ct);
            return Task.CompletedTask;
        };
        await host.Produce(new StubbornMessage());
        try
        {
            (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(0);
            host.ConsumerProcessor.WaitForAbandoned().IsCompleted.ShouldBeFalse();
            await host.Produce(new SingleConsumerMessage { Name = "next" });
            (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(1);
        }
        finally
        {
            gate.Set();
            await host.ConsumerProcessor.WaitForAbandoned().WaitAsync(TimeSpan.FromSeconds(5), Ct);
        }

        host.Invocations.GetInvocationCount("StubbornConsumer:scope still usable").ShouldBe(1);
    }

    [Fact]
    public async Task Shutdown_waits_for_every_run_of_a_message_abandoned_twice()
    {
        await using var host = await SqliteTestHost.Create(fileDatabase: true);
        var gates = HoldEachRun(host);
        await host.Produce(new StubbornMessage());
        var processor = host.ConsumerProcessor;

        await processor.ProcessBatch(Ct);
        // The lease (1 s timeout + 30 s) runs out while the first run continues, so the message is claimed again.
        host.Time.Advance(TimeSpan.FromSeconds(40));
        await processor.ProcessBatch(Ct);
        host.Invocations.GetInvocationCount(nameof(StubbornConsumer)).ShouldBe(2);

        gates.Dequeue().SetResult();
        await Task.Delay(200, Ct);

        // The second run is still going, so shutdown must still wait for it.
        processor.WaitForAbandoned().IsCompleted.ShouldBeFalse();

        gates.Dequeue().SetResult();
        await processor.WaitForAbandoned().WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task A_rail_stops_claiming_while_its_abandoned_consumers_are_at_the_limit()
    {
        await using var host = await SqliteTestHost.Create(s => s.MaxAbandonedConsumersPerRail = 1,
            fileDatabase: true);
        var gates = HoldEachRun(host);
        await host.Produce(new StubbornMessage());
        var processor = host.ConsumerProcessor;
        await processor.ProcessBatch(Ct);
        processor.AtAbandonedLimit().ShouldBeTrue();

        // Due, but not claimed while the abandoned consumer is still running.
        await host.Produce(new SingleConsumerMessage { Name = "waiting" });
        (await processor.ProcessBatch(Ct)).ShouldBe(0);
        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(0);

        gates.Dequeue().SetResult();
        await processor.WaitForAbandoned().WaitAsync(TimeSpan.FromSeconds(10), Ct);

        (await processor.ProcessBatch(Ct)).ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(1);
    }

    [Fact]
    public async Task The_default_limit_is_twice_the_batch_size()
    {
        new Utilities.AsyncMonolithOptions { BatchSize = 7 }.GetMaxAbandonedConsumersPerRail().ShouldBe(14);
        new Utilities.AsyncMonolithOptions { BatchSize = 7, MaxAbandonedConsumersPerRail = 3 }
            .GetMaxAbandonedConsumersPerRail().ShouldBe(3);
        await Task.CompletedTask;
    }
}
