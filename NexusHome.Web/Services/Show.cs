using System.Globalization;
using Microsoft.JSInterop;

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

    private static readonly string[] MakesOrStoresPower = ["Solar panels", "Solar inverter", "Home battery"];

    /// <summary>For new devices. NexusHome cannot add up yet what a home makes or stores.</summary>
    public static IEnumerable<(int Number, string Label)> DeviceKinds =>
        Kinds.Where(kind => !MakesOrStoresPower.Contains(kind.Label)).Select(kind => (kind.Number, kind.Label));

    public static string Kind(Device device) => Kinds.FirstOrDefault(kind => kind.Names?.Contains(device.Type) == true).Label ?? device.Type;

    // What only measures or makes power, and locks, which nobody should open by guessing what "off" does.
    private static readonly string[] WithoutSwitch =
    [
        "Motion sensor", "Door sensor", "Window sensor", "Lock", "Electricity meter", "Energy monitor", "Weather station",
        .. MakesOrStoresPower
    ];

    public static bool CanSwitch(Device device) => !WithoutSwitch.Contains(Kind(device));

    public static string State(Device device) =>
        !device.IsOnline ? "Offline" : !CanSwitch(device) ? "" : device.IsActive ? "On" : "Off";

    /// <summary>A meter measures what the other devices use a second time, so no total includes it.</summary>
    public static bool IsMeter(Device device) => Kind(device) == "Electricity meter";

    /// <summary>Whether its power counts as use.</summary>
    public static bool UsesPower(Device device) => !IsMeter(device) && !MakesOrStoresPower.Contains(Kind(device));

    public static string? MonitorNote(IEnumerable<Device> devices)
    {
        var monitors = devices.Where(device => Kind(device) == "Energy monitor").Select(device => device.Name).ToList();
        return monitors.Count == 0
            ? null
            : $"Totals include {string.Join(" and ", monitors)}. What it measures for other devices here counts twice.";
    }

    /// <summary>What an alert is about, in local time.</summary>
    public static string Reason(Alert alert) =>
        alert.Type == "DeviceOffline" ? $"Stopped reporting {Moment(alert.CreatedAt)}" : alert.Message;

    private static string Moment(DateTime utc)
    {
        var here = utc.ToLocalTime();
        return here.Date == DateTime.Today ? $"at {here:HH:mm}" : $"on {here:d MMM yyyy} at {here:HH:mm}";
    }

    public static string Energy(decimal kilowattHours) =>
        kilowattHours < 0.1m ? $"{kilowattHours * 1000:0.##} Wh" : $"{kilowattHours:N2} kWh";

    /// <summary>In the browser's language, because only the browser knows how each currency is written.</summary>
    /// <param name="exact">With all decimals, for a price.</param>
    public static string Money(IJSRuntime js, decimal amount, string currency, bool exact = false) =>
        ((IJSInProcessRuntime)js).Invoke<string>("nexusHome.money", amount, currency, exact);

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

    /// <summary>A condition such as "Time >= 14:00 AND Time &lt;= 18:00" in words.</summary>
    public static string Condition(string condition) => condition
        .Replace(" == ", " is ").Replace(" != ", " is not ")
        .Replace(" >= ", " is at least ").Replace(" <= ", " is at most ")
        .Replace(" > ", " is above ").Replace(" < ", " is below ")
        .Replace(" AND ", " and ").Replace(" OR ", " or ");

    /// <summary>A share from 0 to 1 as a CSS number, which always has a decimal point.</summary>
    public static string Css(decimal share) => share.ToString("0.####", CultureInfo.InvariantCulture);
}
