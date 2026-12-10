using AsyncMonolith.Consumers;
using AsyncMonolith.Tests.Infra;
using AsyncMonolith.Utilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>
///     The factory that runs one processor per rail, stopped or disposed by the host while it is still starting rails.
/// </summary>
public sealed class ConsumerMessageProcessorFactoryTests : IAsyncDisposable
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(10);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ManualResetEventSlim _secondRailCreating = new();
    private readonly ManualResetEventSlim _releaseSecondRail = new();
    private ServiceProvider _services = default!;
    private int _created;

    /// <summary>A provider whose second processor blocks while being created, until <see cref="_releaseSecondRail" />.</summary>
    private async Task<ServiceProvider> BuildServices()
    {
        await _connection.OpenAsync(Ct);
        var services = new ServiceCollection();
        services.AddDbContext<TestDbContext>(o => o.UseSqlite(_connection));
        services.AddTestServices(DbType.Ef, new AsyncMonolithOptions());
        services.AddSingleton<ConsumerHook>();
        services.AddTransient<ILogger<ConsumerMessageProcessor<TestDbContext>>>(_ =>
        {
            if (Interlocked.Increment(ref _created) == 2)
            {
                _secondRailCreating.Set();
                _releaseSecondRail.Wait(WaitLimit).ShouldBeTrue("the test never released the second rail");
            }

            return NullLogger<ConsumerMessageProcessor<TestDbContext>>.Instance;
        });

        _services = services.BuildServiceProvider();
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreatedAsync(Ct);
        return _services;
    }

    private static void ShouldAllBeStopped(ConsumerMessageProcessorFactory<TestDbContext> factory)
    {
        foreach (var processor in factory.Processors)
        {
            (processor.ExecuteTask?.IsCompleted ?? true).ShouldBeTrue("a rail is still running after the factory stopped");
        }
    }

    [Fact]
    public async Task A_rail_that_starts_after_stopping_has_begun_is_stopped()
    {
        var factory = new ConsumerMessageProcessorFactory<TestDbContext>(await BuildServices(), [0, 1, 2]);

        var starting = Task.Run(() => factory.StartAsync(Ct), Ct);
        _secondRailCreating.Wait(WaitLimit, Ct).ShouldBeTrue();

        await factory.StopAsync(Ct);
        _releaseSecondRail.Set();
        await starting.WaitAsync(WaitLimit, Ct);

        factory.Processors.Count.ShouldBe(1, "no rail should be started once stopping has begun");
        ShouldAllBeStopped(factory);
        factory.Dispose();
    }

    [Fact]
    public async Task Disposing_while_rails_are_starting_leaves_nothing_running()
    {
        var factory = new ConsumerMessageProcessorFactory<TestDbContext>(await BuildServices(), [0, 1, 2]);

        var starting = Task.Run(() => factory.StartAsync(Ct), Ct);
        _secondRailCreating.Wait(WaitLimit, Ct).ShouldBeTrue();
        var started = factory.Processors.Single();

        factory.Dispose();
        _releaseSecondRail.Set();
        await starting.WaitAsync(WaitLimit, Ct);

        factory.Processors.ShouldBeEmpty();
        var running = started.ExecuteTask ?? throw new ShouldAssertException("the first rail never started");
        // Disposing cancels the rail, so it may end canceled: only that it ends matters.
        await Task.WhenAny(running, Task.Delay(WaitLimit, Ct));
        running.IsCompleted.ShouldBeTrue("the started rail kept running after the factory was disposed");
    }

    [Fact]
    public async Task Stopping_while_many_rails_start_never_throws_and_stops_every_rail()
    {
        _releaseSecondRail.Set();
        var services = await BuildServices();

        for (var run = 0; run < 20; run++)
        {
            var factory = new ConsumerMessageProcessorFactory<TestDbContext>(services, Enumerable.Range(0, 50).ToArray());
            var starting = Task.Run(() => factory.StartAsync(Ct), Ct);
            await Task.Yield();

            await Should.NotThrowAsync(() => factory.StopAsync(Ct));
            await starting.WaitAsync(WaitLimit, Ct);

            ShouldAllBeStopped(factory);
            factory.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _releaseSecondRail.Set();
        if (_services is not null)
        {
            await _services.DisposeAsync();
        }

        await _connection.DisposeAsync();
        _secondRailCreating.Dispose();
        _releaseSecondRail.Dispose();
    }
}
