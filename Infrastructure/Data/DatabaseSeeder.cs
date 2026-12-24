using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.DTOs;
using Microsoft.Extensions.Hosting;
using BCrypt.Net;

namespace NexusHome.IoT.Infrastructure.Data;

public static class DatabaseSeeder
{
    public static async Task SeedAsync(
        SmartHomeDbContext context, 
        IServiceProvider serviceProvider, 
        ILogger logger,
        IHostEnvironment environment)
    {
        try
        {
            logger.LogInformation("Starting database seeding for environment: {Environment}", environment.EnvironmentName);

            // Demo data would sit alongside real devices anywhere else.
            if (environment.IsDevelopment())
            {
                if (!context.SmartDevices.Any())
                {
                    await SeedDemoDevicesAsync(context, logger);
                }

                if (!context.AutomationRules.Any())
                {
                    await SeedDemoAutomationRulesAsync(context, logger);
                }
            }

            // Only an empty table is bootstrapped, so InitialAdmin settings left
            // behind after the first start cannot add or change an account.
            if (!context.Users.Any())
            {
                AddInitialAdministrator(context, serviceProvider.GetRequiredService<IConfiguration>(), environment, logger);
            }

            await context.SaveChangesAsync();
            logger.LogInformation("Database seeding completed successfully");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error occurred while seeding database");
            throw;
        }
    }

    private static async Task SeedDemoDevicesAsync(SmartHomeDbContext context, ILogger logger)
    {
        var baseTimestamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var demoDevices = new[]
        {
            new SmartHomeDevice
            {
                UniqueDeviceIdentifier = "smart-thermostat-01",
                DeviceFriendlyName = "Living Room Thermostat",
                DeviceType = DeviceCategory.Thermostat,
                PhysicalLocation = "Living Room",
                IsCurrentlyOnline = true,
                IsActive = true,
                ManufacturerName = "NexusHome",
                ModelNumber = "TH-2000",
                FirmwareVersion = "2.1.0",
                LastCommunicationTime = baseTimestamp,
                CurrentPowerConsumption = 150
            },
            new SmartHomeDevice
            {
                UniqueDeviceIdentifier = "smart-light-01",
                DeviceFriendlyName = "Kitchen Smart Light",
                DeviceType = DeviceCategory.Lighting,
                PhysicalLocation = "Kitchen",
                IsCurrentlyOnline = true,
                IsActive = true,
                ManufacturerName = "LumiTech",
                ModelNumber = "LT-BULB-V2",
                FirmwareVersion = "1.5.2",
                LastCommunicationTime = baseTimestamp,
                CurrentPowerConsumption = 12
            },
            new SmartHomeDevice
            {
                UniqueDeviceIdentifier = "smart-plug-01",
                DeviceFriendlyName = "Bedroom Smart Plug",
                DeviceType = DeviceCategory.SmartPlug,
                PhysicalLocation = "Bedroom",
                IsCurrentlyOnline = true,
                IsActive = true,
                ManufacturerName = "PowerGuard",
                ModelNumber = "PG-100",
                FirmwareVersion = "1.0.4",
                LastCommunicationTime = baseTimestamp,
                CurrentPowerConsumption = 0
            },
            new SmartHomeDevice
            {
                UniqueDeviceIdentifier = "motion-sensor-01",
                DeviceFriendlyName = "Garage Motion Sensor",
                DeviceType = DeviceCategory.Sensor,
                PhysicalLocation = "Garage",
                IsCurrentlyOnline = true,
                IsActive = true,
                ManufacturerName = "SecureSense",
                ModelNumber = "MSS-500",
                FirmwareVersion = "3.2.1",
                LastCommunicationTime = baseTimestamp,
                CurrentPowerConsumption = 0.5m
            },
            new SmartHomeDevice
            {
                UniqueDeviceIdentifier = "energy-monitor-01",
                DeviceFriendlyName = "Main Power Monitor",
                DeviceType = DeviceCategory.EnergyMeter,
                PhysicalLocation = "Electrical Panel",
                IsCurrentlyOnline = true,
                IsActive = true,
                ManufacturerName = "VoltMaster",
                ModelNumber = "VM-3000",
                FirmwareVersion = "4.0.0",
                LastCommunicationTime = baseTimestamp,
                CurrentPowerConsumption = 1250
            }
        };

        context.SmartDevices.AddRange(demoDevices);
        logger.LogInformation("Added {Count} demo devices", demoDevices.Length);
        
        await context.SaveChangesAsync();

        // Add deterministic sample energy readings
        var energyReadings = new List<DeviceEnergyConsumption>();
        var startDate = baseTimestamp.AddDays(-7);

        foreach (var device in demoDevices.Where(d => d.DeviceType != DeviceCategory.Sensor))
        {
            for (int i = 0; i < 168; i++) // 7 days * 24 hours
            {
                var timestamp = startDate.AddHours(i);
                var basePower = device.DeviceType switch
                {
                    DeviceCategory.Thermostat => 150m,
                    DeviceCategory.Lighting => 12m,
                    DeviceCategory.SmartPlug => 50m,
                    DeviceCategory.EnergyMeter => 1200m,
                    _ => 25m
                };

                // Deterministic variation based on hour
                var hourVariation = (i % 24) * 0.5m;
                var power = basePower + hourVariation;

                energyReadings.Add(new DeviceEnergyConsumption
                {
                    SmartHomeDeviceId = device.Id,
                    PowerConsumptionKilowattHours = power / 1000m,
                    VoltageReading = 220m,
                    CurrentReading = power / 220m,
                    FrequencyReading = 50m,
                    PowerFactorReading = 0.95m,
                    MeasurementTimestamp = timestamp,
                    IntervalEnd = timestamp.AddHours(1),
                    CostEstimate = (power / 1000m) * 0.12m
                });
            }
        }

        context.EnergyConsumptions.AddRange(energyReadings);
        logger.LogInformation("Added {Count} deterministic energy readings", energyReadings.Count);
    }

    private static async Task SeedDemoAutomationRulesAsync(SmartHomeDbContext context, ILogger logger)
    {
        var baseTimestamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Free text, as earlier versions stored rules. They are shown as not runnable: a rule for a demo
        // device could not run either, because its readings are simulated.
        var demoRules = new[]
        {
            new IntelligentAutomationRule
            {
                Name = "Evening Lights On",
                Details = new RuleDetails { Description = "Turn on lights when it gets dark" },
                Condition = "Time == Sunset",
                Action = "TurnOn Lights",
                IsActive = true,
                Priority = 1,
                CreatedAt = baseTimestamp
            },
            new IntelligentAutomationRule
            {
                Name = "Motion Detected Security",
                Details = new RuleDetails { Description = "Send notification when motion detected" },
                Condition = "Motion == Detected",
                Action = "Notify User",
                IsActive = true,
                Priority = 2,
                CreatedAt = baseTimestamp
            },
            new IntelligentAutomationRule
            {
                Name = "Energy Saving Mode",
                Details = new RuleDetails { Description = "Reduce power consumption during peak hours" },
                Condition = "Time >= 14:00 AND Time <= 18:00",
                Action = "Optimize Energy",
                IsActive = true,
                Priority = 3,
                CreatedAt = baseTimestamp
            }
        };

        context.AutomationRules.AddRange(demoRules);
        logger.LogInformation("Added {Count} demo automation rules", demoRules.Length);
    }

    private static void AddInitialAdministrator(
        SmartHomeDbContext context, IConfiguration configuration, IHostEnvironment environment, ILogger logger)
    {
        var settings = configuration.GetSection("InitialAdmin");
        var password = settings["Password"];

        if (string.IsNullOrWhiteSpace(password))
        {
            if (!environment.IsDevelopment())
            {
                logger.LogWarning(
                    "No user accounts exist, so nobody can sign in. Set InitialAdmin__Password and restart; see SETUP.md");
                return;
            }

            // Public demo credential, documented in SETUP.md.
            password = "Admin123!";
            logger.LogWarning("Creating the public demo administrator. Never expose this environment to a network");
        }
        else if (password.Length < ChangePasswordRequestDto.MinimumPasswordLength || !new PasswordBytesAttribute().IsValid(password))
        {
            logger.LogError(
                "InitialAdmin__Password must have at least {MinimumLength} characters and at most {MaximumBytes} bytes in UTF-8. No account was created",
                ChangePasswordRequestDto.MinimumPasswordLength, PasswordBytesAttribute.Maximum);
            return;
        }

        context.Users.Add(new User
        {
            Username = ValueOrDefault(settings["Username"], "admin"),
            Email = ValueOrDefault(settings["Email"], "admin@nexushome.local"),
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(password, workFactor: 12),
            Role = "Administrator",
            CreatedAt = DateTime.UtcNow,
            IsActive = true
        });
        logger.LogInformation("Creating the initial administrator account");
    }

    private static string ValueOrDefault(string? value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;
}
