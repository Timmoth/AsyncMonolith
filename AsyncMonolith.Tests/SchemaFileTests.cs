using System.Text.RegularExpressions;
using AsyncMonolith.Tests.Infra;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Shouldly;

namespace AsyncMonolith.Tests;

/// <summary>
///     The hand-written SQL schemas in /Schemas must match the EF model, for hosts that don't use migrations.
/// </summary>
public partial class SchemaFileTests
{
    public static TheoryData<string> SchemaFiles => new()
    {
        "asyncmonolith_postgresql.sql",
        "asyncmonolith_mssql.sql",
        "asyncmonolith_mysql.sql",
        "asyncmonolith_mariadb.sql",
        "asyncmonolith_oracle.sql"
    };

    private static string SchemaPath(string file)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !Directory.Exists(Path.Combine(directory.FullName, "Schemas")))
        {
            directory = directory.Parent;
        }

        directory.ShouldNotBeNull("the repository's Schemas folder should be above the test output");
        return Path.Combine(directory.FullName, "Schemas", file);
    }

    [GeneratedRegex(@"CREATE TABLE\s+""?(\w+)""?\s*\((.*?)\n\);", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex CreateTable();

    // A column definition: a name followed by a type, such as VARCHAR(255) or NVARCHAR(MAX). Constraint lines are
    // skipped.
    [GeneratedRegex(@"^\s*(?!CONSTRAINT\b|PRIMARY\b|UNIQUE\b|KEY\b)""?(\w+)""?\s+(\w+(?:\s*\([^)]*\))?)",
        RegexOptions.IgnoreCase)]
    private static partial Regex Column();

    private sealed record SchemaColumn(string Type, bool Nullable);

    /// <summary>Table name to (column name to column). Columns are nullable unless declared NOT NULL.</summary>
    private static Dictionary<string, Dictionary<string, SchemaColumn>> ParseTables(string sql) =>
        CreateTable().Matches(sql).ToDictionary(
            table => table.Groups[1].Value,
            table => table.Groups[2].Value.Split('\n')
                .Select(line => (Line: line, Match: Column().Match(line)))
                .Where(c => c.Match.Success)
                .ToDictionary(
                    c => c.Match.Groups[1].Value,
                    c => new SchemaColumn(c.Match.Groups[2].Value,
                        !c.Line.Contains("NOT NULL", StringComparison.OrdinalIgnoreCase))));

    /// <summary>A model built with the EF provider each schema file is written for, without connecting.</summary>
    private static TestDbContext ProviderContext(string file)
    {
        var builder = new DbContextOptionsBuilder<TestDbContext>();
        return new TestDbContext(file switch
        {
            "asyncmonolith_postgresql.sql" => builder.UseNpgsql("Host=unused").Options,
            "asyncmonolith_mssql.sql" => builder.UseSqlServer("Server=unused").Options,
            "asyncmonolith_oracle.sql" => builder.UseOracle("Data Source=unused").Options,
            _ => builder.UseMySQL("Server=unused").Options
        });
    }

    /// <summary>The type each file must use for columns that hold unbounded text (payloads and errors).</summary>
    private static string UnboundedTextType(string file) => file switch
    {
        "asyncmonolith_postgresql.sql" => "text",
        "asyncmonolith_mssql.sql" => "NVARCHAR(MAX)",
        // Oracle's unbounded strings default to NVARCHAR2(2000).
        "asyncmonolith_oracle.sql" => "NCLOB",
        // TEXT holds at most 64 KB on MySQL and MariaDB: larger payloads fail, or are silently truncated.
        _ => "LONGTEXT"
    };

    /// <summary>Columns whose content has no natural size limit.</summary>
    private static readonly string[] UnboundedColumns = ["payload", "last_error"];

    private static string NormalizeInteger(string type) => type.ToUpperInvariant() switch
    {
        "INTEGER" => "INT",
        var other => other
    };

    [Theory]
    [MemberData(nameof(SchemaFiles))]
    public async Task Schema_file_has_every_model_column_with_matching_nullability(string file)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await using var db = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(connection).Options);
        var tables = ParseTables(await File.ReadAllTextAsync(SchemaPath(file), TestContext.Current.CancellationToken));

        foreach (var entity in db.Model.GetEntityTypes())
        {
            var table = entity.GetTableName()!;
            tables.ShouldContainKey(table, $"{file} should create {table}");

            foreach (var property in entity.GetProperties())
            {
                var column = property.GetColumnName();
                tables[table].ShouldContainKey(column, $"{file} should have {table}.{column}");
                tables[table][column].Nullable.ShouldBe(property.IsNullable,
                    $"{file}: {table}.{column} nullability should match the model");
            }
        }
    }

    [Theory]
    [MemberData(nameof(SchemaFiles))]
    public async Task Schema_file_creates_only_AsyncMonolith_tables(string file)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await using var db = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(connection).Options);
        var modelTables = db.Model.GetEntityTypes().Select(e => e.GetTableName()).ToHashSet();
        var tables = ParseTables(await File.ReadAllTextAsync(SchemaPath(file), TestContext.Current.CancellationToken));

        tables.Keys.Where(t => !modelTables.Contains(t)).ShouldBeEmpty($"{file} should create only AsyncMonolith's tables");
    }

    [Theory]
    [MemberData(nameof(SchemaFiles))]
    public async Task Schema_file_column_types_hold_what_the_provider_would_store(string file)
    {
        await using var db = ProviderContext(file);
        var tables = ParseTables(await File.ReadAllTextAsync(SchemaPath(file), TestContext.Current.CancellationToken));

        foreach (var entity in db.Model.GetEntityTypes())
        {
            var table = entity.GetTableName()!;
            foreach (var property in entity.GetProperties())
            {
                var column = property.GetColumnName();
                var declared = tables[table][column].Type;

                if (UnboundedColumns.Contains(column))
                {
                    declared.Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant()
                        .ShouldBe(UnboundedTextType(file).ToUpperInvariant(),
                            $"{file}: {table}.{column} must hold text of any size");
                }
                else if (property.ClrType != typeof(string))
                {
                    NormalizeInteger(declared).ShouldBe(NormalizeInteger(property.GetColumnType()),
                        $"{file}: {table}.{column} type should match what the EF provider generates");
                }
                else if (file is "asyncmonolith_mysql.sql" or "asyncmonolith_mariadb.sql")
                {
                    declared.ToUpperInvariant().ShouldNotBe("TEXT",
                        $"{file}: {table}.{column} must not be TEXT, which holds at most 64 KB");
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(SchemaFiles))]
    public async Task Schema_file_creates_every_model_index(string file)
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await using var db = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>().UseSqlite(connection).Options);
        var sql = await File.ReadAllTextAsync(SchemaPath(file), TestContext.Current.CancellationToken);

        foreach (var index in db.Model.GetEntityTypes().SelectMany(e => e.GetIndexes()))
        {
            var columns = string.Join(", ", index.Properties.Select(p => p.GetColumnName()));
            var table = index.DeclaringEntityType.GetTableName();
            sql.ShouldContain($"{index.GetDatabaseName()}", customMessage: $"{file} should create {index.GetDatabaseName()}");
            // Oracle's script quotes every identifier.
            sql.Replace("\"", "", StringComparison.Ordinal).ShouldContain($"ON {table} ({columns})",
                customMessage: $"{file} should index {table} ({columns})");
        }
    }
}
