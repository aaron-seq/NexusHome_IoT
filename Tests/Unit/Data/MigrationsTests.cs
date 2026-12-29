using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Data;

[Trait("Category", "Unit")]
[Trait("Component", "Migrations")]
public sealed class MigrationsTests
{
    // Since EF Core 9, MigrateAsync throws when the model and the migrations differ.
    // Startup only logs that error, so a SQL Server deployment would run without a schema.
    [Fact]
    public void SqlServerMigrations_MatchTheModel()
    {
        using var context = new SmartHomeDbContext(
            new DbContextOptionsBuilder<SmartHomeDbContext>()
                .UseSqlServer("Server=unused") // The check never opens a connection.
                .Options);

        context.Database.HasPendingModelChanges().Should().BeFalse();
    }
}
