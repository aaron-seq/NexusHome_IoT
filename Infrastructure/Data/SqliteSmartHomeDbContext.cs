using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace NexusHome.IoT.Infrastructure.Data;

/// <summary>
/// The same model on SQLite. EF Core keeps one set of migrations per context
/// type, so this type gives SQLite its own set (docs/adr/ADR-003-sqlite-migrations.md).
/// </summary>
public sealed class SqliteSmartHomeDbContext(DbContextOptions<SqliteSmartHomeDbContext> options)
    : SmartHomeDbContext(options);

/// <summary>Used by <c>dotnet ef</c>, like <see cref="SmartHomeDbContextFactory"/>. The file is never opened by <c>migrations add</c>.</summary>
public sealed class SqliteSmartHomeDbContextFactory : IDesignTimeDbContextFactory<SqliteSmartHomeDbContext>
{
    public SqliteSmartHomeDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteSmartHomeDbContext>().UseSqlite("Data Source=design-time.db").Options);
}
