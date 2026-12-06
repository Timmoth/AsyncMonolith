using AsyncMonolith.Consumers;
using AsyncMonolith.Utilities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace AsyncMonolith.Benchmarks;

public sealed class BenchmarkDbContext(DbContextOptions<BenchmarkDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ConfigureAsyncMonolith();
        base.OnModelCreating(modelBuilder);
    }
}

public sealed class BenchmarkMessage : IConsumerPayload
{
    public required int Value { get; init; }
}

/// <summary>Does nothing, so the benchmarks measure AsyncMonolith's own overhead.</summary>
public sealed class BenchmarkConsumer : IConsumer<BenchmarkMessage>
{
    public Task Consume(BenchmarkMessage payload, ConsumeContext context, CancellationToken cancellationToken) =>
        Task.CompletedTask;
}

/// <summary>The databases the benchmarks run against.</summary>
public enum Database
{
    /// <summary>A temporary SQLite file: no row locks, one writer at a time.</summary>
    Sqlite,

    /// <summary>PostgreSQL in a Testcontainers container: row locks with SKIP LOCKED.</summary>
    PostgreSql
}

/// <summary>
///     The real AsyncMonolith services over a real database, without starting the hosted processors, so a
///     benchmark can drive them directly.
/// </summary>
internal sealed class BenchmarkHost : IAsyncDisposable
{
    private readonly PostgreSqlContainer? _postgres;
    private readonly string? _sqlitePath;

    private BenchmarkHost(ServiceProvider services, PostgreSqlContainer? postgres, string? sqlitePath)
    {
        Services = services;
        _postgres = postgres;
        _sqlitePath = sqlitePath;
    }

    public ServiceProvider Services { get; }

    public static IEnumerable<Database> Databases() =>
        Environment.GetEnvironmentVariable("ASYNCMONOLITH_BENCHMARK_POSTGRES") == "1"
            ? [Database.Sqlite, Database.PostgreSql]
            : [Database.Sqlite];

    public static async Task<BenchmarkHost> Start(Database database, Action<AsyncMonolithOptions>? configure = null)
    {
        PostgreSqlContainer? postgres = null;
        string? sqlitePath = null;
        string connectionString;
        if (database == Database.PostgreSql)
        {
            postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await postgres.StartAsync();
            connectionString = postgres.GetConnectionString();
        }
        else
        {
            sqlitePath = Path.Combine(Path.GetTempPath(), $"asyncmonolith-bench-{Guid.NewGuid():N}.db");
            connectionString = $"Data Source={sqlitePath}";
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<BenchmarkDbContext>(options =>
        {
            if (database == Database.PostgreSql)
            {
                options.UseNpgsql(connectionString);
            }
            else
            {
                options.UseSqlite(connectionString);
            }
        });
        services.AddAsyncMonolith<BenchmarkDbContext>(options =>
        {
            options.RegisterTypesFromAssemblyContaining<BenchmarkHost>();
            configure?.Invoke(options);
        });

        var provider = services.BuildServiceProvider();
        using (var scope = provider.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<BenchmarkDbContext>().Database.EnsureCreatedAsync();
        }

        return new BenchmarkHost(provider, postgres, sqlitePath);
    }

    /// <summary>A consumer message processor for rail 0, as the host would create it.</summary>
    internal ConsumerMessageProcessor<BenchmarkDbContext> CreateConsumerProcessor() =>
        ActivatorUtilities.CreateInstance<ConsumerMessageProcessor<BenchmarkDbContext>>(Services);

    /// <summary>Inserts due messages directly, without going through the producer.</summary>
    public async Task Seed(int count)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BenchmarkDbContext>();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        for (var i = 0; i < count; i++)
        {
            var id = Guid.NewGuid().ToString("N");
            db.Set<ConsumerMessage>().Add(new ConsumerMessage
            {
                Id = id,
                CreatedAt = now,
                AvailableAfter = now,
                Attempts = 0,
                ConsumerType = nameof(BenchmarkConsumer),
                PayloadType = nameof(BenchmarkMessage),
                Payload = $$"""{"Value":{{i}}}""",
                DeduplicationKey = id,
                RailId = 0,
                TraceId = null,
                SpanId = null
            });
        }

        await db.SaveChangesAsync();
    }

    public async Task Clear()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BenchmarkDbContext>().Set<ConsumerMessage>()
            .ExecuteDeleteAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        if (_postgres is not null)
        {
            await _postgres.DisposeAsync();
        }

        if (_sqlitePath is not null)
        {
            SqliteConnection.ClearAllPools();
            File.Delete(_sqlitePath);
        }
    }
}
