using AsyncMonolith.Consumers;
using AsyncMonolith.Tests.Infra;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>
///     Pending and poisoned messages follow their consumer when it moves to another rail.
/// </summary>
public class RailMaintenanceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ConsumerMessage Pending(string id, string consumerType, int railId, long now) => new()
    {
        Id = id, CreatedAt = now, AvailableAfter = now, Attempts = 0, ConsumerType = consumerType, RailId = railId,
        PayloadType = nameof(RailConsumerMessage), Payload = "{\"name\":\"x\"}", DeduplicationKey = id,
        TraceId = null, SpanId = null
    };

    [Fact]
    public async Task Pending_messages_move_to_the_rail_their_consumer_is_on_now_and_are_consumed()
    {
        await using var host = await SqliteTestHost.Create();
        // Produced when RailConsumer2 was on rail 9; it is on rail 2 now, and nothing serves rail 9.
        await host.Change(db => db.ConsumerMessages.Add(Pending("m1", nameof(RailConsumer2), 9, host.Now)));

        (await host.ScheduledProcessor.CheckRailsIfDue(Ct)).ShouldBe(1);

        (await host.ConsumerMessages()).ShouldHaveSingleItem().RailId.ShouldBe(2);
        var processor = host.ConsumerProcessor;
        processor.SetRailId(2);
        (await processor.ProcessBatch(Ct)).ShouldBe(1);
        host.Invocations.GetInvocationCount(nameof(RailConsumer2)).ShouldBe(1);
    }

    [Fact]
    public async Task Messages_already_on_their_rail_are_left_alone()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Change(db => db.ConsumerMessages.Add(Pending("m1", nameof(RailConsumer2), 2, host.Now)));

        (await host.ScheduledProcessor.CheckRailsIfDue(Ct)).ShouldBe(0);

        (await host.ConsumerMessages()).ShouldHaveSingleItem().RailId.ShouldBe(2);
    }

    [Fact]
    public async Task Messages_for_unknown_consumers_are_reported_not_moved()
    {
        await using var host = await SqliteTestHost.Create();
        // Another instance (for example a newer version during a rolling deploy) may run this consumer.
        await host.Change(db => db.ConsumerMessages.Add(Pending("m1", "RemovedConsumer", 9, host.Now)));

        (await host.ScheduledProcessor.CheckRailsIfDue(Ct)).ShouldBe(0);

        (await host.ConsumerMessages()).ShouldHaveSingleItem().RailId.ShouldBe(9);
    }

    [Fact]
    public async Task The_check_runs_at_most_once_an_hour()
    {
        await using var host = await SqliteTestHost.Create();
        await host.ScheduledProcessor.CheckRailsIfDue(Ct);
        await host.Change(db => db.ConsumerMessages.Add(Pending("m1", nameof(RailConsumer2), 9, host.Now)));

        (await host.ScheduledProcessor.CheckRailsIfDue(Ct)).ShouldBe(0);

        host.Time.Advance(TimeSpan.FromHours(1));
        (await host.ScheduledProcessor.CheckRailsIfDue(Ct)).ShouldBe(1);
    }

    [Fact]
    public async Task A_retried_poisoned_message_goes_to_its_consumers_current_rail()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Change(db => db.PoisonedMessages.Add(new PoisonedMessage
        {
            Id = "p1", CreatedAt = host.Now, AvailableAfter = host.Now, Attempts = 5,
            ConsumerType = nameof(RailConsumer2), RailId = 9, PayloadType = nameof(RailConsumerMessage),
            Payload = "{\"name\":\"x\"}", DeduplicationKey = "p1", TraceId = null, SpanId = null
        }));

        using (var scope = host.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<IPoisonedMessageService>().Retry("p1", Ct)).ShouldBeTrue();
        }

        (await host.ConsumerMessages()).ShouldHaveSingleItem().RailId.ShouldBe(2);
    }

    [Fact]
    public async Task A_retried_poisoned_message_for_an_unknown_consumer_keeps_its_rail()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Change(db => db.PoisonedMessages.Add(new PoisonedMessage
        {
            Id = "p1", CreatedAt = host.Now, AvailableAfter = host.Now, Attempts = 5,
            ConsumerType = "RemovedConsumer", RailId = 9, PayloadType = nameof(RailConsumerMessage),
            Payload = "{}", DeduplicationKey = "p1", TraceId = null, SpanId = null
        }));

        using (var scope = host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IPoisonedMessageService>().Retry("p1", Ct);
        }

        (await host.ConsumerMessages()).ShouldHaveSingleItem().RailId.ShouldBe(9);
    }
}
