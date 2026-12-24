using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NexusHome.IoT.Core.Domain;

namespace NexusHome.IoT.Infrastructure.Data
{
    /// <summary>
    /// Entity Framework context for the NexusHome smart home platform.
    /// </summary>
    public class SmartHomeDbContext : DbContext
    {
        public SmartHomeDbContext(DbContextOptions<SmartHomeDbContext> options) : base(options)
        {
        }

        /// <summary>For <see cref="SqliteSmartHomeDbContext"/>, whose options have its own type.</summary>
        protected SmartHomeDbContext(DbContextOptions options) : base(options)
        {
        }

        public DbSet<SmartHomeDevice> SmartDevices => Set<SmartHomeDevice>();
        public DbSet<DeviceEnergyConsumption> EnergyConsumptions => Set<DeviceEnergyConsumption>();
        public DbSet<DeviceMaintenanceRecord> MaintenanceRecords => Set<DeviceMaintenanceRecord>();
        public DbSet<DeviceAlert> DeviceAlerts => Set<DeviceAlert>();
        public DbSet<User> Users => Set<User>();
        public DbSet<UserSession> UserSessions => Set<UserSession>();
        public DbSet<WeatherData> WeatherData => Set<WeatherData>();
        public DbSet<SolarGeneration> SolarGenerations => Set<SolarGeneration>();
        public DbSet<BatteryStatus> BatteryStatuses => Set<BatteryStatus>();
        public DbSet<IntelligentAutomationRule> AutomationRules => Set<IntelligentAutomationRule>();
        public DbSet<EnergyOptimizationRule> EnergyOptimizationRules => Set<EnergyOptimizationRule>();

        protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
            configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<User>(entity =>
            {
                // Logins look users up by name, and duplicates would make the
                // lookup ambiguous.
                entity.HasIndex(user => user.Username).IsUnique();
                entity.HasIndex(user => user.Email).IsUnique();
            });

            modelBuilder.Entity<SmartHomeDevice>(entity =>
            {
                entity.HasIndex(device => device.UniqueDeviceIdentifier).IsUnique();

                // An update fails if the device was deleted or brought back since it was read, so of two
                // requests that bring the same device back only one succeeds.
                entity.Property(device => device.IsActive).IsConcurrencyToken();
            });

            // Device history and alert queries are time-ranged per device,
            // so index the pair rather than the columns separately.
            modelBuilder.Entity<DeviceEnergyConsumption>(entity =>
            {
                entity.HasIndex(reading => new { reading.SmartHomeDeviceId, reading.MeasurementTimestamp });

                // A retry cannot store the same interval twice. Legacy readings may share a timestamp.
                entity.HasIndex(reading => new { reading.SmartHomeDeviceId, reading.MeasurementTimestamp },
                        "IX_EnergyConsumptions_MeasuredInterval")
                    .IsUnique()
                    .HasFilter("[IntervalEnd] IS NOT NULL");

                // The energy reports cover all devices. With these columns SQL Server answers them from the
                // index alone; without, it reads the whole table for all but the shortest periods.
                entity.HasIndex(reading => reading.MeasurementTimestamp)
                    .IncludeProperties(reading => new
                    {
                        reading.SmartHomeDeviceId,
                        reading.PowerConsumptionKilowattHours,
                        reading.CalculatedCostAmount,
                        reading.IntervalEnd
                    });
            });

            modelBuilder.Entity<DeviceAlert>(entity =>
            {
                entity.HasIndex(alert => new { alert.SmartHomeDeviceId, alert.CreatedAt });
            });

            // Every other decimal carries precision via data annotations. Without
            // these two the provider falls back to decimal(18,2), which records
            // the intent by accident rather than on purpose.
            modelBuilder.Entity<WeatherData>(entity =>
            {
                entity.Property(weather => weather.Temperature).HasPrecision(5, 2);
                entity.Property(weather => weather.Humidity).HasPrecision(5, 2);
                entity.HasIndex(weather => weather.RecordedAt);
            });

            ConfigureSqliteDecimalSupport(modelBuilder);
        }

        /// <summary>
        /// Every stored time is UTC, but the databases return it without a kind. JSON would
        /// then leave out the Z, and clients would read it as local time.
        /// </summary>
        private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
            value => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value,
            value => DateTime.SpecifyKind(value, DateTimeKind.Utc));

        /// <summary>
        /// SQLite has no native decimal type and refuses to translate aggregate
        /// operators such as Sum over decimal columns. Storing them as double
        /// keeps the local development provider usable while SQL Server keeps
        /// exact decimal semantics.
        /// </summary>
        private void ConfigureSqliteDecimalSupport(ModelBuilder modelBuilder)
        {
            if (!Database.IsSqlite())
            {
                return;
            }

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var property in entityType.GetProperties())
                {
                    if (property.ClrType == typeof(decimal))
                    {
                        property.SetValueConverter(new ValueConverter<decimal, double>(
                            value => (double)value,
                            value => (decimal)value));
                    }
                    else if (property.ClrType == typeof(decimal?))
                    {
                        property.SetValueConverter(new ValueConverter<decimal?, double?>(
                            value => value.HasValue ? (double)value.Value : null,
                            value => value.HasValue ? (decimal)value.Value : null));
                    }
                    else
                    {
                        continue;
                    }

                    // SQLite ignores the precision of a column type. Without one here, a
                    // change of precision for SQL Server is no change on SQLite.
                    if (property.FindAnnotation(RelationalAnnotationNames.ColumnType) != null)
                    {
                        property.SetColumnType("decimal");
                    }
                }
            }
        }
    }
}
