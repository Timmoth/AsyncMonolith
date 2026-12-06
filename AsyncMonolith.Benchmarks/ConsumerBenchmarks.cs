using AsyncMonolith.Consumers;
using BenchmarkDotNet.Attributes;

namespace AsyncMonolith.Benchmarks;

/// <summary>
///     Draining a backlog with one processor: claiming batches, running a no-op consumer, and completing each
///     message. Reported per operation, which processes <see cref="Backlog" /> messages.
/// </summary>
[MemoryDiagnoser]
public class ConsumerBenchmarks
{
    private BenchmarkHost _host = default!;
    private ConsumerMessageProcessor<BenchmarkDbContext> _processor = default!;

    [ParamsSource(nameof(Databases))] public Database Database { get; set; }

    [Params(5, 50)] public int BatchSize { get; set; }

    [Params(200)] public int Backlog { get; set; }

    public static IEnumerable<Database> Databases() => BenchmarkHost.Databases();

    [GlobalSetup]
    public async Task Setup()
    {
        _host = await BenchmarkHost.Start(Database, o => o.BatchSize = BatchSize);
        _processor = _host.CreateConsumerProcessor();
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        _processor.Dispose();
        await _host.DisposeAsync();
    }

    [IterationSetup]
    public void Seed() => _host.Seed(Backlog).GetAwaiter().GetResult();

    [Benchmark(Description = "Drain backlog")]
    public async Task<int> Drain()
    {
        var consumed = 0;
        int processed;
        while ((processed = await _processor.ProcessBatch(CancellationToken.None)) > 0)
        {
            consumed += processed;
        }

        return consumed;
    }
}
