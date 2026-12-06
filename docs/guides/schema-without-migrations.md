# Managing the schema without EF migrations

If your app is database-first, or another tool (Flyway, DbUp, SSDT, Liquibase, hand-written scripts) owns your schema, you can create AsyncMonolith's tables yourself instead of with `dotnet ef migrations`. You still call `modelBuilder.ConfigureAsyncMonolith()` in `OnModelCreating`: that maps the tables, it doesn't create them.

## Creating the tables

The [Schemas](https://github.com/Timmoth/AsyncMonolith/tree/main/Schemas) folder has a script per database. Each one creates the three tables and their indexes, in a transaction:

| Database | Script |
|---|---|
| PostgreSQL | `asyncmonolith_postgresql.sql` |
| SQL Server | `asyncmonolith_mssql.sql` |
| MySQL | `asyncmonolith_mysql.sql` |
| MariaDB | `asyncmonolith_mariadb.sql` |

Add the script to your migration tool as one migration, as it is.

| Table | Holds |
|---|---|
| `consumer_messages` | Messages waiting to be consumed, one row per consumer |
| `poisoned_messages` | Messages that failed every attempt |
| `scheduled_messages` | Schedules that produce messages on a cron expression |

The indexes matter: processors look for due messages by `(rail_id, available_after)` on every poll, and the unique index on `(insert_id, consumer_type)` is what makes deduplication keys work. Don't drop them.

### A schema or table prefix

If you map the tables with a schema or a prefix:

```csharp
modelBuilder.ConfigureAsyncMonolith(o =>
{
    o.Schema = "jobs";
    o.TablePrefix = "jobs_";
});
```

then edit the table names in the script to match (`jobs.jobs_consumer_messages`, and so on). Index names don't need to change.

### Generating the script from your model

To get DDL that exactly matches your mapping and EF provider, generate it rather than editing a script:

```csharp
// For example in a small console app or a test that builds your DbContext
var sql = dbContext.Database.GenerateCreateScript();
```

`GenerateCreateScript` includes your own tables too, so copy out the `CREATE TABLE` and `CREATE INDEX` statements for `consumer_messages`, `poisoned_messages` and `scheduled_messages`. Or use `dotnet ef migrations script` on a throwaway migrations project.

## Checking the schema

At startup, AsyncMonolith doesn't check that the tables exist. A missing table or column shows up as an error from the first processor poll. The quickest check after applying the script is to produce a message and watch it get consumed.

## Upgrading

Each release says in the [release notes](../releases.md) whether the schema changed. When it does, the release notes and this page give the change as SQL.

### From 8.x or 10.x to 11.0.0

11.0.0 adds `rail_id` and `last_error` to `consumer_messages` and `poisoned_messages`, makes `trace_id` and `span_id` nullable, and adds indexes. If you created the tables from an older script, apply the statements for your database. Skip any column that your tables already have (10.x scripts may already include `rail_id`).

PostgreSQL:

```sql
ALTER TABLE consumer_messages ADD COLUMN rail_id integer NOT NULL DEFAULT 0, ADD COLUMN last_error text NULL,
    ALTER COLUMN trace_id DROP NOT NULL, ALTER COLUMN span_id DROP NOT NULL;
ALTER TABLE poisoned_messages ADD COLUMN rail_id integer NOT NULL DEFAULT 0, ADD COLUMN last_error text NULL,
    ALTER COLUMN trace_id DROP NOT NULL, ALTER COLUMN span_id DROP NOT NULL;
CREATE INDEX "IX_consumer_messages_rail_id_available_after" ON consumer_messages (rail_id, available_after);
CREATE INDEX "IX_poisoned_messages_created_at" ON poisoned_messages (created_at);
CREATE INDEX "IX_scheduled_messages_available_after" ON scheduled_messages (available_after);
CREATE INDEX "IX_scheduled_messages_tag" ON scheduled_messages (tag);
```

SQL Server:

```sql
ALTER TABLE consumer_messages ADD rail_id INT NOT NULL DEFAULT 0, last_error NVARCHAR(MAX) NULL;
ALTER TABLE consumer_messages ALTER COLUMN trace_id NVARCHAR(255) NULL;
ALTER TABLE consumer_messages ALTER COLUMN span_id NVARCHAR(255) NULL;
ALTER TABLE poisoned_messages ADD rail_id INT NOT NULL DEFAULT 0, last_error NVARCHAR(MAX) NULL;
ALTER TABLE poisoned_messages ALTER COLUMN trace_id NVARCHAR(255) NULL;
ALTER TABLE poisoned_messages ALTER COLUMN span_id NVARCHAR(255) NULL;
CREATE INDEX IX_consumer_messages_rail_id_available_after ON consumer_messages (rail_id, available_after);
CREATE INDEX IX_poisoned_messages_created_at ON poisoned_messages (created_at);
CREATE INDEX IX_scheduled_messages_available_after ON scheduled_messages (available_after);
CREATE INDEX IX_scheduled_messages_tag ON scheduled_messages (tag);
```

MySQL and MariaDB (this also widens `payload`, which older scripts declared as `TEXT`, capped at 64 KB):

```sql
ALTER TABLE consumer_messages ADD COLUMN rail_id INT NOT NULL DEFAULT 0, ADD COLUMN last_error LONGTEXT NULL,
    MODIFY trace_id VARCHAR(255) NULL, MODIFY span_id VARCHAR(255) NULL, MODIFY payload LONGTEXT NOT NULL;
ALTER TABLE poisoned_messages ADD COLUMN rail_id INT NOT NULL DEFAULT 0, ADD COLUMN last_error LONGTEXT NULL,
    MODIFY trace_id VARCHAR(255) NULL, MODIFY span_id VARCHAR(255) NULL, MODIFY payload LONGTEXT NOT NULL;
ALTER TABLE scheduled_messages MODIFY payload LONGTEXT NOT NULL;
CREATE INDEX IX_consumer_messages_rail_id_available_after ON consumer_messages (rail_id, available_after);
CREATE INDEX IX_poisoned_messages_created_at ON poisoned_messages (created_at);
CREATE INDEX IX_scheduled_messages_available_after ON scheduled_messages (available_after);
CREATE INDEX IX_scheduled_messages_tag ON scheduled_messages (tag);
```

Older scripts also created an example table, `submitted_values`, which AsyncMonolith doesn't use. You can drop it if nothing of yours uses it.

Run the upgrade while the app is stopped, or before deploying the new version: 11.0.0 reads and writes the new columns.
