using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class MigrationTests
{
    [Fact]
    public void Snapshot_DescribesTheCurrentModel()
    {
        using var context = new SmartHomeDbContextFactory().CreateDbContext([]);
        var snapshot = context.GetService<IMigrationsAssembly>().ModelSnapshot!.Model;
        snapshot = context.GetService<IModelRuntimeInitializer>()
            .Initialize(snapshot is IMutableModel mutable ? mutable.FinalizeModel() : snapshot);

        var differences = context.GetService<IMigrationsModelDiffer>().GetDifferences(
            snapshot.GetRelationalModel(),
            context.GetService<IDesignTimeModel>().Model.GetRelationalModel());

        differences.Should().BeEmpty("a changed model needs a migration");
    }
}
