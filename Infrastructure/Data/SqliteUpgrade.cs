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
        var options = new SqliteConnectionStringBuilder(context.Database.GetConnectionString()) { Pooling = false };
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

        applied = await FindMigrationsAsync(schema) ?? throw new InvalidOperationException(
            $"{file.DataSource} has tables that no version known to this one has made, so it was left as it is. "
            + "Open it with the version that made it, or set ConnectionStrings__DefaultConnection to a new file name to start without its data.");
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

    /// <summary>The first migrations that together make this schema, or null.</summary>
    private static async Task<List<string>?> FindMigrationsAsync(List<string> schema)
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var context = Use(connection);
        var migrations = context.Database.GetMigrations().ToList();
        for (var count = 1; count <= migrations.Count; count++)
        {
            await context.GetService<IMigrator>().MigrateAsync(migrations[count - 1]);
            if (schema.SequenceEqual(await ReadSchemaAsync(connection)))
            {
                return migrations[..count];
            }
        }

        return null;
    }

    /// <summary>
    /// Every column, foreign key, index, view and trigger, without what differs
    /// between equal schemas: quotes, spaces, the order of columns, and the
    /// precision of a type, which SQLite ignores.
    /// </summary>
    private static async Task<List<string>> ReadSchemaAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT t.name || '.' || c.name || ' ' || c.type || ' ' || c."notnull" || ' ' || c.pk || ' ' || ifnull(c.dflt_value, '')
            FROM sqlite_master AS t, pragma_table_info(t.name) AS c
            WHERE t.type = 'table' AND t.name NOT GLOB 'sqlite_*' AND t.name NOT GLOB '__EF*'
            UNION ALL
            SELECT t.name || '.' || k."from" || ' ' || k."table" || '.' || ifnull(k."to", '') || ' ' || k.on_delete
            FROM sqlite_master AS t, pragma_foreign_key_list(t.name) AS k
            WHERE t.type = 'table'
            UNION ALL
            SELECT sql FROM sqlite_master WHERE type <> 'table' AND sql IS NOT NULL
            """;
        var schema = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            schema.Add(Regex.Replace(reader.GetString(0), @"[\s""\[\]]|\(\d+,\d+\)", ""));
        }

        schema.Sort(StringComparer.Ordinal);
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
