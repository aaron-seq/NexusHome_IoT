-- A SQLite file as the version before SQLite migrations (a19e3a0) left it, written by
-- "sqlite3 nexushome.db .dump". It has a row in every table. SqliteUpgradeTests has the password.
PRAGMA foreign_keys=OFF;
BEGIN TRANSACTION;
CREATE TABLE IF NOT EXISTS "EnergyOptimizationRules" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_EnergyOptimizationRules" PRIMARY KEY AUTOINCREMENT,
    "RuleName" TEXT NOT NULL,
    "Description" TEXT NULL,
    "RuleType" INTEGER NOT NULL,
    "PriorityLevel" INTEGER NOT NULL,
    "TargetSavingsPercentage" decimal(5,2) NOT NULL,
    "ComfortImpactThreshold" INTEGER NOT NULL,
    "ConditionsJson" TEXT NULL,
    "ActionsJson" TEXT NULL,
    "LastExecutedAt" TEXT NULL,
    "TotalAccumulatedSavings" decimal(12,2) NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL,
    "CreatedByUserId" TEXT NULL,
    "ModifiedByUserId" TEXT NULL,
    "RowVersion" BLOB NOT NULL
);
INSERT INTO EnergyOptimizationRules VALUES(1,'Peak','Shave',1,2,12.5,4,'{}','{}','2026-11-30 00:00:00',45.6700000000000017,'2026-11-30 00:00:00','2026-11-30 00:00:00',1,NULL,NULL,X'');
CREATE TABLE IF NOT EXISTS "SmartDevices" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_SmartDevices" PRIMARY KEY AUTOINCREMENT,
    "UniqueDeviceIdentifier" TEXT NOT NULL,
    "DeviceFriendlyName" TEXT NOT NULL,
    "DeviceDescription" TEXT NULL,
    "DeviceType" INTEGER NOT NULL,
    "ManufacturerName" TEXT NOT NULL,
    "ModelNumber" TEXT NOT NULL,
    "FirmwareVersionNumber" TEXT NOT NULL,
    "ConnectionProtocol" INTEGER NOT NULL,
    "CurrentStatus" INTEGER NOT NULL,
    "PhysicalLocation" TEXT NULL,
    "RoomAssignment" TEXT NULL,
    "MaximumPowerRating" decimal(10,2) NOT NULL,
    "CurrentPowerConsumption" decimal(10,4) NOT NULL,
    "IsCurrentlyOnline" INTEGER NOT NULL,
    "LastCommunicationTime" TEXT NOT NULL,
    "MqttTopicPath" TEXT NULL,
    "DeviceConfigurationJson" TEXT NULL,
    "AdditionalMetadataJson" TEXT NULL,
    "OperatingTemperature" decimal(8,2) NOT NULL,
    "BatteryLevel" decimal(5,2) NOT NULL,
    "SecurityStatus" INTEGER NOT NULL,
    "NetworkSignalStrength" INTEGER NOT NULL,
    "NextScheduledMaintenance" TEXT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL,
    "CreatedByUserId" TEXT NULL,
    "ModifiedByUserId" TEXT NULL,
    "RowVersion" BLOB NOT NULL
);
INSERT INTO SmartDevices VALUES(1,'heat-pump-01','Wärmepumpe','Cellar''s "main" unit',0,'Acme','HP-9','1.4.2',3,0,'Cellar','Utility',3500.5,1234.55999999999994,1,'2026-11-30 12:00:00.1234567','nexushome/heat-pump-01','{"target":21.5}','{"floor":-1}',41.25,0,1,-61,'2027-02-28 00:00:00','2026-10-31 00:00:00','2026-11-30 00:00:00',1,'admin',NULL,X'');
INSERT INTO SmartDevices VALUES(2,'solar-01','Roof',NULL,4,'Acme','','',0,0,NULL,NULL,0,0,0,'2026-11-30 00:00:00',NULL,NULL,NULL,0,0,0,0,NULL,'2026-11-30 00:00:00','2026-11-30 00:00:00',1,NULL,NULL,X'');
CREATE TABLE IF NOT EXISTS "Users" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_Users" PRIMARY KEY AUTOINCREMENT,
    "Username" TEXT NOT NULL,
    "Email" TEXT NOT NULL,
    "PasswordHash" TEXT NOT NULL,
    "Role" TEXT NOT NULL,
    "Preferences" TEXT NULL,
    "LastLoginAt" TEXT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL
);
INSERT INTO Users VALUES(1,'admin','admin@nexushome.local','$2a$12$zDOcdP8DprnYFZ2YMMPnROrNmj1JuZj8gfe5OANVc9O8mEHSsfBhy','Administrator',NULL,NULL,'2026-12-23 17:52:58.5424171','2026-12-23 17:52:58.02333',1);
INSERT INTO Users VALUES(2,'guest','guest@example.test','not-a-hash','User','{"theme":"dark"}',NULL,'2026-11-30 00:00:00','2026-11-30 00:00:00',0);
CREATE TABLE IF NOT EXISTS "WeatherData" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_WeatherData" PRIMARY KEY AUTOINCREMENT,
    "Location" TEXT NOT NULL,
    "Temperature" REAL NOT NULL,
    "Humidity" REAL NOT NULL,
    "Condition" TEXT NOT NULL,
    "RecordedAt" TEXT NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL
);
INSERT INTO WeatherData VALUES(1,'Home',-3.75,81.5,'Snow','2026-11-30 00:00:00','2026-11-30 00:00:00','2026-11-30 00:00:00',1);
CREATE TABLE IF NOT EXISTS "AutomationRules" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_AutomationRules" PRIMARY KEY AUTOINCREMENT,
    "Name" TEXT NOT NULL,
    "TriggerType" TEXT NOT NULL,
    "Condition" TEXT NOT NULL,
    "Action" TEXT NOT NULL,
    "SmartHomeDeviceId" INTEGER NULL,
    "IsEnabled" INTEGER NOT NULL,
    "LastExecuted" TEXT NULL,
    "ExecutionCount" INTEGER NOT NULL,
    "Priority" INTEGER NOT NULL,
    "SerializedConditions" TEXT NULL,
    "SerializedActions" TEXT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL,
    CONSTRAINT "FK_AutomationRules_SmartDevices_SmartHomeDeviceId" FOREIGN KEY ("SmartHomeDeviceId") REFERENCES "SmartDevices" ("Id")
);
INSERT INTO AutomationRules VALUES(1,'Night','Time','22:00','Off',1,1,'2026-11-30 00:00:00',7,3,'[]','[]','2026-11-30 00:00:00','2026-11-30 00:00:00',1);
CREATE TABLE IF NOT EXISTS "BatteryStatuses" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_BatteryStatuses" PRIMARY KEY AUTOINCREMENT,
    "SmartHomeDeviceId" INTEGER NOT NULL,
    "ChargeLevelPercentage" decimal(5,2) NOT NULL,
    "VoltageReading" decimal(10,4) NOT NULL,
    "CurrentReading" decimal(10,4) NOT NULL,
    "TemperatureCelsius" decimal(8,2) NOT NULL,
    "OperationMode" INTEGER NOT NULL,
    "StateOfHealthPercentage" decimal(8,2) NOT NULL,
    "CycleCount" INTEGER NOT NULL,
    "MeasurementTimestamp" TEXT NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL,
    CONSTRAINT "FK_BatteryStatuses_SmartDevices_SmartHomeDeviceId" FOREIGN KEY ("SmartHomeDeviceId") REFERENCES "SmartDevices" ("Id") ON DELETE CASCADE
);
INSERT INTO BatteryStatuses VALUES(1,2,64.5,48.25,-3.5,22.5,1,97.5,321,'2026-11-30 00:00:00','2026-11-30 00:00:00','2026-11-30 00:00:00',1);
CREATE TABLE IF NOT EXISTS "DeviceAlerts" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_DeviceAlerts" PRIMARY KEY AUTOINCREMENT,
    "SmartHomeDeviceId" INTEGER NOT NULL,
    "AlertType" TEXT NOT NULL,
    "Message" TEXT NOT NULL,
    "Severity" TEXT NOT NULL,
    "IsAcknowledged" INTEGER NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL,
    CONSTRAINT "FK_DeviceAlerts_SmartDevices_SmartHomeDeviceId" FOREIGN KEY ("SmartHomeDeviceId") REFERENCES "SmartDevices" ("Id") ON DELETE CASCADE
);
INSERT INTO DeviceAlerts VALUES(1,1,'HighPower','Above 3 kW','Warning',1,'2026-11-30 00:00:00','2026-11-30 00:00:00',1);
CREATE TABLE IF NOT EXISTS "DeviceTelemetryReading" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_DeviceTelemetryReading" PRIMARY KEY AUTOINCREMENT,
    "SmartHomeDeviceId" INTEGER NOT NULL,
    "ReadingType" TEXT NOT NULL,
    "Value" REAL NOT NULL,
    "Unit" TEXT NOT NULL,
    "Timestamp" TEXT NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL,
    CONSTRAINT "FK_DeviceTelemetryReading_SmartDevices_SmartHomeDeviceId" FOREIGN KEY ("SmartHomeDeviceId") REFERENCES "SmartDevices" ("Id") ON DELETE CASCADE
);
INSERT INTO DeviceTelemetryReading VALUES(1,1,'Temperature',41.2999999999999971,'C','2026-11-30 00:00:00','2026-11-30 00:00:00','2026-11-30 00:00:00',1);
CREATE TABLE IF NOT EXISTS "EnergyConsumptions" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_EnergyConsumptions" PRIMARY KEY AUTOINCREMENT,
    "SmartHomeDeviceId" INTEGER NOT NULL,
    "PowerConsumptionKilowattHours" decimal(12,4) NOT NULL,
    "VoltageReading" decimal(10,4) NOT NULL,
    "CurrentReading" decimal(10,4) NOT NULL,
    "PowerFactorReading" decimal(8,4) NOT NULL,
    "FrequencyReading" decimal(8,2) NOT NULL,
    "CalculatedCostAmount" decimal(12,2) NOT NULL,
    "MeasurementTimestamp" TEXT NOT NULL,
    "EnergySource" INTEGER NOT NULL,
    "AppliedTariffRate" TEXT NULL,
    "CarbonFootprintGrams" decimal(8,4) NOT NULL,
    "PowerQualityIndicator" INTEGER NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL,
    CONSTRAINT "FK_EnergyConsumptions_SmartDevices_SmartHomeDeviceId" FOREIGN KEY ("SmartHomeDeviceId") REFERENCES "SmartDevices" ("Id") ON DELETE CASCADE
);
INSERT INTO EnergyConsumptions VALUES(1,1,1.23449999999999993,229.876499999999992,5.43210000000000015,0.987600000000000033,49.9799999999999968,0.149999999999999994,'2026-11-30 10:00:00',0,'standard',12.3455999999999992,1,'2026-11-30 10:00:00','2026-11-30 10:00:00',1);
INSERT INTO EnergyConsumptions VALUES(2,1,1.23449999999999993,229.876499999999992,5.43210000000000015,0.987600000000000033,49.9799999999999968,0.149999999999999994,'2026-11-30 10:00:00',0,'standard',12.3455999999999992,1,'2026-11-30 10:00:00','2026-11-30 10:00:00',1);
INSERT INTO EnergyConsumptions VALUES(3,1,99999999.9998999983,229.876499999999992,5.43210000000000015,0.987600000000000033,49.9799999999999968,9999999999.98999977,'2026-11-30 11:00:00.1234567',0,'standard',12.3455999999999992,1,'2026-11-30 11:00:00.1234567','2026-11-30 11:00:00.1234567',1);
INSERT INTO EnergyConsumptions VALUES(4,2,0.000100000000000000004,229.876499999999992,5.43210000000000015,0.987600000000000033,49.9799999999999968,0,'2026-11-30 12:00:00',1,NULL,12.3455999999999992,1,'2026-11-30 12:00:00','2026-11-30 12:00:00',1);
CREATE TABLE IF NOT EXISTS "MaintenanceRecords" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_MaintenanceRecords" PRIMARY KEY AUTOINCREMENT,
    "SmartHomeDeviceId" INTEGER NOT NULL,
    "MaintenanceDate" TEXT NOT NULL,
    "MaintenanceType" TEXT NOT NULL,
    "Description" TEXT NOT NULL,
    "PerformedBy" TEXT NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL,
    CONSTRAINT "FK_MaintenanceRecords_SmartDevices_SmartHomeDeviceId" FOREIGN KEY ("SmartHomeDeviceId") REFERENCES "SmartDevices" ("Id") ON DELETE CASCADE
);
INSERT INTO MaintenanceRecords VALUES(1,1,'2026-11-30 00:00:00','Filter','Replaced; 2 filters','Sam','2026-11-30 00:00:00','2026-11-30 00:00:00',1);
CREATE TABLE IF NOT EXISTS "SolarGenerations" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_SolarGenerations" PRIMARY KEY AUTOINCREMENT,
    "SmartHomeDeviceId" INTEGER NOT NULL,
    "PowerGeneratedKilowatts" decimal(12,4) NOT NULL,
    "EfficiencyPercentage" decimal(5,2) NOT NULL,
    "MeasurementTimestamp" TEXT NOT NULL,
    "TemperatureCelsius" decimal(8,2) NOT NULL,
    "IrradianceWattsPerSquareMeter" decimal(8,2) NOT NULL,
    "CreatedAt" TEXT NOT NULL,
    "UpdatedAt" TEXT NOT NULL,
    "IsActive" INTEGER NOT NULL,
    CONSTRAINT "FK_SolarGenerations_SmartDevices_SmartHomeDeviceId" FOREIGN KEY ("SmartHomeDeviceId") REFERENCES "SmartDevices" ("Id") ON DELETE CASCADE
);
INSERT INTO SolarGenerations VALUES(1,2,2.5,19.5,'2026-11-30 00:00:00',5.5,310.25,'2026-11-30 00:00:00','2026-11-30 00:00:00',1);
DELETE FROM sqlite_sequence;
INSERT INTO sqlite_sequence VALUES('Users',2);
INSERT INTO sqlite_sequence VALUES('EnergyOptimizationRules',1);
INSERT INTO sqlite_sequence VALUES('SmartDevices',2);
INSERT INTO sqlite_sequence VALUES('WeatherData',1);
INSERT INTO sqlite_sequence VALUES('AutomationRules',1);
INSERT INTO sqlite_sequence VALUES('BatteryStatuses',1);
INSERT INTO sqlite_sequence VALUES('DeviceAlerts',1);
INSERT INTO sqlite_sequence VALUES('DeviceTelemetryReading',1);
INSERT INTO sqlite_sequence VALUES('EnergyConsumptions',4);
INSERT INTO sqlite_sequence VALUES('MaintenanceRecords',1);
INSERT INTO sqlite_sequence VALUES('SolarGenerations',1);
CREATE INDEX "IX_AutomationRules_SmartHomeDeviceId" ON "AutomationRules" ("SmartHomeDeviceId");
CREATE INDEX "IX_BatteryStatuses_SmartHomeDeviceId" ON "BatteryStatuses" ("SmartHomeDeviceId");
CREATE INDEX "IX_DeviceAlerts_SmartHomeDeviceId_CreatedAt" ON "DeviceAlerts" ("SmartHomeDeviceId", "CreatedAt");
CREATE INDEX "IX_DeviceTelemetryReading_SmartHomeDeviceId" ON "DeviceTelemetryReading" ("SmartHomeDeviceId");
CREATE INDEX "IX_EnergyConsumptions_SmartHomeDeviceId_MeasurementTimestamp" ON "EnergyConsumptions" ("SmartHomeDeviceId", "MeasurementTimestamp");
CREATE INDEX "IX_MaintenanceRecords_SmartHomeDeviceId" ON "MaintenanceRecords" ("SmartHomeDeviceId");
CREATE UNIQUE INDEX "IX_SmartDevices_UniqueDeviceIdentifier" ON "SmartDevices" ("UniqueDeviceIdentifier");
CREATE INDEX "IX_SolarGenerations_SmartHomeDeviceId" ON "SolarGenerations" ("SmartHomeDeviceId");
CREATE UNIQUE INDEX "IX_Users_Email" ON "Users" ("Email");
CREATE UNIQUE INDEX "IX_Users_Username" ON "Users" ("Username");
CREATE INDEX "IX_WeatherData_RecordedAt" ON "WeatherData" ("RecordedAt");
COMMIT;
