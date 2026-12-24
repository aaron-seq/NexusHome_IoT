using System.Globalization;

namespace NexusHome.Web.Services;

/// <summary>Turns values from the API into text for people.</summary>
public static class Show
{
    // Numbers and names of DeviceCategory in the API. Several names share a number there, and
    // either can come back.
    // ponytail: a copy of the server's list, serve it from the API if it starts to change
    private static readonly (int Number, string Label, string[] Names)[] Kinds =
    [
        (0, "Climate", ["ClimateControl", "Thermostat"]),
        (1, "Light", ["LightingSystem", "Lighting"]),
        (2, "Switch", ["ElectricalSwitch"]),
        (7, "Plug", ["SmartOutlet", "SmartPlug"]),
        (8, "Motion sensor", ["MotionDetector", "Sensor"]),
        (9, "Door sensor", ["DoorAccessSensor"]),
        (10, "Window sensor", ["WindowSecuritySensor"]),
        (11, "Lock", ["SmartLockSystem"]),
        (12, "Camera", ["SecurityCameraSystem", "Security"]),
        (13, "Voice assistant", ["VoiceAssistantDevice"]),
        (14, "Air conditioner", ["AirConditioningUnit"]),
        (15, "Water heater", ["WaterHeatingSystem"]),
        (21, "Heat pump", ["HeatPumpSystem"]),
        (16, "Fridge or freezer", ["RefrigerationAppliance"]),
        (17, "Washing machine", ["LaundryWashingMachine"]),
        (18, "Tumble dryer", ["ClothesDryingMachine"]),
        (19, "Dishwasher", ["DishwashingAppliance"]),
        (20, "Car charger", ["ElectricVehicleCharger"]),
        (22, "Electricity meter", ["ElectricityMeterDevice", "EnergyMeter"]),
        (3, "Energy monitor", ["EnergyMonitoring"]),
        (4, "Solar panels", ["SolarPanelSystem"]),
        (5, "Solar inverter", ["SolarInverterUnit"]),
        (6, "Home battery", ["BatteryStorageSystem"]),
        (23, "Weather station", ["WeatherMonitoringStation"]),
        (24, "Other", ["GenericIotDevice"])
    ];

    public static IEnumerable<(int Number, string Label)> DeviceKinds => Kinds.Select(kind => (kind.Number, kind.Label));

    public static string Kind(Device device) => Kinds.FirstOrDefault(kind => kind.Names?.Contains(device.Type) == true).Label ?? device.Type;

    /// <summary>A meter can measure the same power as the devices behind it.</summary>
    public static string? MeterNote(IEnumerable<Device> devices)
    {
        var meters = devices.Where(device => Kind(device) is "Electricity meter" or "Energy monitor").Select(device => device.Name).ToList();
        return meters.Count == 0
            ? null
            : $"Totals include {string.Join(" and ", meters)}. A meter that measures the whole home counts the other devices a second time.";
    }

    public static string Energy(decimal kilowattHours) =>
        kilowattHours is > 0 and < 0.1m ? $"{kilowattHours * 1000:0.##} Wh" : $"{kilowattHours:N2} kWh";

    public static string Power(decimal watts) => watts >= 1000 ? $"{watts / 1000:N2} kW" : $"{watts:0.#} W";

    public static string Offline(Device device) =>
        device.LastSeen is { } lastSeen ? $"Offline, last seen {Ago(lastSeen)}" : "Has not reported yet";

    public static string Ago(DateTime utc)
    {
        var age = DateTime.UtcNow - utc;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours} h ago"
            : age.TotalDays < 2 ? "yesterday"
            : age.TotalDays < 60 ? $"{(int)age.TotalDays} days ago"
            : $"on {utc.ToLocalTime():d MMM yyyy}";
    }

    /// <summary>When the API's day starts for this browser, or null when it starts at midnight here too.</summary>
    public static string? UtcDayNote()
    {
        var start = DateTime.UtcNow.Date.ToLocalTime();
        return start.TimeOfDay == TimeSpan.Zero ? null : $"Days run from {start:HH:mm} to {start:HH:mm} your time, which is midnight UTC.";
    }

    /// <summary>A condition such as "Time >= 14:00 AND Time &lt;= 18:00" in words.</summary>
    public static string Condition(string condition) => condition
        .Replace(" == ", " is ").Replace(" != ", " is not ")
        .Replace(" >= ", " is at least ").Replace(" <= ", " is at most ")
        .Replace(" > ", " is above ").Replace(" < ", " is below ")
        .Replace(" AND ", " and ").Replace(" OR ", " or ");

    /// <summary>A share from 0 to 1 as a CSS number, which always has a decimal point.</summary>
    public static string Css(decimal share) => share.ToString("0.####", CultureInfo.InvariantCulture);
}
