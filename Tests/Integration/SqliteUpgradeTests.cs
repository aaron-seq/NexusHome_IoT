using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Integration;

/// <summary>
/// What a start does with the database: a new SQLite file, one from an earlier
/// version, one with another schema, and SQL Server.
/// </summary>
[Trait("Category", "Integration")]
public sealed class SqliteUpgradeTests : IDisposable
{
    /// <summary>The password of "admin" in SqliteFromMain.sql.</summary>
    private const string Password = "upgrade-test-password";

    /// <summary>What the first version with measured intervals ran on a file from before.</summary>
    private const string IntervalPatch =
        """
        ALTER TABLE EnergyConsumptions ADD COLUMN IntervalEnd TEXT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS IX_EnergyConsumptions_MeasuredInterval
            ON EnergyConsumptions (SmartHomeDeviceId, MeasurementTimestamp) WHERE IntervalEnd IS NOT NULL;
        CREATE INDEX IF NOT EXISTS IX_EnergyConsumptions_MeasurementTimestamp
            ON EnergyConsumptions (MeasurementTimestamp);
        """;

    private readonly string _directory = Directory.CreateTempSubdirectory("nexushome-upgrade-").FullName;
    private readonly string _file;
    private readonly StartLog _log = new();
    private Dictionary<string, string> _columns = [];
    private List<string> _rows = [];

    public SqliteUpgradeTests() => _file = Path.Combine(_directory, "nexushome.db");

    [Fact]
    public async Task NewFile_HasTheSchemaOfTheModel()
    {
        await using (var app = Start())
        {
            (await StatusAsync(app, "/health/ready")).Should().Be(HttpStatusCode.OK);
            using var scope = app.Services.CreateScope();
            var database = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>().Database;
            database.GetAppliedMigrations().Should().NotBeEmpty().And.Equal(database.GetMigrations());
            database.HasPendingModelChanges().Should().BeFalse("a changed model needs a migration for each provider");
        }

        ReadSchema(_file).Should().BeEquivalentTo(ReadModelSchema());
        Files().Should().ContainSingle("there was nothing to copy");
    }

    [Fact]
    public async Task EmptyConnectionString_UsesTheDefaultFile()
    {
        const string DefaultFile = "nexushome.db";
        File.Delete(DefaultFile);
        try
        {
            await using (var app = Start(connection: string.Empty))
            {
                using var scope = app.Services.CreateScope();
                scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>().Database.GetConnectionString()
                    .Should().Be($"Data Source={DefaultFile}");
                (await StatusAsync(app, "/health/ready")).Should().Be(HttpStatusCode.OK);
            }

            File.Exists(DefaultFile).Should().BeTrue();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(DefaultFile);
        }
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(false, ";Cache=Shared")]
    public async Task FileFromAnEarlierVersion_KeepsItsRowsAndWorks(bool hasIntervals, string option)
    {
        CreateFile(hasIntervals ? IntervalPatch : "");
        await using var app = Start(WithoutBackgroundServices, connection: $"Data Source={_file}{option}");
        using var client = app.CreateClient();

        (await StatusAsync(app, "/health/ready")).Should().Be(HttpStatusCode.OK);
        ReadRows(_file).Should().Equal(_rows);
        ReadSchema(_file).Should().BeEquivalentTo(ReadModelSchema());

        var copy = Directory.GetFiles(_directory, "*.db").Should().ContainSingle(file => file != _file).Subject;
        ReadRows(copy).Should().Equal(_rows);
        _log.Lines.Should().Contain(line => line.Contains(copy));
        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(copy).Should().Be(File.GetUnixFileMode(_file), "the copy holds the same secrets");
        }

        var signIn = await client.PostAsJsonAsync("/api/v1/Auth/login", new { username = "admin", password = Password });
        signIn.StatusCode.Should().Be(HttpStatusCode.OK);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await signIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString());

        var devices = await client.GetFromJsonAsync<List<JsonElement>>("/api/Device");
        devices!.Select(device => device.GetProperty("deviceId").GetString()).Should().BeEquivalentTo("heat-pump-01", "solar-01");
        var energy = await client.GetFromJsonAsync<JsonElement>("/api/Energy/consumption?from=2026-11-30&to=2026-12-01");
        energy.GetProperty("legacyConsumption").GetDecimal().Should().Be(100000002.4689m);
        energy.GetProperty("production")[0].GetProperty("legacyEnergy").GetDecimal().Should().Be(0.0001m, "solar-01 is a solar panel");

        var end = DateTime.UtcNow.Date;
        var sent = await client.PostAsJsonAsync("/api/Device/telemetry", new
        {
            deviceId = "heat-pump-01",
            interval = new { start = end.AddHours(-1), end, averageWatts = 1000 }
        });
        sent.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await client.GetAsync("/api/Energy/forecast")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SecondStart_ChangesNothing()
    {
        CreateFile();
        await using (var app = Start(WithoutBackgroundServices))
        {
            (await StatusAsync(app, "/health/ready")).Should().Be(HttpStatusCode.OK);
        }

        var upgraded = Files();
        upgraded.Should().HaveCount(2, "the first start left the file and its copy");
        await using (var app = Start(WithoutBackgroundServices))
        {
            (await StatusAsync(app, "/health/ready")).Should().Be(HttpStatusCode.OK);
        }

        Files().Should().Equal(upgraded);
    }

    // With one table more, every query still works, so a write would succeed.
    [Theory]
    [InlineData("CREATE TABLE Notes (Id INTEGER PRIMARY KEY); INSERT INTO Notes VALUES (1);", "table Notes")]
    [InlineData("DROP TABLE WeatherData;", "table WeatherData")]
    [InlineData("CREATE INDEX MyIndex ON Users (Role);", "index MyIndex")]
    [InlineData("CREATE VIEW MyReport AS SELECT Id FROM Users;", "view MyReport")]
    public async Task FileWithAnotherSchema_IsLeftAlone(string change, string difference)
    {
        CreateFile(change);
        var before = Files();

        await using (var app = Start())
        {
            (await StatusAsync(app, "/health/ready")).Should().Be(HttpStatusCode.ServiceUnavailable);
            (await StatusAsync(app, "/health/live")).Should().Be(HttpStatusCode.OK);
            using var client = app.CreateClient();
            using var signIn = await client.PostAsJsonAsync("/api/v1/Auth/login", new { username = "admin", password = Password });
            signIn.StatusCode.Should().NotBe(HttpStatusCode.OK);
        }

        Files().Should().Equal(before);
        _log.Lines.Should().ContainSingle(line => line.Contains(_file) && line.Contains(difference))
            .Which.Should().NotContain("SmartDevices", "only the differences help to find the cause");
    }

    // EF Core writes this row before it migrates and removes it afterwards. A process that is killed
    // in between leaves it, and EF Core itself would wait for it forever.
    [Fact]
    public async Task LockOfAKilledUpgrade_DoesNotStopTheNextStart()
    {
        CreateFile("""
            CREATE TABLE "__EFMigrationsLock" ("Id" INTEGER NOT NULL CONSTRAINT "PK___EFMigrationsLock" PRIMARY KEY, "Timestamp" TEXT NOT NULL);
            INSERT INTO "__EFMigrationsLock" VALUES (1, '2026-12-24 09:30:00+00:00');
            """);

        // The start blocks its thread, so only another one can give up on it.
        var status = await Task.Run(async () =>
        {
            await using var app = Start(WithoutBackgroundServices);
            return await StatusAsync(app, "/health/ready");
        }).WaitAsync(TimeSpan.FromSeconds(60));

        status.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task FailedUpgrade_LeavesTheFileUsable()
    {
        CreateFile();
        await using (var app = Start(services => services.AddInterceptor(new FailingCommand("CREATE TABLE \"UserSessions\""))))
        {
            (await StatusAsync(app, "/health/ready")).Should().Be(HttpStatusCode.ServiceUnavailable);
            (await StatusAsync(app, "/health/live")).Should().Be(HttpStatusCode.OK);
        }

        ReadRows(_file).Should().Equal(_rows);
        ReadRows(Directory.GetFiles(_directory, "*.db").Single(file => file != _file)).Should().Equal(_rows);

        await using var next = Start(WithoutBackgroundServices);
        (await StatusAsync(next, "/health/ready")).Should().Be(HttpStatusCode.OK);
        ReadRows(_file).Should().Equal(_rows);
        ReadSchema(_file).Should().BeEquivalentTo(ReadModelSchema());
    }

    [Fact]
    public async Task FailedStart_StaysNotReadyWhenAnotherProcessUpgradesTheFile()
    {
        CreateFile();
        await using var failed = Start(services =>
        {
            WithoutBackgroundServices(services);
            services.AddInterceptor(new FailingCommand("CREATE TABLE \"UserSessions\""));
        });
        (await StatusAsync(failed, "/health/ready")).Should().Be(HttpStatusCode.ServiceUnavailable);

        await using var other = Start(WithoutBackgroundServices);
        (await StatusAsync(other, "/health/ready")).Should().Be(HttpStatusCode.OK);

        (await StatusAsync(failed, "/health/ready")).Should().Be(HttpStatusCode.ServiceUnavailable, "it still cannot write");
    }

    [Theory, SqlServerData]
    public async Task SqlServer_IsReadyOnlyWithItsSchema(string provider)
    {
        var connection = new SqlConnectionStringBuilder(SqlServerDataAttribute.Connection)
        {
            InitialCatalog = $"Startup_{Guid.NewGuid():N}"
        }.ConnectionString;
        await using var context = new SmartHomeDbContext(
            new DbContextOptionsBuilder<SmartHomeDbContext>().UseSqlServer(connection).Options);
        await context.GetService<IRelationalDatabaseCreator>().CreateAsync();
        try
        {
            // The first migration cannot create its own table of this name.
            await context.Database.ExecuteSqlAsync($"CREATE TABLE Users (Id int NOT NULL)");
            await using (var app = Start(provider: provider, connection: connection))
            {
                (await StatusAsync(app, "/health/ready")).Should().Be(HttpStatusCode.ServiceUnavailable);
                (await StatusAsync(app, "/health/live")).Should().Be(HttpStatusCode.OK);
            }

            await context.Database.ExecuteSqlAsync($"DROP TABLE Users");
            await using (var app = Start(provider: provider, connection: connection))
            {
                (await StatusAsync(app, "/health/ready")).Should().Be(HttpStatusCode.OK);
            }

            context.Database.GetAppliedMigrations().Should().NotBeEmpty().And.Equal(context.Database.GetMigrations());
            context.Database.HasPendingModelChanges().Should().BeFalse("a changed model needs a migration for each provider");
        }
        finally
        {
            await context.Database.EnsureDeletedAsync();
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_directory, recursive: true);
    }

    /// <summary>
    /// The file as the earlier version leaves it without a clean stop: the rows
    /// are still in the write-ahead log next to it.
    /// </summary>
    private void CreateFile(string change = "")
    {
        var source = Path.Combine(Directory.CreateDirectory(Path.Combine(_directory, "source")).FullName, "nexushome.db");
        using var connection = Open(source);
        Execute(connection, "PRAGMA journal_mode = wal; PRAGMA wal_autocheckpoint = 0;");
        Execute(connection, File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Integration", "SqliteFromMain.sql")));
        Execute(connection, change);
        foreach (var suffix in new[] { "", "-wal" })
        {
            File.Copy(source + suffix, _file + suffix);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(_file + suffix, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }

        _columns = Query(connection,
            """
            SELECT t.name || ' ' || group_concat('quote("' || c.name || '")', ' || ''|'' || ')
            FROM sqlite_master AS t, pragma_table_info(t.name) AS c
            WHERE t.type = 'table' AND t.name NOT GLOB 'sqlite_*' AND c.name <> 'IntervalEnd'
            GROUP BY t.name
            """).ToDictionary(line => line.Split(' ')[0], line => line[(line.IndexOf(' ') + 1)..]);
        _rows = ReadRows(connection);
        _columns.Should().NotBeEmpty();
        _rows.Select(row => row.Split('|')[0]).Distinct().Should().Equal(_columns.Keys, "each table must have a row to keep");
    }

    private List<string> ReadRows(string file)
    {
        using var connection = Open(file);
        return ReadRows(connection);
    }

    /// <summary>Every value in the tables and columns that the earlier version made.</summary>
    private List<string> ReadRows(SqliteConnection connection) => _columns
        .SelectMany(table => Query(connection, $"SELECT '{table.Key}|' || {table.Value} FROM \"{table.Key}\" ORDER BY Id"))
        .ToList();

    private static List<string> ReadSchema(string file)
    {
        using var connection = Open(file);
        return ReadSchema(connection);
    }

    private static List<string> ReadModelSchema()
    {
        using var connection = Open(":memory:");
        using var context = new SmartHomeDbContext(
            new DbContextOptionsBuilder<SmartHomeDbContext>().UseSqlite(connection).Options);
        context.Database.EnsureCreated();
        return ReadSchema(connection);
    }

    /// <summary>Columns and indexes, without quotes, spaces and the precision that SQLite ignores.</summary>
    private static List<string> ReadSchema(SqliteConnection connection) => Query(connection,
        """
        SELECT t.name || '.' || c.name || ' ' || c.type || ' ' || c."notnull" || ' ' || c.pk
        FROM sqlite_master AS t, pragma_table_info(t.name) AS c
        WHERE t.type = 'table' AND t.name NOT GLOB 'sqlite_*' AND t.name NOT GLOB '__EF*'
        UNION ALL
        SELECT sql FROM sqlite_master WHERE type = 'index' AND sql IS NOT NULL
        """).ConvertAll(line => Regex.Replace(line, @"[\s""\[\]]|\(\d+,\d+\)", ""));

    /// <summary>The database files and their content. SQLite rebuilds a -shm file at will.</summary>
    private List<string> Files()
    {
        SqliteConnection.ClearAllPools();
        return Directory.GetFiles(_directory).Where(file => !file.EndsWith("-shm")).Order()
            .Select(file => $"{Path.GetFileName(file)} {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)))}")
            .ToList();
    }

    private static SqliteConnection Open(string file)
    {
        var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ConnectionString);
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> Query(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        return reader.Cast<DbDataRecord>().Select(row => row.GetString(0)).ToList();
    }

    private static async Task<HttpStatusCode> StatusAsync(WebApplicationFactory<Program> app, string path)
    {
        using var client = app.CreateClient();
        using var response = await client.GetAsync(path);
        return response.StatusCode;
    }

    /// <summary>They change rows on their own schedule.</summary>
    private static void WithoutBackgroundServices(IServiceCollection services)
    {
        foreach (var service in services.Where(service => service.ServiceType == typeof(IHostedService)
            && service.ImplementationType?.Assembly == typeof(Program).Assembly).ToList())
        {
            services.Remove(service);
        }
    }

    private App Start(Action<IServiceCollection>? configure = null, string provider = "Sqlite", string? connection = null) =>
        new(provider, connection ?? $"Data Source={_file}", _log, configure);

    private sealed class App(string provider, string connection, StartLog log, Action<IServiceCollection>? configure)
        : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Production has no demo data.
            builder.UseEnvironment("Production");
            builder.UseSetting("Database:Provider", provider);
            builder.UseSetting("ConnectionStrings:DefaultConnection", connection);
            builder.UseSetting("ConnectionStrings:Redis", string.Empty);
            builder.UseSetting("JwtAuthentication:SecretKey", "integration-test-signing-key-not-used-in-production");
            builder.UseSetting("Security:UseHttpsRedirection", "false");
            // Nothing listens on this port, so the tests never reach a real broker.
            builder.UseSetting("MqttBroker:Host", "127.0.0.1");
            builder.UseSetting("MqttBroker:Port", "1");
            builder.ConfigureServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(new LoggerFactory([log])));
                configure?.Invoke(services);
            });
        }
    }

    private sealed class FailingCommand(string sql) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            command.CommandText.Contains(sql) ? throw new InvalidOperationException("The test stops here.") : new(result);
    }

    private sealed class StartLog : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Lines { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception));

        public void Dispose()
        {
        }
    }
}
