using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace NexusHome.IoT.Infrastructure.Data;

/// <summary>
/// Gets an existing SQLite file ready for migrations. Versions without SQLite
/// migrations made the tables from the model and left no history of them.
/// </summary>
public static class SqliteUpgrade
{
    /// <summary>
    /// Copies a file that the migrations are about to change, and records in a
    /// file without a history the migrations that it already has.
    /// </summary>
    /// <exception cref="InvalidOperationException">The schema is not one of ours. The file is unchanged.</exception>
    public static async Task PrepareAsync(SmartHomeDbContext context, ILogger logger)
    {
        if (!await context.Database.CanConnectAsync())
        {
            return; // There is no file yet.
        }

        // Closing a connection that can write moves the changes of an unclean stop into the file.
        // In a shared cache, the connection that upgrades would be read-only too.
        var options = new SqliteConnectionStringBuilder(context.Database.GetConnectionString())
        {
            Pooling = false,
            Cache = SqliteCacheMode.Private
        };
        if (options.Mode != SqliteOpenMode.Memory)
        {
            options.Mode = SqliteOpenMode.ReadOnly;
        }

        await using var file = new SqliteConnection(options.ConnectionString);
        await file.OpenAsync();
        var schema = await ReadSchemaAsync(file);
        if (schema.Count == 0)
        {
            return;
        }

        await using var current = Use(file);
        var applied = (await current.Database.GetAppliedMigrationsAsync()).ToList();
        if (applied.Count > 0)
        {
            if (current.Database.GetMigrations().Except(applied).Any())
            {
                await CopyAsync(file, logger);
            }

            return;
        }

        (applied, var differences) = await FindMigrationsAsync(schema);
        if (differences.Count > 0)
        {
            throw new InvalidOperationException(
                $"{file.DataSource} was left as it is, because its schema is not one that this version can upgrade. "
                + $"It differs from the closest one in: {string.Join(", ", differences)}. "
                + "Undo these differences, then restart the API.");
        }

        await CopyAsync(file, logger);

        var history = context.GetService<IHistoryRepository>();
        var record = history.GetCreateIfNotExistsScript()
            + string.Concat(applied.Select(id => history.GetInsertScript(new HistoryRow(id, ProductInfo.GetVersion()))));
        await using var transaction = await context.Database.BeginTransactionAsync();
        await context.Database.ExecuteSqlRawAsync(record);
        await transaction.CommitAsync();
    }

    private static SqliteSmartHomeDbContext Use(SqliteConnection connection) =>
        new(new DbContextOptionsBuilder<SqliteSmartHomeDbContext>().UseSqlite(connection).Options);

    /// <summary>The first migrations that together come closest to this schema, and what still differs.</summary>
    private static async Task<(List<string> Migrations, List<string> Differences)> FindMigrationsAsync(
        HashSet<(string Name, string Definition)> schema)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var context = Use(connection);
        var migrations = context.Database.GetMigrations().ToList();
        var candidates = new List<(List<string> Migrations, List<string> Differences)>();
        for (var count = 1; count <= migrations.Count; count++)
        {
            await context.GetService<IMigrator>().MigrateAsync(migrations[count - 1]);
            var differences = await ReadSchemaAsync(connection);
            differences.SymmetricExceptWith(schema);
            candidates.Add((migrations[..count], differences.Select(part => part.Name).Distinct().Order().ToList()));
        }

        return candidates.MinBy(candidate => candidate.Differences.Count);
    }

    /// <summary>
    /// Every column, foreign key, index, view and trigger with the name of its
    /// table or its own, without what differs between equal schemas: quotes,
    /// spaces, the order of columns, and the precision of a type, which SQLite ignores.
    /// </summary>
    private static async Task<HashSet<(string Name, string Definition)>> ReadSchemaAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT 'table ' || t.name, c.name || ' ' || c.type || ' ' || c."notnull" || ' ' || c.pk || ' ' || ifnull(c.dflt_value, '')
            FROM sqlite_master AS t, pragma_table_info(t.name) AS c
            WHERE t.type = 'table' AND t.name NOT GLOB 'sqlite_*' AND t.name NOT GLOB '__EF*'
            UNION ALL
            SELECT 'table ' || t.name, k."from" || ' ' || k."table" || '.' || ifnull(k."to", '') || ' ' || k.on_delete
            FROM sqlite_master AS t, pragma_foreign_key_list(t.name) AS k
            WHERE t.type = 'table'
            UNION ALL
            SELECT type || ' ' || name, sql FROM sqlite_master WHERE type <> 'table' AND sql IS NOT NULL
            """;
        var schema = new HashSet<(string, string)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            schema.Add((reader.GetString(0), Regex.Replace(reader.GetString(1), @"[\s""\[\]]|\(\d+,\d+\)", "")));
        }

        return schema;
    }

    /// <summary>
    /// Writes a complete copy next to the file, with the changes that SQLite still
    /// keeps in its write-ahead log. Each migration is one transaction, so a
    /// failure leaves the file at the migration before it.
    /// </summary>
    // ponytail: a migration that rebuilds a table, as AlterColumn does, is not one transaction in
    // EF Core. If one is ever needed, copy back here when it fails.
    private static async Task CopyAsync(SqliteConnection file, ILogger logger)
    {
        var copy = Path.ChangeExtension(file.DataSource, $"before-{DateTime.UtcNow:yyyyMMddHHmmssfff}.db");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = File.GetUnixFileMode(file.DataSource);
        }

        new FileStream(copy, options).Dispose();
        try
        {
            await using var command = file.CreateCommand();
            command.CommandText = "VACUUM INTO $copy";
            command.Parameters.AddWithValue("$copy", copy);
            await command.ExecuteNonQueryAsync();
        }
        catch
        {
            File.Delete(copy); // Incomplete.
            throw;
        }

        logger.LogInformation("Upgrading {File}. A copy of it from before is {Copy}", file.DataSource, copy);
    }
}
