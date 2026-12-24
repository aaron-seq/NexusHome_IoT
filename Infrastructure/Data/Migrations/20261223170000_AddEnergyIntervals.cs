using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NexusHome.IoT.Infrastructure.Data.Migrations
{
    /// <summary>
    /// Existing readings keep their values and get no interval end, which marks
    /// them as legacy. Both decimals gain fraction digits and keep their integer
    /// digits, so every old value still fits.
    /// </summary>
    public partial class AddEnergyIntervals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "PowerConsumptionKilowattHours",
                table: "EnergyConsumptions",
                type: "decimal(18,10)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(12,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "CalculatedCostAmount",
                table: "EnergyConsumptions",
                type: "decimal(18,8)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(12,2)");

            migrationBuilder.AddColumn<DateTime>(
                name: "IntervalEnd",
                table: "EnergyConsumptions",
                type: "datetime2",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_EnergyConsumptions_MeasuredInterval",
                table: "EnergyConsumptions",
                columns: new[] { "SmartHomeDeviceId", "MeasurementTimestamp" },
                unique: true,
                filter: "[IntervalEnd] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EnergyConsumptions_MeasuredInterval",
                table: "EnergyConsumptions");

            migrationBuilder.DropColumn(
                name: "IntervalEnd",
                table: "EnergyConsumptions");

            migrationBuilder.AlterColumn<decimal>(
                name: "PowerConsumptionKilowattHours",
                table: "EnergyConsumptions",
                type: "decimal(12,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,10)");

            migrationBuilder.AlterColumn<decimal>(
                name: "CalculatedCostAmount",
                table: "EnergyConsumptions",
                type: "decimal(12,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "decimal(18,8)");
        }
    }
}
