Make sure to check this table before updating the nuget package in your solution, you may be required to add an `dotnet ef migration`.

| Version | Description                                | Migration Required |
|---------|--------------------------------------------|--------------------|
| 11.4.0  | .NET 11, optional database clock, worker reliability and allocation improvements | No |
| 11.3.0  | Fix intermittent shutdown exception (see below) | No |
| 11.2.0  | Error redaction, abandoned consumer limit, safe rail changes (see below) | No |
| 11.1.0  | Oracle support, safer shutdown and multi-instance fixes (see below) | No |
| 11.0.0  | One package, multi-instance-safe processing, new consumer and options APIs (see below) | Yes |
| 8.0.6   | Added ConsumerAttempts override attribute  | No                 |
| 8.0.5   | Bundle debug symbols with nuget package    | No                 |
| 8.0.4   | Bundle XML docs with nuget package         | No                 |
| 8.0.3   | Optimised Sql                              | No                 |
| 8.0.2   | Added distributed trace_id and span_id     | No                 |
| 8.0.1   | Added OpenTelemetry support                | Yes                |
| 8.0.0   | Use Producer & Schedule service interfaces | No                 |
| 1.0.9   | Initial                                    | Yes                |

***If you're not using EF migrations, see [Managing the schema without EF migrations](guides/schema-without-migrations.md), which includes the SQL to upgrade to 11.0.0.***


## 11.4.0

AsyncMonolith and AsyncMonolith.TestHelpers now ship .NET 11 and .NET 10 assets. The repository builds with the .NET 11 SDK. EF Core and the database providers stay on version 10 to retain support for MySQL and MariaDB through `MySql.EntityFrameworkCore`. No database migration is required.

- Set `UseDatabaseClock` to use database UTC for worker leases, retry deadlines and recurring schedules. See [Shared worker clock](warnings.md#shared-worker-clock) before enabling this across instances.
- Consumers that block before their first await now time out under the same supervision as asynchronous consumers. Timeout and cancellation traces respect error redaction.
- Updating an existing schedule works with no-tracking contexts. Repeated calls to `EnsureSchedule` in one unit of work reuse the pending row.
- Consumer processors share the same claim and lease-guarded persistence code. Batch processing allocates fewer temporary lists. Recovery tests cover stale claims, restart and poison insert rollback.
- See [Delivery guarantees](guides/delivery-guarantees.md) for ordering, acknowledgement and idempotent replay.

## 11.3.0

A fix for an intermittent exception when a host stops. No API changes and no migration.

**Changes**
- **Stopping a host no longer throws "Collection was modified".** Since 11.2.0, stopping or disposing the host while the consumer processors were still starting could fail with an `InvalidOperationException` (seen in test suites that start and stop many `WebApplicationFactory` hosts). The list of rail processors is now locked, stopping works on a snapshot, and a rail that finishes starting after stopping has begun is stopped too, so it no longer keeps running after shutdown. Rails still stop concurrently. ([#71](https://github.com/Timmoth/AsyncMonolith/issues/71))

## 11.2.0

Fixes and safeguards from a reliability and security review. Two new options, no breaking changes and no migration.

**Changes**
- **Changing a consumer's rail is safe.** A message's rail is stored when it is produced, so moving a consumer with `[ConsumerRailId]` used to strand its pending messages on a rail that might have no processor. They are now moved to the consumer's current rail when the app starts, and hourly after that. Messages for consumers the app doesn't know, on rails it doesn't serve, are logged as a warning but not moved, because another instance may still run them during a rolling deploy. `Retry`/`RetryAll` of a poisoned message also use the consumer's current rail.
- **New `MaxAbandonedConsumersPerRail` option.** It caps how many consumers that ignored their cancellation token may still be running on a rail. While a rail is at the limit, it claims no new messages, and it logs when it pauses and resumes. Null (the default) allows twice `BatchSize`.
- **Shutdown waits for every abandoned run.** A message that was claimed again after its lease ran out, and abandoned a second time, could drop out of tracking, so shutdown stopped waiting for a consumer that was still running.
- **New `DescribeError` option** to control what a failure stores in `last_error` and adds to its trace (span status and `exception.message`). Exception messages can contain personal data or secrets, and poisoned messages are kept until deleted. Return a redacted description, the type alone, or null to store none. If the hook throws, only the exception type is stored. By default nothing changes: `"{type}: {message}"`.
- **`IQueueStatisticsService.Read` uses one query** for `Available`, `Waiting` and `OldestAvailableAgeSeconds`: one scan of `consumer_messages` instead of three, and figures from the same snapshot. It still reads every row, so cache it behind frequently probed health checks.
- **Pomelo is no longer listed as supported.** It has no EF Core 10 release, so it can't be used with AsyncMonolith 11. The provider is still recognised, and gets MySQL row locking once it supports EF Core 10.
- **New log events:** 12 (messages moved to their rail), 13 (messages on a rail nothing serves), 14 and 15 (a rail paused or resumed for abandoned consumers).

**Repository**
- Packages restore only from nuget.org, with package source mapping and NuGet audit of transitive packages.
- CI runs the database integration tests on every push to `main`, nightly, and on pull requests that change the library (or that have the `run-integration` label).
- The example app applies its migrations instead of recreating its database on every start, shows its message browser only in Development, and no longer fails with a 500 on those pages.

## 11.1.0

Adds Oracle support and fixes found running several instances against real databases. No API changes and no migration for EF Core users.

**Schema.** If you manage the MySQL or MariaDB schema by hand from the 11.0.0 scripts, widen `payload` and `last_error` from `TEXT` (capped at 64 KB) to `LONGTEXT`; see [Managing the schema without EF migrations](guides/schema-without-migrations.md). EF migrations already use `LONGTEXT`.

**Changes**
- Oracle (`Oracle.EntityFrameworkCore`) is supported, with row locking, an Oracle schema script and integration tests. Payloads and errors map to `NCLOB`.
- Consumer messages are fetched in the order they became due (`available_after`, then id), following the index. On MySQL, MariaDB and SQL Server a fetch now locks only its batch, so several instances share the work instead of one blocking the others.
- Graceful shutdown waits for running consumers, and releases in-flight and not-yet-started messages without counting an attempt, so a deploy no longer poisons healthy messages.
- A consumer abandoned after its timeout keeps its DI scope and lease until it actually stops, and only then is it retried. The new `async_monolith.consumers.abandoned` up-down counter shows how many are still running.
- Sequential messages' leases are renewed before they start.
- A message that used every attempt without an outcome (for example after a crash) is poisoned instead of being claimed forever. A malformed stored trace id no longer fails the message.
- `EnsureSchedule` gives a new schedule an id derived from its tag, so instances starting together create it once rather than once each. The losers' `SaveChanges` throws a `DbUpdateException` that can be ignored.
- Poisoned message `Retry`/`RetryAll` skip messages superseded by a pending one with the same deduplication key, and `RetryAll` works in batches of 500.
- A lost lease is logged as a warning. Keep instances' clocks in sync.
- Invalid `[ConsumerTimeout]`, `[ConsumerAttempts]` and `[ConsumerRailId]` values fail at startup.
- The SQL schema scripts no longer include the example app's `submitted_values` table.

## 11.0.0

AsyncMonolith is now a single package. From 11.0.0 the major version follows [Semantic Versioning](https://semver.org) (it changes for breaking changes) rather than the .NET version. It is tested against PostgreSQL, SQL Server, MySQL 8.4 (with Oracle's `MySql.EntityFrameworkCore`), MariaDB 11.8 and SQLite.

**Upgrading from 8.x or 10.x**

1. Replace `AsyncMonolith.Ef`, `.PostgreSql`, `.MsSql`, `.MySql` or `.MariaDb` with the `AsyncMonolith` package, and add your EF Core provider if your app doesn't reference it already.
2. Replace `services.Add{Database}AsyncMonolith<TDbContext>(settings => ...)` with `services.AddAsyncMonolith<TDbContext>(options => ...)`, converting times to `TimeSpan`s (see the options changes below).
3. Make consumers implement `IConsumer<TPayload>` and add the `ConsumeContext context` parameter to `Consume`.
4. Call `modelBuilder.ConfigureAsyncMonolith()` in `OnModelCreating`, then add and apply a migration (see below).
5. On PostgreSQL, SQL Server, MySQL or MariaDB, make sure every `Produce` is followed by `SaveChangesAsync`: messages are no longer written without it.

**Migration required.** Add a migration (`dotnet ef migrations add AsyncMonolith_11_0_0`). It adds a nullable `last_error` column to `consumer_messages` and `poisoned_messages`. It also adds indexes for finding due messages (`rail_id, available_after`), due schedules (`available_after`), schedules by tag, and poisoned messages by age, which keep processing fast as the tables grow. If you manage the schema by hand, see the [SQL schemas](https://github.com/Timmoth/AsyncMonolith/tree/main/Schemas). They also now include `rail_id`, and their `trace_id` and `span_id` columns are nullable.

**Changes**
- Metrics on the `async_monolith` meter, and optional `PoisonedMessageRetention`.
- A schedule that can't be evaluated, or whose payload has no consumers, no longer stops the others. A consumer that ignores cancellation is abandoned two seconds after its timeout. Processors back off while the database is unavailable.
- Cron expressions can have 5 fields (minute precision) as well as 6 (seconds first).
- `AsyncMonolithOptions.SerializerOptions` sets the `JsonSerializerOptions` for payloads. The default is unchanged.
- Tables can live in their own schema or have a prefix: `modelBuilder.ConfigureAsyncMonolith(o => { o.Schema = "jobs"; o.TablePrefix = "jobs_"; })`. The row-locking SQL follows the mapping.
- Every database now produces messages the same way: they are added to your `DbContext` and written on `SaveChanges`, in your transaction. The PostgreSQL, SQL Server, MySQL and MariaDB packages used to write immediately. A repeated deduplication key skips consumers that already have a pending message with it, on every database.
- Several app instances can safely share the tables with any database. Claims and schedule occurrences use conditional updates, so a message is processed by one processor at a time and a schedule fires once per occurrence.
- Fetch order is deterministic (oldest first, then by id). See [Ordering](https://timmoth.github.io/AsyncMonolith/guides/consuming-messages/#ordering) for what is and isn't guaranteed.
- Consumers can write to the database on SQLite. Messages are claimed and leased in a short transaction, consumers run outside it, and each message is completed in its own short write. If the app stops mid-message, the message is retried once its consumer timeout plus 30 seconds has passed.
- Retries back off exponentially from `AttemptDelay` up to the new `MaxAttemptDelay` option (default 5 minutes).
- The last error is stored on retried and poisoned messages.
- `IPoisonedMessageService` counts, lists, retries and deletes poisoned messages.
- `IScheduleService.EnsureSchedule` creates or updates a schedule by tag, so it can run at every startup.
- `IQueueStatisticsService` reports queue depth and the age of the oldest due message, for health checks.
- `[ConsumerPayloadName]` and `[ConsumerName]` give payloads and consumers stable stored names. Name clashes now fail at startup instead of silently mixing messages.
- `AddAsyncMonolithConsumers` lets modules register their own consumers alongside the host's `AddAsyncMonolith` call.

**Breaking changes**
- **One package.** `AsyncMonolith.Ef`, `.PostgreSql`, `.MsSql`, `.MySql` and `.MariaDb` are replaced by `AsyncMonolith` alone, and `AddEfAsyncMonolith`/`AddPostgreSqlAsyncMonolith`/... by `AddAsyncMonolith<TDbContext>()`. The queries are chosen from your DbContext's EF Core provider, and AsyncMonolith no longer references any database driver: bring your own provider (for MySQL, `MySql.EntityFrameworkCore`; Pomelo works once it supports EF Core 10).
- `ConfigureAsyncMonolith()` now maps all three tables (previously only an index), so DbSet properties for them are optional. It takes an optional schema and table prefix. The `[Table]` attributes on the entities are removed; call `ConfigureAsyncMonolith()` in `OnModelCreating` if you weren't already.
- `IPoisonedMessageService.List` returns `PoisonedMessageInfo` records with `DateTimeOffset` times instead of `PoisonedMessage` entities.
- Implementation types are now internal: `ConsumerRegistry`, the processors and processor factory, the fetchers and their interfaces, `ScheduleService`, `PoisonedMessageService`, `QueueStatisticsService`, `AsyncMonolithIdGenerator`, `AsyncMonolithInstrumentation.ActivitySource` (the source name constants stay public), and `ScheduledMessage.GetNextOccurrence`/`UpdateSchedule`/`UpdatePayload`. Use the service interfaces instead. `FakeProducerService` is created by `AddFakeAsyncMonolithBaseServices`.
- `IProducerService.Produce` takes a `TimeSpan? delay` or a `DateTimeOffset availableAt` instead of a Unix-seconds `long availableAfter`, and `insertId` is renamed `deduplicationKey` (still stored in `insert_id`). `ProduceList` takes an `IEnumerable<T>`. `Produce(ScheduledMessage)` is no longer on the interface.
- Renamed: `ChronExpression`/`ChronTimezone` → `CronExpression`/`CronTimeZone` (columns unchanged), `InsertId` → `DeduplicationKey` (column unchanged), `ConsumerInstanceExecutionMode` → `ConsumerExecutionMode`, and `IScheduleService` parameters to `cronExpression`/`timeZone`. No migration is needed for these.
- `AsyncMonolithSettings` is now `AsyncMonolithOptions`, configured through the standard options pattern and validated when the host starts (an `OptionsValidationException` instead of an `ArgumentException` at registration). Times are `TimeSpan`s, and some names changed: `ProcessorBatchSize` → `BatchSize`, `ProcessorMaxDelay` (ms) → `IdlePollInterval`, `ProcessorMinDelay` (ms) → `BusyPollInterval`. `AsyncMonolithSettings.Default` is gone; use `new AsyncMonolithOptions()`.
- `AddAsyncMonolith` returns an `AsyncMonolithBuilder` (for `.BindConfiguration(...)` and `.AddConsumers(...)`) instead of `IServiceCollection`, and the obsolete overloads taking an `Assembly` are removed. The TestHelpers setup methods take `Action<AsyncMonolithOptions>`.
- `[ConsumerTimeout]`'s `Duration` property is now `Seconds`.
- Consumers implement `IConsumer<TPayload>` and receive a `ConsumeContext`; `BaseConsumer<T>` is removed.
- PostgreSQL, SQL Server, MySQL and MariaDB users: messages are no longer written until you call `SaveChanges`. If you produced messages without saving, call `SaveChangesAsync`.
- `AddAsyncMonolith` no longer registers `DbContext` as an alias for your context, and throws if called twice (modules use `AddAsyncMonolithConsumers`). Its services use `TryAdd`, so services you register first win.
- Removed public types: the per-database producer services and the unused `ScheduledMessageProcessorFactory`. Resolve `IProducerService` instead.
- `AsyncMonolith.TestHelpers` uses xunit v3, and `ConsumerTestBase.InitializeAsync`/`DisposeAsync` return `ValueTask`.
- `IScheduleService` has a new member (`EnsureSchedule`), so custom implementations must add it.
- Errors that were thrown as `System.Exception` are now `InvalidOperationException`.
- `TestConsumerMessageProcessor.ProcessNext<TDbContext, TConsumer>` now finds the consumer's message. It previously always returned null.
