using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NexusHome.IoT.Infrastructure.Data.SqliteMigrations
{
    /// <inheritdoc />
    public partial class AddEnergyIntervals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "IntervalEnd",
                table: "EnergyConsumptions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_EnergyConsumptions_MeasuredInterval",
                table: "EnergyConsumptions",
                columns: new[] { "SmartHomeDeviceId", "MeasurementTimestamp" },
                unique: true,
                filter: "[IntervalEnd] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_EnergyConsumptions_MeasurementTimestamp",
                table: "EnergyConsumptions",
                column: "MeasurementTimestamp");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EnergyConsumptions_MeasuredInterval",
                table: "EnergyConsumptions");

            migrationBuilder.DropIndex(
                name: "IX_EnergyConsumptions_MeasurementTimestamp",
                table: "EnergyConsumptions");

            migrationBuilder.DropColumn(
                name: "IntervalEnd",
                table: "EnergyConsumptions");
        }
    }
}
