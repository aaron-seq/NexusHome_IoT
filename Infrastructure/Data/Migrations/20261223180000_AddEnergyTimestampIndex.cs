using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NexusHome.IoT.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEnergyTimestampIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_EnergyConsumptions_MeasurementTimestamp",
                table: "EnergyConsumptions",
                column: "MeasurementTimestamp")
                .Annotation("SqlServer:Include", new[] { "SmartHomeDeviceId", "PowerConsumptionKilowattHours", "CalculatedCostAmount", "IntervalEnd" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EnergyConsumptions_MeasurementTimestamp",
                table: "EnergyConsumptions");
        }
    }
}
