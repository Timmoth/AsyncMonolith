using AsyncMonolith.Consumers;
using AsyncMonolith.Producers;
using AsyncMonolith.Tests.Infra;
using AsyncMonolith.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace AsyncMonolith.Tests;

public class ConsumerMessageFetcherTests : DbTestsBase
{
    [IntegrationTheory]
    [MemberData(nameof(GetTestDbTypesWithoutEf))]
    public async Task Two_worker_stores_share_one_claim_and_reject_the_old_owner_after_takeover(DbType dbType)
    {
        await using var container = GetTestDbContainer(dbType);
        await using var services = await Setup(container, new AsyncMonolithOptions());
        using (var scope = services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IProducerService>()
                .Produce(new SingleConsumerMessage { Name = "race" }, cancellationToken: Ct);
            await scope.ServiceProvider.GetRequiredService<TestDbContext>().SaveChangesAsync(Ct);
        }

        var left = services.GetRequiredService<ConsumerMessageProcessor<TestDbContext>>();
        var right = ActivatorUtilities.CreateInstance<ConsumerMessageProcessor<TestDbContext>>(services);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<List<ClaimedMessage>> Claim(ConsumerMessageProcessor<TestDbContext> processor)
        {
            await gate.Task.WaitAsync(Ct);
            return await processor.ClaimBatch(Ct);
        }

        var both = Task.WhenAll(Claim(left), Claim(right));
        gate.SetResult();
        var original = (await both).SelectMany(batch => batch).ShouldHaveSingleItem();
        FakeTime.SetUtcNow(DateTimeOffset.FromUnixTimeSeconds(original.Message.AvailableAfter));
        var current = (await right.ClaimBatch(Ct)).ShouldHaveSingleItem();
        (await left.Store.Complete(original, true, Ct)).ShouldBe(MessageOutcome.LeaseLost);
        current.Message.Attempts.ShouldBe(2);
        (await right.Store.Complete(current, true, Ct)).ShouldBe(MessageOutcome.Consumed);
        using var check = services.CreateScope();
        (await check.ServiceProvider.GetRequiredService<TestDbContext>().ConsumerMessages.CountAsync(Ct)).ShouldBe(0);
    }

    [IntegrationTheory]
    [MemberData(nameof(GetTestDbTypesWithoutEf))]
    public async Task Database_clock_returns_utc_seconds_inside_a_claim_transaction(DbType dbType)
    {
        await using var container = GetTestDbContainer(dbType);
        await using var services = await Setup(container, new AsyncMonolithOptions());
        var db = services.GetRequiredService<TestDbContext>();
        var token = TestContext.Current.CancellationToken;
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var before = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds();
        var now = await Database.WorkerClock.Now(db, FakeTime, true, token);
        now.ShouldBeInRange(before, DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds());
    }

    [IntegrationTheory]
    [MemberData(nameof(GetTestDbTypes))]
    public async Task Fetch_Returns_Batch_Of_Messages(DbType dbType)
    {
        var dbContainer = GetTestDbContainer(dbType);

        try
        {
            // Given
            var settings = new AsyncMonolithOptions();
            var serviceProvider = await Setup(dbContainer, settings);
            var dbContext = serviceProvider.GetRequiredService<TestDbContext>();
            var producer = serviceProvider.GetRequiredService<IProducerService>();
            var fetcher = serviceProvider.GetRequiredService<IConsumerMessageFetcher>();

            var messages = new List<SingleConsumerMessage>();
            for (var i = 0; i < 2 * settings.BatchSize; i++)
            {
                messages.Add(new SingleConsumerMessage
                {
                    Name = "test-name"
                });
            }

            await producer.ProduceList(messages, cancellationToken: TestContext.Current.CancellationToken);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

            // When
            var dbMessages = await fetcher.Fetch(dbContext.ConsumerMessages, FakeTime.GetUtcNow().ToUnixTimeSeconds(), 0,
                CancellationToken.None);

            // Then
            dbMessages.Count.ShouldBe(settings.BatchSize);
        }
        finally
        {
            await dbContainer.DisposeAsync();
        }
    }
    
    [IntegrationTheory]
    [MemberData(nameof(GetTestDbTypes))]
    public async Task Fetch_Returns_Messages_Partitioned_By_Rail(DbType dbType)
    {
        var dbContainer = GetTestDbContainer(dbType);

        try
        {
            // Given
            var settings = new AsyncMonolithOptions();
            var serviceProvider = await Setup(dbContainer, settings);
            var dbContext = serviceProvider.GetRequiredService<TestDbContext>();
            var producer = serviceProvider.GetRequiredService<IProducerService>();
            var fetcher = serviceProvider.GetRequiredService<IConsumerMessageFetcher>();

            await producer.Produce(new RailConsumerMessage() { }, cancellationToken: TestContext.Current.CancellationToken);
            await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);

            // When
            var rail0Messages = await fetcher.Fetch(dbContext.ConsumerMessages, FakeTime.GetUtcNow().ToUnixTimeSeconds(), 0,
                CancellationToken.None);
            
            var rail1Messages = await fetcher.Fetch(dbContext.ConsumerMessages, FakeTime.GetUtcNow().ToUnixTimeSeconds(), 1,
                CancellationToken.None);
            
            var rail2Messages = await fetcher.Fetch(dbContext.ConsumerMessages, FakeTime.GetUtcNow().ToUnixTimeSeconds(), 2,
                CancellationToken.None);

            // Then
            rail0Messages.Count.ShouldBe(1);
            rail1Messages.Count.ShouldBe(1);
            rail2Messages.Count.ShouldBe(1);

            rail0Messages.Single().RailId.ShouldBe(0);
            rail1Messages.Single().RailId.ShouldBe(1);
            rail2Messages.Single().RailId.ShouldBe(2);

            rail0Messages.Single().ConsumerType.ShouldBe(nameof(RailConsumer0));
            rail1Messages.Single().ConsumerType.ShouldBe(nameof(RailConsumer1));
            rail2Messages.Single().ConsumerType.ShouldBe(nameof(RailConsumer2));
        }
        finally
        {
            await dbContainer.DisposeAsync();
        }
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ConsumerMessage Message(string id, long createdAt, long availableAfter, int railId = 0) => new()
    {
        Id = id,
        CreatedAt = createdAt,
        AvailableAfter = availableAfter,
        Attempts = 0,
        ConsumerType = nameof(SingleConsumer),
        PayloadType = nameof(SingleConsumerMessage),
        Payload = "{}",
        DeduplicationKey = id,
        RailId = railId,
        TraceId = null,
        SpanId = null
    };

    [IntegrationTheory]
    [MemberData(nameof(GetTestDbTypes))]
    public async Task Fetch_returns_only_messages_that_are_due(DbType dbType)
    {
        var dbContainer = GetTestDbContainer(dbType);
        try
        {
            var serviceProvider = await Setup(dbContainer);
            var dbContext = serviceProvider.GetRequiredService<TestDbContext>();
            var fetcher = serviceProvider.GetRequiredService<IConsumerMessageFetcher>();
            var now = FakeTime.GetUtcNow().ToUnixTimeSeconds();
            dbContext.ConsumerMessages.AddRange(
                Message("past", now - 100, now - 10),
                Message("now", now - 100, now),
                Message("future", now - 100, now + 1));
            await dbContext.SaveChangesAsync(Ct);

            var fetched = await fetcher.Fetch(dbContext.ConsumerMessages, now, 0, Ct);

            fetched.Select(m => m.Id).Order().ShouldBe(["now", "past"]);
        }
        finally
        {
            await dbContainer.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [MemberData(nameof(GetTestDbTypes))]
    public async Task Fetch_returns_the_earliest_due_messages_first_with_ties_broken_by_id(DbType dbType)
    {
        var dbContainer = GetTestDbContainer(dbType);
        try
        {
            var serviceProvider = await Setup(dbContainer, new AsyncMonolithOptions { BatchSize = 3 });
            var dbContext = serviceProvider.GetRequiredService<TestDbContext>();
            var fetcher = serviceProvider.GetRequiredService<IConsumerMessageFetcher>();
            var now = FakeTime.GetUtcNow().ToUnixTimeSeconds();
            // Inserted out of order. Creation time doesn't affect the order, only due time and then id.
            dbContext.ConsumerMessages.AddRange(
                Message("d", now - 50, now),
                Message("c", now - 1, now - 1),
                Message("b", now - 1, now - 2),
                Message("a", now, now - 2));
            await dbContext.SaveChangesAsync(Ct);

            var fetched = await fetcher.Fetch(dbContext.ConsumerMessages, now, 0, Ct);

            fetched.Select(m => m.Id).ShouldBe(["a", "b", "c"]);
        }
        finally
        {
            await dbContainer.DisposeAsync();
        }
    }

    [IntegrationTheory]
    [MemberData(nameof(GetTestDbTypesWithoutEf))]
    public async Task Fetch_skips_rows_locked_by_another_transaction(DbType dbType)
    {
        var dbContainer = GetTestDbContainer(dbType);
        try
        {
            var serviceProvider = await Setup(dbContainer, new AsyncMonolithOptions { BatchSize = 2 });
            var fetcher = serviceProvider.GetRequiredService<IConsumerMessageFetcher>();
            var now = FakeTime.GetUtcNow().ToUnixTimeSeconds();
            using (var seed = serviceProvider.CreateScope())
            {
                var db = seed.ServiceProvider.GetRequiredService<TestDbContext>();
                db.ConsumerMessages.AddRange(Message("a", now - 4, now), Message("b", now - 3, now),
                    Message("c", now - 2, now), Message("d", now - 1, now));
                await db.SaveChangesAsync(Ct);
            }

            using var firstScope = serviceProvider.CreateScope();
            using var secondScope = serviceProvider.CreateScope();
            var first = firstScope.ServiceProvider.GetRequiredService<TestDbContext>();
            var second = secondScope.ServiceProvider.GetRequiredService<TestDbContext>();
            await using var firstTransaction = await first.Database.BeginTransactionAsync(Ct);
            await using var secondTransaction = await second.Database.BeginTransactionAsync(Ct);

            // Two processors fetching at once: the second skips the rows the first has locked.
            var firstBatch = await fetcher.Fetch(first.ConsumerMessages, now, 0, Ct);
            var secondBatch = await fetcher.Fetch(second.ConsumerMessages, now, 0, Ct);

            firstBatch.Select(m => m.Id).ShouldBe(["a", "b"]);
            secondBatch.Select(m => m.Id).ShouldBe(["c", "d"]);

            // Once the first transaction ends, its rows can be fetched again.
            await firstTransaction.RollbackAsync(Ct);
            await secondTransaction.RollbackAsync(Ct);
            using var thirdScope = serviceProvider.CreateScope();
            var third = thirdScope.ServiceProvider.GetRequiredService<TestDbContext>();
            await using var thirdTransaction = await third.Database.BeginTransactionAsync(Ct);
            (await fetcher.Fetch(third.ConsumerMessages, now, 0, Ct)).Select(m => m.Id).ShouldBe(["a", "b"]);
        }
        finally
        {
            await dbContainer.DisposeAsync();
        }
    }
}
