using BenchmarkDotNet.Running;

namespace AsyncMonolith.Benchmarks;

public static class Program
{
    // dotnet run -c Release --project AsyncMonolith.Benchmarks -- --inProcess --filter '*'
    // Set ASYNCMONOLITH_BENCHMARK_POSTGRES=1 to also run against PostgreSQL (needs Docker).
    public static void Main(string[] args) => BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
}
