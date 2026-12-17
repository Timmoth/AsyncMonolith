using Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);

var postgres = builder.AddPostgres("postgres");
var postgresdb = postgres.AddDatabase("postgresdb");

builder.AddDotnetProject("example-api", "../Example.Api/Example.Api.csproj")
    .WaitFor(postgresdb)
    .WithReference(postgresdb);

builder.Build().Run();
