using System.Diagnostics;
using AsyncMonolith.Consumers;
using AsyncMonolith.Producers;
using AsyncMonolith.Tests.Infra;
using AsyncMonolith.Utilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>
///     Behaviour in the cases production finds: outages, lost leases, tracing, odd schedules and mapping mistakes.
/// </summary>
public class RobustnessTests
{
    [Fact]
    public async Task A_schedule_fired_using_database_time_is_immediately_due_on_that_clock()
    {
        await using var host = await SqliteTestHost.Create(o => o.UseDatabaseClock = true);
        await host.Schedule(new SingleConsumerMessage { Name = "tick" }, "* * * * *");
        host.Time.SetUtcNow(DateTimeOffset.UtcNow.AddDays(2));
        (await host.ScheduledProcessor.ProcessBatch(TestContext.Current.CancellationToken)).ShouldBe(1);
        var row = (await host.ConsumerMessages()).ShouldHaveSingleItem();
        row.CreatedAt.ShouldBe(row.AvailableAfter);
        (await host.ConsumerProcessor.ProcessBatch(TestContext.Current.CancellationToken)).ShouldBe(1);
    }

    [Fact]
    public async Task Database_clock_protects_a_live_lease_from_a_worker_clock_jump()
    {
        await using var host = await SqliteTestHost.Create(o => o.UseDatabaseClock = true);
        await host.Produce(new SingleConsumerMessage { Name = "leased" });
        var token = TestContext.Current.CancellationToken;
        var claim = (await host.ConsumerProcessor.ClaimBatch(token)).ShouldHaveSingleItem();
        host.Time.SetUtcNow(DateTimeOffset.UtcNow.AddHours(2));
        (await host.ConsumerProcessor.ClaimBatch(token)).ShouldBeEmpty();
        (await host.ConsumerProcessor.Store.RenewLease(claim, token)).ShouldBeTrue();
        claim.Message.AvailableAfter.ShouldBeLessThan(host.Now);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Consuming_continues_the_producers_trace()
    {
        var started = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name is "AsyncMonolith.Tests.Trace" or AsyncMonolithInstrumentation.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = a => { lock (started) { started.Add(a); } }
        };
        ActivitySource.AddActivityListener(listener);
        using var source = new ActivitySource("AsyncMonolith.Tests.Trace");
        await using var host = await SqliteTestHost.Create();

        ActivityTraceId traceId;
        ActivitySpanId spanId;
        using (var request = source.StartActivity("request")!)
        {
            traceId = request.TraceId;
            spanId = request.SpanId;
            await host.Produce(new SingleConsumerMessage { Name = "traced" });
        }

        await host.ConsumerProcessor.ProcessBatch(Ct);

        Activity consume;
        lock (started)
        {
            consume = started.Single(a => a.OperationName == AsyncMonolithInstrumentation.ProcessConsumerMessageActivity &&
                                          a.TraceId == traceId);
        }

        consume.ParentSpanId.ShouldBe(spanId);
    }

    [Fact]
    public async Task A_running_host_recovers_once_its_database_is_available()
    {
        var path = Path.Combine(Path.GetTempPath(), $"asyncmonolith-outage-{Guid.NewGuid():N}.db");
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddDbContext<TestDbContext>(o => o.UseSqlite($"Data Source={path}"));
        builder.Services.AddSingleton<TestConsumerInvocations>();
        builder.Services.AddAsyncMonolith<TestDbContext>(o =>
        {
            o.RegisterTypesFromAssemblyContaining<RobustnessTests>();
            o.IdlePollInterval = TimeSpan.FromMilliseconds(50);
            o.BusyPollInterval = TimeSpan.Zero;
        });
        using var host = builder.Build();
        try
        {
            // The tables don't exist yet, so every batch fails while the host runs.
            await host.StartAsync(Ct);
            await Task.Delay(500, Ct);

            using (var scope = host.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
                await db.Database.EnsureCreatedAsync(Ct);
                await scope.ServiceProvider.GetRequiredService<IProducerService>()
                    .Produce(new SingleConsumerMessage { Name = "after outage" }, cancellationToken: Ct);
                await db.SaveChangesAsync(Ct);
            }

            var invocations = host.Services.GetRequiredService<TestConsumerInvocations>();
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (invocations.GetInvocationCount(nameof(SingleConsumer)) == 0 && DateTime.UtcNow < deadline)
            {
                await Task.Delay(50, Ct);
            }

            invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(1);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task A_message_whose_processor_crashed_on_every_attempt_is_poisoned_not_run_again()
    {
        await using var host = await SqliteTestHost.Create(s => s.MaxAttempts = 2);
        await host.Produce(new SingleConsumerMessage { Name = "crashes the process" });

        // Each attempt is claimed, then the process dies before recording an outcome, so the lease runs out.
        for (var attempt = 0; attempt < 2; attempt++)
        {
            (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();
            host.Time.Advance(TimeSpan.FromMinutes(5));
        }

        (await host.ConsumerMessages()).ShouldHaveSingleItem().Attempts.ShouldBe(2);

        await host.ConsumerProcessor.ProcessBatch(Ct);

        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(0);
        (await host.ConsumerMessages()).ShouldBeEmpty();
        var poisoned = (await host.PoisonedMessages()).ShouldHaveSingleItem();
        poisoned.Attempts.ShouldBe(2);
        poisoned.LastError.ShouldNotBeNull().ShouldContain("did not complete after 2 attempts");
    }

    [Theory]
    [InlineData("not-a-trace-id", "0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef", "nope")]
    [InlineData("0123456789ABCDEF0123456789ABCDEF", "0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdeg", "0123456789abcdef")]
    public async Task A_malformed_stored_trace_context_does_not_stop_the_message_being_consumed(string traceId,
        string spanId)
    {
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == AsyncMonolithInstrumentation.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded
        };
        ActivitySource.AddActivityListener(listener);
        await using var host = await SqliteTestHost.Create();
        await host.Produce(new SingleConsumerMessage { Name = "hand edited" });
        await host.Change(db =>
        {
            var message = db.ConsumerMessages.Single();
            message.TraceId = traceId;
            message.SpanId = spanId;
        });

        (await host.ConsumerProcessor.ProcessBatch(Ct)).ShouldBe(1);

        host.Invocations.GetInvocationCount(nameof(SingleConsumer)).ShouldBe(1);
        (await host.ConsumerMessages()).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_message_whose_lease_was_lost_is_not_poisoned_by_the_old_processor()
    {
        await using var host = await SqliteTestHost.Create(s => s.MaxAttempts = 1);
        await host.Produce(new ExceptionConsumerMessage { Name = "boom" });
        var claimed = (await host.ConsumerProcessor.ClaimBatch(Ct)).ShouldHaveSingleItem();
        await host.Change(db => db.ConsumerMessages.Single().AvailableAfter = claimed.Message.AvailableAfter + 100);

        var outcome = await host.ConsumerProcessor.Store.Complete(claimed, success: false, Ct, "failed");

        outcome.ShouldBe(MessageOutcome.LeaseLost);
        (await host.PoisonedMessages()).ShouldBeEmpty();
        (await host.ConsumerMessages()).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Scheduling_an_expression_that_never_occurs_is_rejected()
    {
        await using var host = await SqliteTestHost.Create();

        var exception = await Should.ThrowAsync<InvalidOperationException>(() =>
            host.Schedule(new SingleConsumerMessage { Name = "x" }, "0 0 30 2 *"));

        exception.Message.ShouldContain("never occurs");
    }

    [Fact]
    public async Task A_stored_schedule_that_never_occurs_is_set_aside_like_any_invalid_schedule()
    {
        await using var host = await SqliteTestHost.Create();
        await host.Change(db => db.ScheduledMessages.Add(new Scheduling.ScheduledMessage
        {
            Id = "never", Tag = null, AvailableAfter = host.Now, CronExpression = "0 0 30 2 *", CronTimeZone = "UTC",
            PayloadType = nameof(SingleConsumerMessage), Payload = "{}"
        }));

        (await host.ScheduledProcessor.ProcessBatch(Ct)).ShouldBe(0);

        (await host.ScheduledMessages()).ShouldHaveSingleItem().AvailableAfter
            .ShouldBe(host.Now + Scheduling.ScheduledMessageProcessor<TestDbContext>.InvalidScheduleRetrySeconds);
    }

    [Fact]
    public void The_builder_adds_consumers_from_more_assemblies()
    {
        var services = new ServiceCollection();
        services.AddDbContext<TestDbContext>(_ => { });

        services.AddAsyncMonolith<TestDbContext>().AddConsumersFromAssemblyContaining<RobustnessTests>();

        services.ShouldContain(d => d.ServiceType == typeof(SingleConsumer));
        services.BuildServiceProvider().GetRequiredService<ConsumerRegistry>()
            .ResolvePayloadConsumerTypes(nameof(SingleConsumerMessage)).ShouldBe([nameof(SingleConsumer)]);
    }

    [Fact]
    public async Task Table_names_are_quoted_and_follow_the_mapping()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await using var plain = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(connection).Options);
        await using var prefixed = new PrefixedDbContext(new DbContextOptionsBuilder<PrefixedDbContext>().UseSqlite(connection).Options);

        AsyncMonolithTables.Name(plain.Set<ConsumerMessage>()).ShouldBe("\"consumer_messages\"");
        AsyncMonolithTables.Name(prefixed.Set<Scheduling.ScheduledMessage>()).ShouldBe("\"jobs_scheduled_messages\"");
    }

    private sealed class UnmappedDbContext(DbContextOptions<UnmappedDbContext> options) : DbContext(options);

    [Fact]
    public async Task Forgetting_ConfigureAsyncMonolith_gives_a_clear_error()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await using var db = new UnmappedDbContext(new DbContextOptionsBuilder<UnmappedDbContext>().UseSqlite(connection).Options);

        Should.Throw<InvalidOperationException>(() => AsyncMonolithTables.Name(db.Set<ConsumerMessage>()))
            .Message.ShouldContain("ConfigureAsyncMonolith");
    }
}
