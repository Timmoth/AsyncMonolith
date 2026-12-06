using AsyncMonolith.Consumers;
using AsyncMonolith.Database;
using AsyncMonolith.Tests.Infra;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>
///     The fetch SQL is chosen from the EF Core provider the DbContext uses.
/// </summary>
public class SqlDialectTests
{
    private sealed class AnyDbContext(DbContextOptions options) : DbContext(options);

    private static SqlDialect DialectOf(Action<DbContextOptionsBuilder> configure)
    {
        var builder = new DbContextOptionsBuilder();
        configure(builder);
        using var db = new AnyDbContext(builder.Options);
        return SqlDialects.For(db);
    }

    [Fact]
    public void Npgsql_uses_PostgreSQL_queries() =>
        DialectOf(o => o.UseNpgsql("Host=localhost")).ShouldBe(SqlDialect.PostgreSql);

    [Fact]
    public void SqlServer_uses_SQL_Server_queries() =>
        DialectOf(o => o.UseSqlServer("Server=localhost")).ShouldBe(SqlDialect.SqlServer);

    [Fact]
    public void Oracles_MySQL_provider_uses_MySQL_queries() =>
        DialectOf(o => o.UseMySQL("Server=localhost")).ShouldBe(SqlDialect.MySql);

    [Fact]
    public void Oracle_uses_Oracle_queries() =>
        DialectOf(o => o.UseOracle("Data Source=localhost")).ShouldBe(SqlDialect.Oracle);

    [Theory]
    [InlineData("23.26.4.0.0", true)]
    [InlineData("23.4.0.24.5", true)]
    [InlineData("26.1.0.0.0", true)]
    [InlineData("21.0.0.0.0", false)]
    [InlineData("19.0.0.0.0", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Oracle_limits_locked_rows_from_23ai(string? serverVersion, bool expected) =>
        OracleFetch.SupportsLockedRowLimit(serverVersion).ShouldBe(expected);

    [Fact]
    public void Oracle_maps_payloads_and_errors_to_NCLOB()
    {
        using var db = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseOracle("Data Source=localhost").Options);

        foreach (var entity in db.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties()
                         .Where(p => p.GetColumnName() is "payload" or "last_error"))
            {
                property.GetColumnType().ShouldBe("NCLOB", $"{entity.GetTableName()}.{property.GetColumnName()}");
            }
        }
    }

    [Fact]
    public void Other_providers_keep_their_default_payload_type()
    {
        using var db = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlServer("Server=localhost").Options);

        db.Model.FindEntityType(typeof(ConsumerMessage))!
            .FindProperty(nameof(ConsumerMessage.Payload))!
            .GetColumnType().ShouldBe("nvarchar(max)");
    }

    [Fact]
    public void SQLite_uses_generic_queries() =>
        DialectOf(o => o.UseSqlite("Data Source=:memory:")).ShouldBe(SqlDialect.Generic);

    [Theory]
    [InlineData("Pomelo.EntityFrameworkCore.MySql", "MySql")]
    [InlineData("Microsoft.EntityFrameworkCore.InMemory", "Generic")]
    [InlineData("Some.Future.Provider", "Generic")]
    [InlineData(null, "Generic")]
    public void Other_providers_are_mapped_by_name(string? provider, string expected) =>
        SqlDialects.ForProvider(provider).ToString().ShouldBe(expected);
}
