# Migrating to and from MassTransit or Hangfire

AsyncMonolith deliberately does less than a message broker or a job scheduler. That keeps it small, and it also keeps the code you write against it plain: consumers are classes with one method, and producing is a call on a service. So moving an app onto AsyncMonolith, or off it once you need a broker, is mostly mechanical.

This guide maps the concepts and shows the same code each way. It covers the common cases, not every feature of MassTransit or Hangfire.

## Which one fits

| You need | Use |
|---|---|
| Messages written in the same transaction as your data (an outbox), inside one deployable app with one database | AsyncMonolith |
| Messages between separately deployed services, or fan-out to subscribers you don't own | MassTransit (with RabbitMQ, Azure Service Bus, Amazon SQS and so on) |
| Sagas, request/response, routing slips, or very high throughput | MassTransit |
| Fire-and-forget or recurring background jobs with a dashboard, where an outbox isn't needed | Hangfire |
| Recurring jobs that must be created atomically with your data, or retried as messages | AsyncMonolith |

If you outgrow AsyncMonolith, the usual reason is that consumers need to run in another service. You can move consumer by consumer: keep AsyncMonolith for in-process work and add a broker for the messages that cross service boundaries.

## Concepts

| AsyncMonolith | MassTransit | Hangfire |
|---|---|---|
| `IConsumerPayload` class | Message contract (record or class) | The arguments of the job method |
| `IConsumer<TPayload>` | `IConsumer<TMessage>` | A class with a method you enqueue |
| `IProducerService.Produce` | `IPublishEndpoint.Publish` with the EF Core transactional outbox | `IBackgroundJobClient.Enqueue` |
| `Produce(payload, delay)` or `Produce(payload, availableAt)` | Delayed or scheduled publish (`SchedulePublish`, delayed redelivery) | `IBackgroundJobClient.Schedule` |
| `IScheduleService.EnsureSchedule` (cron, by tag) | Quartz/Hangfire scheduler integration, recurring schedules | `RecurringJob.AddOrUpdate` |
| `MaxAttempts`, `[ConsumerAttempts]`, exponential `AttemptDelay` | `UseMessageRetry` / `UseDelayedRedelivery` | `[AutomaticRetry(Attempts = n)]` |
| `poisoned_messages` and `IPoisonedMessageService` | The `_error` queue | Failed jobs in the dashboard |
| `[ConsumerExecutionMode(Sequential)]` | `ConcurrentMessageLimit = 1` on a consumer definition | A dedicated queue with one worker |
| `[ConsumerRailId]` (a separate processor) | A separate receive endpoint | A separate queue |
| Deduplication key | Message id with the inbox (consumer idempotency) | None built in |
| `ConsumeContext` (`MessageId`, `Attempt`, `TraceId` and so on) | `ConsumeContext<T>` | `PerformContext` (with Hangfire.Console) |

Some differences to keep in mind:

- **Delivery.** All three can retry work. Make consumers idempotent whichever you use. See [Delivery guarantees](delivery-guarantees.md) for AsyncMonolith’s retry and recovery rules.
- **Transactions.** AsyncMonolith writes messages through your `DbContext`, so they commit or roll back with your data. MassTransit gets the same guarantee only with its EF Core outbox. Hangfire stores jobs through its own storage connection, so a job can be enqueued even if your transaction rolls back, unless you enqueue after committing.
- **Fan-out.** AsyncMonolith writes one row per consumer when you produce, so every consumer of a payload gets its own copy and retries independently. MassTransit does the same through the broker. Hangfire has no fan-out: one enqueue is one job.

## From MassTransit

A consumer:

```csharp
// MassTransit
public class SendWelcomeEmail(IEmailSender email) : IConsumer<UserRegistered>
{
    public async Task Consume(ConsumeContext<UserRegistered> context)
    {
        await email.SendWelcome(context.Message.UserId, context.CancellationToken);
    }
}

// AsyncMonolith
public class SendWelcomeEmail(IEmailSender email) : IConsumer<UserRegistered>
{
    public async Task Consume(UserRegistered payload, ConsumeContext context, CancellationToken cancellationToken)
    {
        await email.SendWelcome(payload.UserId, cancellationToken);
    }
}
```

The contract becomes a class that implements `IConsumerPayload`. It's serialized with System.Text.Json, so make sure it round-trips (public setters, or a constructor System.Text.Json can use):

```csharp
public class UserRegistered : IConsumerPayload
{
    public required Guid UserId { get; init; }
}
```

Publishing, with the EF Core outbox, becomes producing:

```csharp
// MassTransit
await publishEndpoint.Publish(new UserRegistered { UserId = user.Id }, cancellationToken);
await dbContext.SaveChangesAsync(cancellationToken);

// AsyncMonolith
await producer.Produce(new UserRegistered { UserId = user.Id }, cancellationToken: cancellationToken);
await dbContext.SaveChangesAsync(cancellationToken);
```

Registration:

```csharp
// MassTransit
services.AddMassTransit(x =>
{
    x.AddConsumers(typeof(Program).Assembly);
    x.AddEntityFrameworkOutbox<ApplicationDbContext>(o => { o.UsePostgres(); o.UseBusOutbox(); });
    x.UsingRabbitMq((context, cfg) =>
    {
        cfg.UseMessageRetry(r => r.Exponential(5, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(10)));
        cfg.ConfigureEndpoints(context);
    });
});

// AsyncMonolith
services.AddAsyncMonolith<ApplicationDbContext>(options =>
{
    options.RegisterTypesFromAssemblyContaining<Program>();
    options.MaxAttempts = 5;
    options.AttemptDelay = TimeSpan.FromSeconds(10);
    options.MaxAttemptDelay = TimeSpan.FromMinutes(5);
});
```

Then map AsyncMonolith's tables with `modelBuilder.ConfigureAsyncMonolith()` and add a migration (see the [quick start](../quickstart.md)).

To move without losing messages, deploy the AsyncMonolith consumers alongside the MassTransit ones, switch producers to `IProducerService`, and remove the MassTransit consumers once their queues and outbox are empty.

Things that don't carry over: request/response (`IRequestClient`), sagas and state machines, routing slips, and publishing to other services. Keep MassTransit for those, or model a saga as consumers that produce the next message and keep their state in your own tables.

## From Hangfire

A fire-and-forget job becomes a payload and a consumer:

```csharp
// Hangfire
backgroundJobs.Enqueue<IReportService>(s => s.Generate(reportId, CancellationToken.None));

// AsyncMonolith
public class GenerateReport : IConsumerPayload
{
    public required Guid ReportId { get; init; }
}

public class GenerateReportConsumer(IReportService reports) : IConsumer<GenerateReport>
{
    public Task Consume(GenerateReport payload, ConsumeContext context, CancellationToken cancellationToken) =>
        reports.Generate(payload.ReportId, cancellationToken);
}

await producer.Produce(new GenerateReport { ReportId = reportId });
await dbContext.SaveChangesAsync();
```

A delayed job:

```csharp
// Hangfire
backgroundJobs.Schedule<IReminderService>(s => s.Send(userId), TimeSpan.FromHours(1));

// AsyncMonolith
await producer.Produce(new SendReminder { UserId = userId }, delay: TimeSpan.FromHours(1));
await dbContext.SaveChangesAsync();
```

A recurring job, registered at startup:

```csharp
// Hangfire
RecurringJob.AddOrUpdate<ICleanupService>("cleanup-sessions", s => s.Run(), "0 3 * * *",
    new RecurringJobOptions { TimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/London") });

// AsyncMonolith
await scheduleService.EnsureSchedule(new CleanupExpiredSessions(), "0 3 * * *", "Europe/London",
    tag: "cleanup-sessions");
await dbContext.SaveChangesAsync();
```

Retries:

```csharp
// Hangfire
[AutomaticRetry(Attempts = 3)]
public Task Run() { ... }

// AsyncMonolith
[ConsumerAttempts(3)]
public class CleanupExpiredSessionsConsumer : IConsumer<CleanupExpiredSessions> { ... }
```

Things that work differently:

- **Arguments.** Hangfire serializes the method call. AsyncMonolith serializes a payload class, so move the arguments into one.
- **Cancellation.** Hangfire passes a `CancellationToken` only if your method asks for one (or `IJobCancellationToken`). AsyncMonolith always passes one, cancelled at the consumer's timeout (`[ConsumerTimeout]`, 10 seconds by default, at most an hour). Long jobs need a longer timeout, and should usually go on their own rail with `[ConsumerRailId]` so they don't hold up quicker consumers.
- **Continuations.** Instead of `ContinueJobWith`, produce the next message at the end of the consumer.
- **Batches** (Hangfire Pro) and the dashboard have no equivalent. Use `IQueueStatisticsService`, `IPoisonedMessageService` and the [metrics](opentelemetry.md) to build what you need.

## Moving off AsyncMonolith

Going the other way is the same mapping in reverse:

1. For each `IConsumer<TPayload>`, write a MassTransit consumer (or a Hangfire job method) that does the same work. Its body usually needs no changes beyond `payload` becoming `context.Message`.
2. Replace `IProducerService.Produce` with `IPublishEndpoint.Publish` (use MassTransit's EF Core outbox if you relied on producing in the same transaction), or with `IBackgroundJobClient.Enqueue` once the transaction has committed.
3. Replace `EnsureSchedule` with a recurring job or schedule.
4. Stop producing to AsyncMonolith, then let its processors drain `consumer_messages`. `IQueueStatisticsService.Read()` shows when `Available` and `Waiting` reach zero. Deal with anything left in `poisoned_messages`.
5. Remove `AddAsyncMonolith` and the `ConfigureAsyncMonolith` mapping, and drop the three tables in a migration.
