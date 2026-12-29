using System.Text.Json;

namespace NexusHome.Web.Services;

/// <summary>The API routes that the pages use.</summary>
public sealed class ApiClient(Session session)
{
    public Task<List<Device>> GetDevicesAsync() => session.SendAsync<List<Device>>(HttpMethod.Get, "api/Device");

    /// <summary>Tells the device to take a state and returns the one that the API then holds.</summary>
    public async Task<bool> SwitchDeviceAsync(string deviceId, bool on) =>
        (await session.SendAsync<Toggled>(HttpMethod.Post, $"api/Device/{Uri.EscapeDataString(deviceId)}/toggle?on={(on ? "true" : "false")}")).IsActive;

    /// <summary>Returns the number of the new device.</summary>
    public async Task<int> AddDeviceAsync(string id, string name, int type, string? room, string? manufacturer, string? model) =>
        (await session.SendAsync<JsonElement>(HttpMethod.Post, "api/v1/SmartDevices", new
        {
            uniqueDeviceIdentifier = id,
            deviceFriendlyName = name,
            deviceType = type,
            physicalLocation = room,
            manufacturerName = manufacturer ?? "",
            modelNumber = model ?? ""
        })).GetProperty("id").GetInt32();

    public Task<List<Reading>> GetReadingsAsync(string deviceId, DateTime from) =>
        session.SendAsync<List<Reading>>(HttpMethod.Get, $"api/Device/{Uri.EscapeDataString(deviceId)}/energy?from={from:O}");

    public Task<CostReport> GetCostAsync(Period period) =>
        session.SendAsync<CostReport>(HttpMethod.Get, $"api/Energy/cost?{Query(period)}&timeZone={Uri.EscapeDataString(TimeZoneInfo.Local.Id)}");

    public Task<ConsumptionReport> GetConsumptionAsync(Period period) =>
        session.SendAsync<ConsumptionReport>(HttpMethod.Get, $"api/Energy/consumption?{Query(period)}");

    public Task<Forecast> GetForecastAsync() => session.SendAsync<Forecast>(HttpMethod.Get, "api/Energy/forecast?hours=24");

    public Task<List<Rule>> GetRulesAsync() => session.SendAsync<List<Rule>>(HttpMethod.Get, "api/Automation/rules");

    public Task AddRuleAsync(string name, PowerTrigger trigger) =>
        session.SendWithoutAnswerAsync(HttpMethod.Post, "api/Automation/rules", new { name, trigger });

    public Task ChangeRuleAsync(int id, string name, PowerTrigger trigger) =>
        session.SendWithoutAnswerAsync(HttpMethod.Put, $"api/Automation/rules/{id}", new { name, trigger });

    public Task EnableRuleAsync(int id, bool isEnabled) =>
        session.SendWithoutAnswerAsync(HttpMethod.Put, $"api/Automation/rules/{id}", new { isEnabled });

    public Task DeleteRuleAsync(int id) => session.SendWithoutAnswerAsync(HttpMethod.Delete, $"api/Automation/rules/{id}");

    /// <summary>The newest alerts that are open, or that someone marked as seen.</summary>
    public Task<AlertPage> GetAlertsAsync(bool seen, int count) =>
        session.SendAsync<AlertPage>(HttpMethod.Get, $"api/v1/Alerts?acknowledged={(seen ? "true" : "false")}&pageNumber=1&pageSize={count}");

    public Task MarkAlertAsSeenAsync(int id) => session.SendWithoutAnswerAsync(HttpMethod.Post, $"api/v1/Alerts/{id}/acknowledge");

    public Task<List<HouseholdAccount>> GetAccountsAsync() => session.SendAsync<List<HouseholdAccount>>(HttpMethod.Get, "api/v1/Accounts");

    public Task AddAccountAsync(string username, string temporaryPassword, string role) =>
        session.SendWithoutAnswerAsync(HttpMethod.Post, "api/v1/Accounts", new { username, temporaryPassword, role });

    public Task EnableAccountAsync(int id, bool isActive) =>
        session.SendWithoutAnswerAsync(HttpMethod.Patch, $"api/v1/Accounts/{id}", new { isActive });

    public Task ChangeRoleAsync(int id, string role) =>
        session.SendWithoutAnswerAsync(HttpMethod.Patch, $"api/v1/Accounts/{id}", new { role });

    private static string Query(Period period) => $"from={Start(period.From)}&to={Start(period.To.AddDays(1))}";

    private static string Start(DateOnly day)
    {
        var midnight = day.ToDateTime(TimeOnly.MinValue);
        // Where the clocks go back to midnight, it comes twice, and the day starts at the first.
        var start = TimeZoneInfo.Local.IsAmbiguousTime(midnight)
            ? midnight - TimeZoneInfo.Local.GetAmbiguousTimeOffsets(midnight).Max()
            : midnight.ToUniversalTime();
        return $"{start:s}Z";
    }

    private sealed record Toggled(bool IsActive);
}

public sealed class Device
{
    public int Id { get; set; }
    public string DeviceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Location { get; set; }
    public bool IsOnline { get; set; }
    public bool IsActive { get; set; }

    /// <summary>In watts, as last reported.</summary>
    public decimal PowerConsumption { get; set; }

    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? FirmwareVersion { get; set; }

    /// <summary>Null until the first report.</summary>
    public DateTime? LastSeen { get; set; }

    public string Room => string.IsNullOrWhiteSpace(Location) ? "No room" : Location;
}

public sealed record Alert(
    int Id, string DeviceId, string DeviceName, string Type, string Severity, string Message, DateTime CreatedAt, bool IsAcknowledged, DateTime? AcknowledgedAt);

/// <param name="TotalCount">Of all matching alerts, not only of the ones sent.</param>
public sealed record AlertPage(List<Alert> Items, int TotalCount);

public sealed record Reading(DateTime Timestamp, decimal PowerConsumptionKwh);

/// <summary>Without a price, there is no currency either.</summary>
public sealed record CostReport(string? Currency, decimal? PricePerKwh, List<DailyCost> DailyCosts);

/// <param name="MeterConsumption">The part from electricity meters, which is not use.</param>
public sealed record DailyCost(DateOnly Date, decimal Consumption, decimal MeterConsumption)
{
    /// <summary>Null if nothing that uses power has readings.</summary>
    public decimal? DeviceConsumption =>
        Consumption == MeterConsumption && MeterConsumption > 0 ? null : Consumption - MeterConsumption;
}

public sealed record ConsumptionReport(List<DeviceShare> DeviceBreakdown, List<DeviceEnergy> Production, List<DeviceEnergy> Batteries);

public sealed record DeviceShare(string DeviceId, string DeviceName, bool IsMeter, decimal Consumption);

public sealed record DeviceEnergy(string DeviceName, decimal Energy);

/// <summary>An API without the first value invents the prediction (#47), so it must not be shown then.</summary>
public sealed record Forecast(bool? HasSufficientData, decimal? PredictedConsumption);

public sealed class Rule
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public bool IsEnabled { get; set; }
    public bool IsRunnable { get; set; }

    /// <summary>A sentence, if the rule is not runnable.</summary>
    public string? NotRunnableReason { get; set; }

    /// <summary>Null for a rule from an earlier version, which was free text.</summary>
    public PowerTrigger? Trigger { get; set; }

    public string TriggerCondition { get; set; } = "";
    public string ActionCommand { get; set; } = "";
    public DateTime? LastExecuted { get; set; }
}

/// <param name="DeviceId">Null if the device was deleted.</param>
/// <param name="Comparison">"below" or "above"</param>
public sealed record PowerTrigger(string? DeviceId, string Comparison, decimal? Watts, int? Minutes);

public sealed class HouseholdAccount
{
    public int Id { get; set; }
    public string Username { get; set; } = "";

    /// <summary>User or Administrator.</summary>
    public string Role { get; set; } = "";

    public bool IsActive { get; set; }
    public bool MustChangePassword { get; set; }
}

/// <summary>Whole days where the browser is, both included.</summary>
public sealed record Period(DateOnly From, DateOnly To)
{
    public int Days => To.DayNumber - From.DayNumber + 1;

    public static Period LastDays(int days)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        return new(today.AddDays(1 - days), today);
    }
}
