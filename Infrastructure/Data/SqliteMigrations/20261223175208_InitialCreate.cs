using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace NexusHome.IoT.Infrastructure.Data.SqliteMigrations
{
    /// <inheritdoc />
    public partial class InitialCreate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EnergyOptimizationRules",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    RuleName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Description = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    RuleType = table.Column<int>(type: "INTEGER", nullable: false),
                    PriorityLevel = table.Column<int>(type: "INTEGER", nullable: false),
                    TargetSavingsPercentage = table.Column<double>(type: "decimal", nullable: false),
                    ComfortImpactThreshold = table.Column<int>(type: "INTEGER", nullable: false),
                    ConditionsJson = table.Column<string>(type: "TEXT", nullable: true),
                    ActionsJson = table.Column<string>(type: "TEXT", nullable: true),
                    LastExecutedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    TotalAccumulatedSavings = table.Column<double>(type: "decimal", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    ModifiedByUserId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EnergyOptimizationRules", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "SmartDevices",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    UniqueDeviceIdentifier = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    DeviceFriendlyName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    DeviceDescription = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: true),
                    DeviceType = table.Column<int>(type: "INTEGER", nullable: false),
                    ManufacturerName = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    ModelNumber = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    FirmwareVersionNumber = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    ConnectionProtocol = table.Column<int>(type: "INTEGER", nullable: false),
                    CurrentStatus = table.Column<int>(type: "INTEGER", nullable: false),
                    PhysicalLocation = table.Column<string>(type: "TEXT", maxLength: 200, nullable: true),
                    RoomAssignment = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    MaximumPowerRating = table.Column<double>(type: "decimal", nullable: false),
                    CurrentPowerConsumption = table.Column<double>(type: "decimal", nullable: false),
                    IsCurrentlyOnline = table.Column<bool>(type: "INTEGER", nullable: false),
                    LastCommunicationTime = table.Column<DateTime>(type: "TEXT", nullable: false),
                    MqttTopicPath = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    DeviceConfigurationJson = table.Column<string>(type: "TEXT", nullable: true),
                    AdditionalMetadataJson = table.Column<string>(type: "TEXT", nullable: true),
                    OperatingTemperature = table.Column<double>(type: "decimal", nullable: false),
                    BatteryLevel = table.Column<double>(type: "decimal", nullable: false),
                    SecurityStatus = table.Column<int>(type: "INTEGER", nullable: false),
                    NetworkSignalStrength = table.Column<int>(type: "INTEGER", nullable: false),
                    NextScheduledMaintenance = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    ModifiedByUserId = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    RowVersion = table.Column<byte[]>(type: "BLOB", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SmartDevices", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "Users",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Username = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false),
                    Email = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                    PasswordHash = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", maxLength: 50, nullable: false),
                    Preferences = table.Column<string>(type: "TEXT", nullable: true),
                    LastLoginAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Users", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WeatherData",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Location = table.Column<string>(type: "TEXT", nullable: false),
                    Temperature = table.Column<double>(type: "REAL", precision: 5, scale: 2, nullable: false),
                    Humidity = table.Column<double>(type: "REAL", precision: 5, scale: 2, nullable: false),
                    Condition = table.Column<string>(type: "TEXT", nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WeatherData", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AutomationRules",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    TriggerType = table.Column<string>(type: "TEXT", nullable: false),
                    Condition = table.Column<string>(type: "TEXT", nullable: false),
                    Action = table.Column<string>(type: "TEXT", nullable: false),
                    SmartHomeDeviceId = table.Column<int>(type: "INTEGER", nullable: true),
                    IsEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    LastExecuted = table.Column<DateTime>(type: "TEXT", nullable: true),
                    ExecutionCount = table.Column<int>(type: "INTEGER", nullable: false),
                    Priority = table.Column<int>(type: "INTEGER", nullable: false),
                    SerializedConditions = table.Column<string>(type: "TEXT", nullable: true),
                    SerializedActions = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutomationRules", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutomationRules_SmartDevices_SmartHomeDeviceId",
                        column: x => x.SmartHomeDeviceId,
                        principalTable: "SmartDevices",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "BatteryStatuses",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SmartHomeDeviceId = table.Column<int>(type: "INTEGER", nullable: false),
                    ChargeLevelPercentage = table.Column<double>(type: "decimal", nullable: false),
                    VoltageReading = table.Column<double>(type: "decimal", nullable: false),
                    CurrentReading = table.Column<double>(type: "decimal", nullable: false),
                    TemperatureCelsius = table.Column<double>(type: "decimal", nullable: false),
                    OperationMode = table.Column<int>(type: "INTEGER", nullable: false),
                    StateOfHealthPercentage = table.Column<double>(type: "decimal", nullable: false),
                    CycleCount = table.Column<int>(type: "INTEGER", nullable: false),
                    MeasurementTimestamp = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_BatteryStatuses", x => x.Id);
                    table.ForeignKey(
                        name: "FK_BatteryStatuses_SmartDevices_SmartHomeDeviceId",
                        column: x => x.SmartHomeDeviceId,
                        principalTable: "SmartDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DeviceAlerts",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SmartHomeDeviceId = table.Column<int>(type: "INTEGER", nullable: false),
                    AlertType = table.Column<string>(type: "TEXT", nullable: false),
                    Message = table.Column<string>(type: "TEXT", nullable: false),
                    Severity = table.Column<string>(type: "TEXT", nullable: false),
                    IsAcknowledged = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeviceAlerts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeviceAlerts_SmartDevices_SmartHomeDeviceId",
                        column: x => x.SmartHomeDeviceId,
                        principalTable: "SmartDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "DeviceTelemetryReading",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SmartHomeDeviceId = table.Column<int>(type: "INTEGER", nullable: false),
                    ReadingType = table.Column<string>(type: "TEXT", nullable: false),
                    Value = table.Column<double>(type: "REAL", nullable: false),
                    Unit = table.Column<string>(type: "TEXT", nullable: false),
                    Timestamp = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeviceTelemetryReading", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeviceTelemetryReading_SmartDevices_SmartHomeDeviceId",
                        column: x => x.SmartHomeDeviceId,
                        principalTable: "SmartDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "EnergyConsumptions",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SmartHomeDeviceId = table.Column<int>(type: "INTEGER", nullable: false),
                    PowerConsumptionKilowattHours = table.Column<double>(type: "decimal", nullable: false),
                    VoltageReading = table.Column<double>(type: "decimal", nullable: false),
                    CurrentReading = table.Column<double>(type: "decimal", nullable: false),
                    PowerFactorReading = table.Column<double>(type: "decimal", nullable: false),
                    FrequencyReading = table.Column<double>(type: "decimal", nullable: false),
                    CalculatedCostAmount = table.Column<double>(type: "decimal", nullable: false),
                    MeasurementTimestamp = table.Column<DateTime>(type: "TEXT", nullable: false),
                    EnergySource = table.Column<int>(type: "INTEGER", nullable: false),
                    AppliedTariffRate = table.Column<string>(type: "TEXT", maxLength: 100, nullable: true),
                    CarbonFootprintGrams = table.Column<double>(type: "decimal", nullable: false),
                    PowerQualityIndicator = table.Column<int>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EnergyConsumptions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_EnergyConsumptions_SmartDevices_SmartHomeDeviceId",
                        column: x => x.SmartHomeDeviceId,
                        principalTable: "SmartDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "MaintenanceRecords",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SmartHomeDeviceId = table.Column<int>(type: "INTEGER", nullable: false),
                    MaintenanceDate = table.Column<DateTime>(type: "TEXT", nullable: false),
                    MaintenanceType = table.Column<string>(type: "TEXT", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: false),
                    PerformedBy = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MaintenanceRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_MaintenanceRecords_SmartDevices_SmartHomeDeviceId",
                        column: x => x.SmartHomeDeviceId,
                        principalTable: "SmartDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "SolarGenerations",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    SmartHomeDeviceId = table.Column<int>(type: "INTEGER", nullable: false),
                    PowerGeneratedKilowatts = table.Column<double>(type: "decimal", nullable: false),
                    EfficiencyPercentage = table.Column<double>(type: "decimal", nullable: false),
                    MeasurementTimestamp = table.Column<DateTime>(type: "TEXT", nullable: false),
                    TemperatureCelsius = table.Column<double>(type: "decimal", nullable: false),
                    IrradianceWattsPerSquareMeter = table.Column<double>(type: "decimal", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SolarGenerations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SolarGenerations_SmartDevices_SmartHomeDeviceId",
                        column: x => x.SmartHomeDeviceId,
                        principalTable: "SmartDevices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AutomationRules_SmartHomeDeviceId",
                table: "AutomationRules",
                column: "SmartHomeDeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_BatteryStatuses_SmartHomeDeviceId",
                table: "BatteryStatuses",
                column: "SmartHomeDeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_DeviceAlerts_SmartHomeDeviceId_CreatedAt",
                table: "DeviceAlerts",
                columns: new[] { "SmartHomeDeviceId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_DeviceTelemetryReading_SmartHomeDeviceId",
                table: "DeviceTelemetryReading",
                column: "SmartHomeDeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_EnergyConsumptions_SmartHomeDeviceId_MeasurementTimestamp",
                table: "EnergyConsumptions",
                columns: new[] { "SmartHomeDeviceId", "MeasurementTimestamp" });

            migrationBuilder.CreateIndex(
                name: "IX_MaintenanceRecords_SmartHomeDeviceId",
                table: "MaintenanceRecords",
                column: "SmartHomeDeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_SmartDevices_UniqueDeviceIdentifier",
                table: "SmartDevices",
                column: "UniqueDeviceIdentifier",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SolarGenerations_SmartHomeDeviceId",
                table: "SolarGenerations",
                column: "SmartHomeDeviceId");

            migrationBuilder.CreateIndex(
                name: "IX_Users_Email",
                table: "Users",
                column: "Email",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Users_Username",
                table: "Users",
                column: "Username",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WeatherData_RecordedAt",
                table: "WeatherData",
                column: "RecordedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AutomationRules");

            migrationBuilder.DropTable(
                name: "BatteryStatuses");

            migrationBuilder.DropTable(
                name: "DeviceAlerts");

            migrationBuilder.DropTable(
                name: "DeviceTelemetryReading");

            migrationBuilder.DropTable(
                name: "EnergyConsumptions");

            migrationBuilder.DropTable(
                name: "EnergyOptimizationRules");

            migrationBuilder.DropTable(
                name: "MaintenanceRecords");

            migrationBuilder.DropTable(
                name: "SolarGenerations");

            migrationBuilder.DropTable(
                name: "Users");

            migrationBuilder.DropTable(
                name: "WeatherData");

            migrationBuilder.DropTable(
                name: "SmartDevices");
        }
    }
}
