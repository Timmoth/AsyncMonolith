using AsyncMonolith.Producers;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace AsyncMonolith.Benchmarks;

/// <summary>Producing messages and saving them, as a request handler would.</summary>
[MemoryDiagnoser]
public class ProducerBenchmarks
{
    private BenchmarkHost _host = default!;

    [ParamsSource(nameof(Databases))] public Database Database { get; set; }

    [Params(1, 100)] public int Messages { get; set; }

    public static IEnumerable<Database> Databases() => BenchmarkHost.Databases();

    [GlobalSetup]
    public async Task Setup() => _host = await BenchmarkHost.Start(Database);

    [GlobalCleanup]
    public async Task Cleanup() => await _host.DisposeAsync();

    [IterationCleanup]
    public void Clear() => _host.Clear().GetAwaiter().GetResult();

    [Benchmark(Description = "Produce + SaveChanges")]
    public async Task Produce()
    {
        using var scope = _host.Services.CreateScope();
        var producer = scope.ServiceProvider.GetRequiredService<IProducerService>();
        for (var i = 0; i < Messages; i++)
        {
            await producer.Produce(new BenchmarkMessage { Value = i });
        }

        await scope.ServiceProvider.GetRequiredService<BenchmarkDbContext>().SaveChangesAsync();
    }

    [Benchmark(Description = "ProduceList + SaveChanges")]
    public async Task ProduceList()
    {
        using var scope = _host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IProducerService>()
            .ProduceList(Enumerable.Range(0, Messages).Select(i => new BenchmarkMessage { Value = i }));
        await scope.ServiceProvider.GetRequiredService<BenchmarkDbContext>().SaveChangesAsync();
    }
}
