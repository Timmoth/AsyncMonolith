# Benchmarks

`AsyncMonolith.Benchmarks` uses [BenchmarkDotNet](https://benchmarkdotnet.org) to measure AsyncMonolith's own overhead, so a performance change can be shown to help (and not to hurt something else). The consumers do nothing, so the numbers are the cost of producing, claiming, completing and the database round trips.

| Benchmark | Measures | Parameters |
|---|---|---|
| `ProducerBenchmarks` | `Produce` in a loop, and `ProduceList`, then `SaveChanges`, as a request handler would | `Messages`: 1, 100 |
| `ConsumerBenchmarks` | One processor draining a backlog: claiming batches, running a no-op consumer and completing each message | `BatchSize`: 5, 50; `Backlog`: 200 |

Each runs against a temporary SQLite file. Set `ASYNCMONOLITH_BENCHMARK_POSTGRES=1` to also run against PostgreSQL in a Testcontainers container (needs Docker), which shows the row-locking path.

## Running

```bash
dotnet run -c Release --project AsyncMonolith.Benchmarks -- --inProcess --filter '*'
```

Keep `--inProcess` with BenchmarkDotNet 0.15.8 on .NET 11. Its out-of-process runner cannot identify that runtime. Run one class with `--filter '*ConsumerBenchmarks*'`, or check everything works quickly with `--job Dry`. Results are written to `BenchmarkDotNet.Artifacts`.

## Comparing a change

1. Run the benchmarks on `main` and keep the results (`BenchmarkDotNet.Artifacts/results/*.md`).
2. Run them on your branch on the same machine, with nothing else heavy running.
3. Put both tables in the pull request.

Absolute numbers depend on the machine and database, so compare runs from the same machine only. Database round trips dominate; the database's own settings (fsync, connection pooling) matter more than small code changes.
