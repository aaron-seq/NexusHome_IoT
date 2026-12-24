// Plays the devices of a small home for the demo (demo/compose.yml). It registers them through the API,
// then does what real devices do: it reports over MQTT and obeys commands. The API cannot tell the difference.
// After each start the washing machine finishes and the garage freezer goes quiet, to show both kinds of alert.

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Exceptions;
using MQTTnet.Protocol;

const string Topics = "nexushome/devices/";
var reportEvery = TimeSpan.FromSeconds(5);

var api = new HttpClient { BaseAddress = new Uri(Setting("API_URL")) };
await WaitForAsync(api);

// Only now, because the washing machine starts when it is created and must still run when its rule exists.
var washer = new Device("demo-washer", "Washing machine", "LaundryWashingMachine", "Bathroom",
    seconds => seconds < 20 ? 120 : seconds < 60 ? 1950 : 380)
{
    RunsFor = TimeSpan.FromSeconds(90)
};
var freezer = new Device("demo-freezer", "Garage freezer", "RefrigerationAppliance", "Garage", _ => 74);
Device[] devices =
[
    new("demo-fridge", "Fridge", "RefrigerationAppliance", "Kitchen", seconds => seconds % 90 < 50 ? 92 : 5),
    new("demo-lamp", "Reading lamp", "LightingSystem", "Living room", _ => 38),
    new("demo-heat-pump", "Heat pump", "HeatPumpSystem", "Utility room", seconds => 1100 + 300 * Math.Sin(seconds / 40)),
    washer,
    freezer
];
var freezerQuietFrom = TimeSpan.FromMinutes(1);
var freezerQuietUntil = TimeSpan.FromMinutes(5);
var freezerIsQuiet = false;

string password;
using (api)
{
    // The devices are registered since the first start, and reporting needs only the broker.
    password = await TryRegisterAsync(api) ? $"the password {Setting("InitialAdmin__Password")}" : "the password that you chose";
}

using var broker = new MqttFactory().CreateMqttClient();
broker.ApplicationMessageReceivedAsync += ObeyAsync;
var options = new MqttClientOptionsBuilder()
    .WithClientId("nexushome-simulator")
    .WithTcpServer(Setting("MQTT_HOST"), 1883)
    .WithCredentials("simulator", Setting("SIMULATOR_MQTT_PASSWORD"))
    .Build();

Say($"The demo is ready. Open {Setting("DEMO_URL")} and sign in as {Setting("API_USERNAME")} with {password}");

var startedAt = DateTime.UtcNow;
using var timer = new PeriodicTimer(reportEvery);
do
{
    try
    {
        if (!broker.IsConnected)
        {
            await broker.ConnectAsync(options);
            await broker.SubscribeAsync(Topics + "+/cmd", MqttQualityOfServiceLevel.AtLeastOnce);
            foreach (var device in Reporting())
            {
                await ConfirmStateAsync(device);
            }
        }

        var runningFor = DateTime.UtcNow - startedAt;
        if (freezerIsQuiet != (runningFor >= freezerQuietFrom && runningFor < freezerQuietUntil))
        {
            freezerIsQuiet = !freezerIsQuiet;
            Say(freezerIsQuiet
                ? "The garage freezer has gone quiet. After a minute it counts as offline, and an alert follows"
                : "The garage freezer reports again");
            if (!freezerIsQuiet)
            {
                await ConfirmStateAsync(freezer);
            }
        }

        if (washer.IsOn && washer.OnFor >= washer.RunsFor)
        {
            washer.Switch(false);
            await ConfirmStateAsync(washer);
            Say("The washing machine has finished. The rule \"Washing machine is done\" raises an alert after a minute below 5 W");
        }

        foreach (var device in Reporting())
        {
            await PublishAsync(device, "telemetry", device.Measure());
        }
    }
    catch (Exception exception) when (exception is MqttCommunicationException or MqttCommunicationTimedOutException)
    {
        Say($"No connection to the MQTT broker, trying again: {exception.Message}");
    }
}
while (await timer.WaitForNextTickAsync());

IEnumerable<Device> Reporting() => devices.Where(device => device != freezer || !freezerIsQuiet);

async Task ObeyAsync(MqttApplicationMessageReceivedEventArgs message)
{
    var id = message.ApplicationMessage.Topic.Split('/')[2];
    if (Reporting().FirstOrDefault(device => device.Id == id) is not { } device)
    {
        return;
    }

    var command = JsonSerializer.Deserialize<JsonElement>(message.ApplicationMessage.PayloadSegment).GetProperty("Command").GetString();
    if (command is "on" or "off")
    {
        device.Switch(command == "on");
        Say($"{device.Name}: switched {command}");
        await ConfirmStateAsync(device);
    }
}

Task ConfirmStateAsync(Device device) => PublishAsync(device, "status", new { state = device.IsOn ? "on" : "off" });

Task PublishAsync(Device device, string topic, object payload) => broker.PublishAsync(new MqttApplicationMessageBuilder()
    .WithTopic($"{Topics}{device.Id}/{topic}")
    .WithPayload(JsonSerializer.Serialize(payload))
    .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
    .Build());

static async Task WaitForAsync(HttpClient api)
{
    for (var tries = 1; ; tries++)
    {
        try
        {
            using var answer = await api.GetAsync("health/ready");
            if (answer.IsSuccessStatusCode)
            {
                return;
            }
        }
        catch (HttpRequestException)
        {
            // It is still starting.
        }

        if (tries == 30)
        {
            Say("Still waiting for the API. To see why: docker compose -f demo/compose.yml logs api");
        }

        await Task.Delay(TimeSpan.FromSeconds(1));
    }
}

// False if somebody changed the password of the demo account.
async Task<bool> TryRegisterAsync(HttpClient api)
{
    using var login = await api.PostAsJsonAsync("api/v1/Auth/login",
        new { username = Setting("API_USERNAME"), password = Setting("InitialAdmin__Password") });
    if (login.StatusCode == HttpStatusCode.Unauthorized)
    {
        return false;
    }

    login.EnsureSuccessStatusCode();
    var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
    api.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    foreach (var device in devices)
    {
        using var registered = await api.PostAsJsonAsync("api/v1/SmartDevices", new
        {
            uniqueDeviceIdentifier = device.Id,
            deviceFriendlyName = device.Name,
            deviceCategory = device.Category,
            physicalLocation = device.Room,
            manufacturerName = "NexusHome simulator"
        });
        if (registered.StatusCode != HttpStatusCode.Conflict)
        {
            registered.EnsureSuccessStatusCode();
        }
    }

    var rules = await api.GetFromJsonAsync<JsonElement>("api/Automation/rules");
    if (rules.GetArrayLength() == 0)
    {
        using var added = await api.PostAsJsonAsync("api/Automation/rules", new
        {
            name = "Washing machine is done",
            trigger = new { deviceId = washer.Id, comparison = "below", watts = 5, minutes = 1 }
        });
        added.EnsureSuccessStatusCode();
    }

    (await api.PostAsync("api/v1/Auth/logout", null)).Dispose();
    return true;
}

static string Setting(string name) =>
    Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is not set.");

static void Say(string text) => Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{DateTime.UtcNow:HH:mm:ss} {text}"));

/// <param name="watts">Power by the seconds since the device was switched on</param>
sealed class Device(string id, string name, string category, string room, Func<double, double> watts)
{
    private static readonly TimeSpan LongestInterval = TimeSpan.FromSeconds(30);
    private DateTime _onSince = DateTime.UtcNow;
    private DateTime _measuredAt = DateTime.UtcNow;
    private double _measuredWatts;

    public string Id => id;
    public string Name => name;
    public string Category => category;
    public string Room => room;
    public bool IsOn { get; private set; } = true;
    public TimeSpan OnFor => DateTime.UtcNow - _onSince;

    /// <summary>After this time the device switches itself off.</summary>
    public TimeSpan RunsFor { get; init; } = TimeSpan.MaxValue;

    public void Switch(bool on)
    {
        if (on && !IsOn)
        {
            _onSince = DateTime.UtcNow;
        }

        IsOn = on;
    }

    /// <summary>The power now, and the average since the last measurement unless that was too long ago.</summary>
    public object Measure()
    {
        var (start, end) = (_measuredAt, DateTime.UtcNow);
        var now = IsOn ? Math.Round(watts(OnFor.TotalSeconds) * (0.97 + 0.06 * Random.Shared.NextDouble()), 1) : 0;
        var average = Math.Round((_measuredWatts + now) / 2, 1);
        (_measuredAt, _measuredWatts) = (end, now);
        return new
        {
            powerConsumption = now,
            interval = end > start && end - start < LongestInterval ? new { start, end, averageWatts = average } : null
        };
    }
}
