using Microsoft.EntityFrameworkCore;

namespace AsyncMonolith.Database;

internal static class WorkerClock
{
    internal static async ValueTask<long> Now(DbContext db, TimeProvider clock, bool useDatabase,
        CancellationToken cancellationToken)
    {
        if (!useDatabase)
        {
            return clock.GetUtcNow().ToUnixTimeSeconds();
        }

        // Fixed statements only. Materialize directly to avoid provider-specific subquery aliases.
        var sql = SqlDialects.For(db) switch
        {
            SqlDialect.PostgreSql => "SELECT floor(extract(epoch FROM clock_timestamp()))::bigint",
            SqlDialect.SqlServer => "SELECT DATEDIFF_BIG(second, '19700101', SYSUTCDATETIME())",
            SqlDialect.MySql => "SELECT CAST(UNIX_TIMESTAMP() AS SIGNED)",
            // DATE has whole-second precision. Round away the error from converting fractional days back to seconds.
            SqlDialect.Oracle => "SELECT ROUND((CAST(SYS_EXTRACT_UTC(SYSTIMESTAMP) AS DATE) - DATE '1970-01-01') * 86400) FROM dual",
            _ when db.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite" => "SELECT unixepoch()",
            _ => throw new NotSupportedException($"UseDatabaseClock is unsupported for {db.Database.ProviderName}.")
        };
        return (await db.Database.SqlQueryRaw<long>(sql).ToListAsync(cancellationToken)).Single();
    }
}
