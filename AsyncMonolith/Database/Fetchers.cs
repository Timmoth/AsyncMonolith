using System.Data;
using System.Globalization;
using AsyncMonolith.Consumers;
using AsyncMonolith.Scheduling;
using AsyncMonolith.Utilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Options;

namespace AsyncMonolith.Database;

/// <summary>
///     Fetches due consumer messages on a rail. On PostgreSQL, SQL Server, MySQL, MariaDB and Oracle the rows are
///     locked and rows locked by other processors are skipped; other providers use LINQ without locks. Values are
///     passed as EF parameters, so no database driver is referenced.
/// </summary>
internal sealed class ConsumerMessageFetcher(IOptions<AsyncMonolithOptions> options) : IConsumerMessageFetcher
{
    private const string PostgreSql =
        "SELECT * FROM {table} WHERE available_after <= {0} AND rail_id = {1} ORDER BY available_after, id LIMIT {2} FOR UPDATE SKIP LOCKED";

    private const string SqlServer =
        "SELECT TOP ({2}) * FROM {table} WITH (ROWLOCK, UPDLOCK, READPAST) WHERE available_after <= {0} AND rail_id = {1} ORDER BY available_after, id";

    private const string MySql =
        "SELECT * FROM {table} WHERE available_after <= {0} AND rail_id = {1} ORDER BY available_after, id LIMIT {2} FOR UPDATE SKIP LOCKED";

    // Oracle uppercases unquoted identifiers, and EF creates the columns quoted and lower case.
    private const string Oracle =
        "SELECT * FROM {table} WHERE \"available_after\" <= {0} AND \"rail_id\" = {1} ORDER BY \"available_after\", \"id\"";

    public Task<List<ConsumerMessage>> Fetch(DbSet<ConsumerMessage> consumerSet, long currentTime, int railId,
        CancellationToken cancellationToken = default)
    {
        var batchSize = options.Value.BatchSize;
        var dialect = SqlDialects.For(consumerSet.GetService<ICurrentDbContext>().Context);
        if (dialect == SqlDialect.Oracle)
        {
            return OracleFetch.LockFirstRows(consumerSet, Oracle, [currentTime, railId], batchSize, cancellationToken);
        }

        var sql = dialect switch
        {
            SqlDialect.PostgreSql => PostgreSql,
            SqlDialect.SqlServer => SqlServer,
            SqlDialect.MySql => MySql,
            _ => null
        };

        if (sql is null)
        {
            return consumerSet
                .Where(m => m.AvailableAfter <= currentTime && m.RailId == railId)
                .OrderBy(m => m.AvailableAfter).ThenBy(m => m.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken);
        }

        return consumerSet
            .FromSqlRaw(sql.Replace("{table}", AsyncMonolithTables.Name(consumerSet), StringComparison.Ordinal),
                currentTime, railId, batchSize)
            .ToListAsync(cancellationToken);
    }
}

/// <summary>Fetches due schedules, locking rows where the database supports it, like <see cref="ConsumerMessageFetcher" />.</summary>
internal sealed class ScheduledMessageFetcher(IOptions<AsyncMonolithOptions> options) : IScheduledMessageFetcher
{
    private const string PostgreSql =
        "SELECT * FROM {table} WHERE available_after <= {0} ORDER BY available_after, id LIMIT {1} FOR UPDATE SKIP LOCKED";

    private const string SqlServer =
        "SELECT TOP ({1}) * FROM {table} WITH (ROWLOCK, UPDLOCK, READPAST) WHERE available_after <= {0} ORDER BY available_after, id";

    private const string MySql =
        "SELECT * FROM {table} WHERE available_after <= {0} ORDER BY available_after, id LIMIT {1} FOR UPDATE SKIP LOCKED";

    private const string Oracle =
        "SELECT * FROM {table} WHERE \"available_after\" <= {0} ORDER BY \"available_after\", \"id\"";

    public Task<List<ScheduledMessage>> Fetch(DbSet<ScheduledMessage> scheduledMessageSet, long currentTime,
        CancellationToken cancellationToken = default)
    {
        var batchSize = options.Value.BatchSize;
        var dialect = SqlDialects.For(scheduledMessageSet.GetService<ICurrentDbContext>().Context);
        if (dialect == SqlDialect.Oracle)
        {
            return OracleFetch.LockFirstRows(scheduledMessageSet, Oracle, [currentTime], batchSize, cancellationToken);
        }

        var sql = dialect switch
        {
            SqlDialect.PostgreSql => PostgreSql,
            SqlDialect.SqlServer => SqlServer,
            SqlDialect.MySql => MySql,
            _ => null
        };

        if (sql is null)
        {
            return scheduledMessageSet
                .Where(m => m.AvailableAfter <= currentTime)
                .OrderBy(m => m.AvailableAfter).ThenBy(m => m.Id)
                .Take(batchSize)
                .ToListAsync(cancellationToken);
        }

        return scheduledMessageSet
            .FromSqlRaw(sql.Replace("{table}", AsyncMonolithTables.Name(scheduledMessageSet), StringComparison.Ordinal),
                currentTime, batchSize)
            .ToListAsync(cancellationToken);
    }
}

/// <summary>
///     Oracle 23ai and later accept a row limit with FOR UPDATE SKIP LOCKED, and then lock exactly the batch. Earlier
///     versions reject it (ORA-02014), so there the query has no limit and only the first rows are read. Oracle locks
///     rows as they are fetched, but the driver fetches ahead, so on those versions a claim can lock more of the
///     backlog than its batch until it commits: processors stay correct, but claim one after another rather than
///     side by side.
/// </summary>
internal static class OracleFetch
{
    public static async Task<List<T>> LockFirstRows<T>(DbSet<T> set, string sql, object[] parameters, int count,
        CancellationToken cancellationToken) where T : class
    {
        var context = set.GetService<ICurrentDbContext>().Context;
        var query = sql.Replace("{table}", AsyncMonolithTables.Name(set), StringComparison.Ordinal);
        if (await SupportsLockedRowLimit(context, cancellationToken))
        {
            // The batch size is the last parameter.
            var limited = query + " FETCH FIRST {" + parameters.Length.ToString(CultureInfo.InvariantCulture) +
                          "} ROWS ONLY FOR UPDATE SKIP LOCKED";
            return await set.FromSqlRaw(limited, [.. parameters, count]).ToListAsync(cancellationToken);
        }

        var unlimited = query + " FOR UPDATE SKIP LOCKED";
        var rows = new List<T>(count);
        await foreach (var row in set.FromSqlRaw(unlimited, parameters).AsAsyncEnumerable()
                           .WithCancellation(cancellationToken))
        {
            rows.Add(row);
            if (rows.Count == count)
            {
                break;
            }
        }

        return rows;
    }

    private static async Task<bool> SupportsLockedRowLimit(DbContext context, CancellationToken cancellationToken)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State == ConnectionState.Open)
        {
            return SupportsLockedRowLimit(connection.ServerVersion);
        }

        await context.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            return SupportsLockedRowLimit(connection.ServerVersion);
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    /// <summary>True for Oracle 23 and later, from a server version such as "23.26.4.0.0" or "19.0.0.0.0".</summary>
    internal static bool SupportsLockedRowLimit(string? serverVersion)
    {
        var major = serverVersion?.Split('.')[0];
        return int.TryParse(major, NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version >= 23;
    }
}
