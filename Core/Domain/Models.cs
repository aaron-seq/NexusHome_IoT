using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace NexusHome.IoT.Core.Domain;

public abstract class BaseEntity
{
    [Key]
    public int Id { get; set; }
    
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    
    public bool IsActive { get; set; } = true;
}

public abstract class AuditableEntity : BaseEntity
{
    [StringLength(100)]
    public string? CreatedByUserId { get; set; }
    
    [StringLength(100)]
    public string? ModifiedByUserId { get; set; }
    
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// A registered device. <see cref="BaseEntity.IsActive"/> is false once it is deleted and says
/// nothing about on or off; that is <see cref="IsSwitchedOn"/>.
/// </summary>
public class SmartHomeDevice : AuditableEntity
{
    [Required]
    [StringLength(100)]
    [RegularExpression("[^+#]*", ErrorMessage = "UniqueDeviceIdentifier cannot contain + or #, which are MQTT wildcards.")]
    public string UniqueDeviceIdentifier { get; set; } = string.Empty;
    
    [Required]
    [StringLength(200)]
    public string DeviceFriendlyName { get; set; } = string.Empty;
    
    [StringLength(1000)]
    public string? DeviceDescription { get; set; }
    
    [Required]
    [EnumDataType(typeof(DeviceCategory), ErrorMessage = "The device category is not known.")]
    public DeviceCategory DeviceType { get; set; }
    
    [Required]
    [StringLength(100)]
    public string ManufacturerName { get; set; } = string.Empty;
    
    [StringLength(100)]
    public string ModelNumber { get; set; } = string.Empty;
    
    [StringLength(50)]
    public string FirmwareVersionNumber { get; set; } = string.Empty;
    
    public CommunicationProtocol ConnectionProtocol { get; set; }
    
    public DeviceOperationalStatus CurrentStatus { get; set; }
    
    [StringLength(200)]
    public string? PhysicalLocation { get; set; }
    
    [StringLength(100)]
    public string? RoomAssignment { get; set; }
    
    [Range(0d, 100_000d)] // Integer bounds would round the value first.
    [Column(TypeName = "decimal(10,2)")]
    public decimal MaximumPowerRating { get; set; }
    
    [Column(TypeName = "decimal(10,4)")]
    public decimal CurrentPowerConsumption { get; set; }
    
    public bool IsCurrentlyOnline { get; set; }
    
    /// <summary>Says nothing while <see cref="IsCurrentlyOnline"/> is false, because the column cannot be empty.</summary>
    [JsonIgnore]
    public DateTime LastCommunicationTime { get; set; } = DateTime.UtcNow;

    /// <summary>When the device last reported, for the API. Missing until its first report.</summary>
    [NotMapped]
    [JsonPropertyName("lastCommunicationTime")]
    public DateTime? LastReport { get; set; }
    
    [StringLength(300)]
    public string? MqttTopicPath { get; set; }
    
    public string? DeviceConfigurationJson { get; set; }
    
    public string? AdditionalMetadataJson { get; set; }
    
    [Column(TypeName = "decimal(8,2)")]
    public decimal OperatingTemperature { get; set; }
    
    [Column(TypeName = "decimal(5,2)")]
    public decimal BatteryLevel { get; set; }
    
    public DeviceSecurityStatus SecurityStatus { get; set; } = DeviceSecurityStatus.Secure;
    
    public int NetworkSignalStrength { get; set; }
    
    public DateTime? NextScheduledMaintenance { get; set; }
    
    // Navigation Properties
    public virtual ICollection<DeviceEnergyConsumption> EnergyConsumptionHistory { get; set; } = new List<DeviceEnergyConsumption>();
    
    public virtual ICollection<DeviceMaintenanceRecord> MaintenanceHistory { get; set; } = new List<DeviceMaintenanceRecord>();
    
    public virtual ICollection<DeviceAlert> GeneratedAlerts { get; set; } = new List<DeviceAlert>();
    
    public virtual ICollection<IntelligentAutomationRule> AssociatedAutomationRules { get; set; } = new List<IntelligentAutomationRule>();
    
    public virtual ICollection<DeviceTelemetryReading> TelemetryReadings { get; set; } = new List<DeviceTelemetryReading>();

    [NotMapped]
    [JsonIgnore]
    public bool IsSwitchedOn => CurrentStatus == DeviceOperationalStatus.ActiveAndRunning;

    /// <summary>
    /// <see cref="DeviceType"/> by name. An unknown name becomes a value that fails validation.
    /// </summary>
    [NotMapped]
    public string DeviceCategory
    {
        get => DeviceType.ToString();
        set => DeviceType = Enum.TryParse<DeviceCategory>(value, ignoreCase: true, out var result) ? result : (DeviceCategory)(-1);
    }

    // Backward-compatible alias properties
    [NotMapped]
    public string FirmwareVersion 
    { 
        get => FirmwareVersionNumber; 
        set => FirmwareVersionNumber = value; 
    }

    [NotMapped]
    public string CommunicationProtocol 
    { 
        get => ConnectionProtocol.ToString(); 
        set => ConnectionProtocol = Enum.TryParse<CommunicationProtocol>(value, out var result) ? result : Domain.CommunicationProtocol.WiFiConnection; 
    }

    [NotMapped]
    public decimal MaximumPowerRatingWatts 
    { 
        get => MaximumPowerRating; 
        set => MaximumPowerRating = value; 
    }
}

public enum DeviceCategory
{
    ClimateControl,
    LightingSystem,
    ElectricalSwitch,
    EnergyMonitoring,
    SolarPanelSystem,
    SolarInverterUnit,
    BatteryStorageSystem,
    SmartOutlet,
    MotionDetector,
    DoorAccessSensor,
    WindowSecuritySensor,
    SmartLockSystem,
    SecurityCameraSystem,
    VoiceAssistantDevice,
    AirConditioningUnit,
    WaterHeatingSystem,
    RefrigerationAppliance,
    LaundryWashingMachine,
    ClothesDryingMachine,
    DishwashingAppliance,
    ElectricVehicleCharger,
    HeatPumpSystem,
    ElectricityMeterDevice,
    WeatherMonitoringStation,
    GenericIotDevice,
    // Backward-compatible aliases
    Thermostat = ClimateControl,
    Lighting = LightingSystem,
    SmartPlug = SmartOutlet,
    Sensor = MotionDetector,
    EnergyMeter = ElectricityMeterDevice,
    Security = SecurityCameraSystem
}

public enum CommunicationProtocol
{
    MatterProtocol,
    ZigbeeMesh,
    ZWaveNetwork,
    WiFiConnection,
    BluetoothConnection,
    ThreadNetwork,
    ModbusCommunication,
    BacNetProtocol,
    KnxBusSystem,
    LoRaWideAreaNetwork,
    SunSpecProtocol,
    MqttMessaging
}

public enum DeviceOperationalStatus
{
    ActiveAndRunning,
    InactiveOrIdle,
    UnderMaintenance,
    ErrorState,
    OfflineDisconnected,
    StandbyMode,
    ConfigurationMode,
    // Backward-compatible aliases
    Normal = ActiveAndRunning,
    Offline = OfflineDisconnected
}

public enum DeviceSecurityStatus
{
    Secure,
    PendingUpdate,
    VulnerabilityDetected,
    CompromisedSecurity,
    UnknownStatus
}

public class DeviceEnergyConsumption : BaseEntity
{
    public int SmartHomeDeviceId { get; set; }
    
    [Column(TypeName = "decimal(18,10)")]
    public decimal PowerConsumptionKilowattHours { get; set; }
    
    [Column(TypeName = "decimal(10,4)")]
    public decimal VoltageReading { get; set; }
    
    [Column(TypeName = "decimal(10,4)")]
    public decimal CurrentReading { get; set; }
    
    [Column(TypeName = "decimal(8,4)")]
    public decimal PowerFactorReading { get; set; }
    
    [Column(TypeName = "decimal(8,2)")]
    public decimal FrequencyReading { get; set; }
    
    /// <summary>
    /// Only earlier versions used it: reports multiply the energy by the price that is set now.
    /// The column stays, because removing one copies the whole table on SQLite.
    /// </summary>
    [Column(TypeName = "decimal(18,8)")]
    public decimal CalculatedCostAmount { get; set; }
    
    /// <summary>
    /// UTC start of the measured interval. For a legacy reading, when it arrived.
    /// </summary>
    public DateTime MeasurementTimestamp { get; set; }
    
    /// <summary>
    /// UTC end of the measured interval. Null marks a legacy reading: its energy was
    /// stored as if its power had lasted an hour, however often the device reported.
    /// </summary>
    public DateTime? IntervalEnd { get; set; }
    
    public EnergySourceType EnergySource { get; set; }
    
    [StringLength(100)]
    public string? AppliedTariffRate { get; set; }
    
    [Column(TypeName = "decimal(8,4)")]
    public decimal CarbonFootprintGrams { get; set; }
    
    public EnergyQuality PowerQualityIndicator { get; set; } = EnergyQuality.Normal;
    
    // Navigation Properties
    public virtual SmartHomeDevice SmartHomeDevice { get; set; } = null!;

    // Backward-compatible alias properties
    [NotMapped]
    public SmartHomeDevice Device 
    { 
        get => SmartHomeDevice; 
        set => SmartHomeDevice = value; 
    }
}

public enum EnergySourceType
{
    ElectricGrid,
    SolarGeneration,
    BatteryStorage,
    WindGeneration,
    GeothermalGeneration,
    HydroGeneration,
    AlternativeSource
}

public enum EnergyQuality
{
    Excellent,
    Normal,
    BelowAverage,
    Poor,
    Critical
}
