using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace NexusHome.IoT.Tests.Browser;

/// <summary>What the pages show and do.</summary>
[Trait("Category", "Browser")]
[Trait("Component", "WebClient")]
public sealed class WebClientTests(WebClientFixture fixture) : WebClientTestBase(fixture)
{
    private const string Meter = "Main Power Monitor";
    private const string ThermostatId = "smart-thermostat-01";

    [Fact]
    public async Task Home_ShowsWhatTheApiReports()
    {
        // A reading on each side of midnight in India, where the browser is.
        var midnight = DateTime.UtcNow.AddHours(5.5).Date.AddHours(-5.5);
        await _fixture.AddEnergyAsync(LampId, midnight.AddMinutes(-1), 8);
        await _fixture.AddEnergyAsync(LampId, midnight, 2);
        await SignInAsync("/");

        // The simulation adds readings once a minute, so ask the API again if one arrived in between.
        await EventuallyAsync(async () =>
        {
            await GoToAsync("Energy");
            await GoToAsync("Home");
            using var client = await _fixture.SignedInHttpClientAsync();
            var devices = await client.GetFromJsonAsync<JsonElement[]>("/api/Device");
            var cost = await client.GetFromJsonAsync<JsonElement>($"/api/Energy/cost?from={midnight:O}&timeZone=Asia/Kolkata");
            var online = devices!.Where(d => d.GetProperty("isOnline").GetBoolean()).ToLookup(d => d.GetProperty("deviceId").GetString() == MeterId);
            var watts = online[false].Sum(d => d.GetProperty("powerConsumption").GetDecimal());
            var meterWatts = online[true].Single().GetProperty("powerConsumption").GetDecimal();

            await Expect(_page.GetByTestId("power-now")).ToHaveTextAsync($"{watts / 1000m:0.00} kW", new() { Timeout = 3000 });
            await Expect(_page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = Meter }))
                .ToContainTextAsync(meterWatts >= 1000 ? $"{meterWatts / 1000:0.00} kW" : $"{meterWatts:0.#} W", new() { Timeout = 3000 });
            var costToday = cost.GetProperty("dailyCosts")[0];
            var energy = costToday.GetProperty("consumption").GetDecimal() - costToday.GetProperty("meterConsumption").GetDecimal();
            await Expect(_page.GetByTestId("energy-today")).ToHaveTextAsync($"{energy:0.00} kWh", new() { Timeout = 3000 });
            await Expect(_page.GetByText($"Costs €{energy * 0.30m:0.00}", new() { Exact = true })).ToBeVisibleAsync(new() { Timeout = 3000 });
        });

        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Kitchen" })).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Electrical Panel" })).ToHaveCountAsync(0);
        await Expect(_page.GetByText("switches are on. Your devices use")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Devices_CanBeFoundSwitchedAndOpened()
    {
        await SignInAsync("/devices");

        var meter = _page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = Meter });
        await Expect(meter).ToContainTextAsync("W");
        await Expect(meter.GetByRole(AriaRole.Switch)).ToHaveCountAsync(0);
        await _page.GetByLabel("State", new() { Exact = true }).SelectOptionAsync("On");
        await Expect(meter).ToHaveCountAsync(0);
        await _page.GetByLabel("State", new() { Exact = true }).SelectOptionAsync("");

        await _page.GetByLabel("Search").FillAsync("kitchen");
        await Expect(_page.GetByRole(AriaRole.Switch)).ToHaveCountAsync(1);
        await _page.GetByLabel("Search").FillAsync("nothing like this");
        await Expect(_page.GetByText("No device matches")).ToBeVisibleAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Clear filters" }).ClickAsync();
        await Expect(Heading("Devices")).ToBeFocusedAsync();
        await _page.GetByLabel("Room", new() { Exact = true }).SelectOptionAsync("Kitchen");
        await Expect(_page.GetByRole(AriaRole.Switch)).ToHaveCountAsync(1);

        await _page.GetByLabel("Room", new() { Exact = true }).SelectOptionAsync("");
        await _page.GetByLabel("State", new() { Exact = true }).SelectOptionAsync("Offline");
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = Lamp })).ToHaveCountAsync(0);
        await _page.GetByLabel("State", new() { Exact = true }).SelectOptionAsync("");

        await SwitchLampAsync();
        await SwitchLampAsync();

        await _page.GetByRole(AriaRole.Link, new() { Name = Lamp }).ClickAsync();
        await Expect(Heading(Lamp)).ToBeVisibleAsync();
        await Expect(_page.GetByText("LumiTech")).ToBeVisibleAsync();
        await Expect(_page.GetByText("Energy in the last 24 hours")).ToBeVisibleAsync();
        await SwitchLampAsync();
        await SwitchLampAsync();
    }

    [Fact]
    public async Task Switch_TellsTheDeviceAndShowsWhenItCannot()
    {
        await _fixture.WaitUntilTheApiIsAtTheBrokerAsync();
        await SignInAsync("/devices");
        var lampSwitch = _page.GetByRole(AriaRole.Switch, new() { Name = Lamp });
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "true");
        _fixture.Commands.Clear();

        await PressAsync(lampSwitch, expected: false);
        await PressAsync(lampSwitch, expected: true);
        LampCommands().Should().Equal("off", "on");

        await _fixture.StopBrokerAsync();
        try
        {
            await PressAsync(lampSwitch, expected: true);
            await Expect(_page.GetByRole(AriaRole.Alert)).ToHaveTextAsync(
                $"The command for {Lamp} could not be sent. NexusHome has no working connection to your devices right now. Try again in a minute.");
        }
        finally
        {
            await _fixture.StartBrokerAsync();
        }

        (await LampIsActiveAsync()).Should().BeTrue();
        LampCommands().Should().Equal("off", "on");
    }

    [Fact]
    public async Task Switch_OnAnOldPageSendsWhatThePersonSaw()
    {
        await _fixture.WaitUntilTheApiIsAtTheBrokerAsync();
        await SignInAsync("/devices");
        var otherPage = await _context.NewPageAsync();
        await otherPage.GotoAsync("/devices");
        var switches = new[] { _page, otherPage }.Select(page => page.GetByRole(AriaRole.Switch, new() { Name = Lamp })).ToList();
        foreach (var shown in switches)
        {
            await Expect(shown).ToHaveAttributeAsync("aria-checked", "true");
        }

        _fixture.Commands.Clear();
        foreach (var shown in switches)
        {
            await PressAsync(shown, expected: false);
        }

        (await LampIsActiveAsync()).Should().BeFalse();
        LampCommands().Should().Equal("off", "off");
        await PressAsync(switches[0], expected: true);
    }

    [Fact]
    public async Task ManyStatusUpdates_LoadTheDevicesOnce()
    {
        var connecting = ConnectionToAsync("deviceStatus");
        await SignInAsync("/devices");
        await Expect(_page.GetByRole(AriaRole.Switch, new() { Name = Lamp })).ToBeVisibleAsync();
        var connection = await connecting;
        var loads = 0;
        _page.Request += (_, request) => loads += request.Url.EndsWith("/api/Device") ? 1 : 0;

        for (var i = 0; i < 20; i++)
        {
            Report(connection);
        }

        await _page.WaitForTimeoutAsync(5000);
        loads.Should().Be(1);
    }

    [Fact]
    public async Task SlowAnswers_AreShownWhileUpdatesKeepComing()
    {
        await _page.RouteAsync("**/api/Device", async route =>
        {
            // Longer than the two seconds between two updates.
            await Task.Delay(4000);
            await route.ContinueAsync();
        });
        var connecting = ConnectionToAsync("deviceStatus");
        await SignInAsync("/devices");
        var connection = await connecting;

        var isShown = false;
        for (var i = 0; i < 20 && !isShown; i++)
        {
            Report(connection);
            await _page.WaitForTimeoutAsync(500);
            isShown = await _page.GetByRole(AriaRole.Switch, new() { Name = Lamp }).IsVisibleAsync();
        }

        isShown.Should().BeTrue("an answer must not be thrown away because a newer one is on its way");
        await _page.UnrouteAllAsync(new() { Behavior = UnrouteBehavior.IgnoreErrors });
    }

    [Fact]
    public async Task OldAnswer_DoesNotReplaceANewerOne()
    {
        var release = new TaskCompletionSource();
        var delivered = new TaskCompletionSource();
        await _page.RouteAsync("**/api/Device", async route =>
        {
            await release.Task;
            await route.FulfillAsync(new() { ContentType = "application/json", Body = "[]" });
            delivered.SetResult();
        }, new() { Times = 1 });
        var connecting = ConnectionToAsync("deviceStatus");
        await SignInAsync("/devices");
        Report(await connecting);
        var lampSwitch = _page.GetByRole(AriaRole.Switch, new() { Name = Lamp });
        await Expect(lampSwitch).ToBeVisibleAsync();

        release.SetResult();
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await _page.WaitForTimeoutAsync(500);

        await Expect(lampSwitch).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Switch_KeepsTheNewStateOnlyWhenTheCommandWasSent()
    {
        await _fixture.WaitUntilTheApiIsAtTheBrokerAsync();
        await SignInAsync("/devices");
        var lampSwitch = _page.GetByRole(AriaRole.Switch, new() { Name = Lamp });
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "true");
        var answer = new TaskCompletionSource<RouteFulfillOptions>();
        await _page.RouteAsync("**/toggle*", async route => await route.FulfillAsync(await answer.Task), new() { Times = 1 });

        await lampSwitch.PressAsync("Space");
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "false");
        await Expect(lampSwitch).ToBeDisabledAsync();
        answer.SetResult(new() { Status = 503, ContentType = "application/json", Body = """{ "error": "The connection is down" }""" });

        await Expect(_page.GetByRole(AriaRole.Alert)).ToHaveTextAsync($"The command for {Lamp} could not be sent. The connection is down.");
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "true");
        await Expect(lampSwitch).ToBeEnabledAsync();
        await Expect(lampSwitch).ToBeFocusedAsync();
        await ScreenshotAsync("devices-command-not-sent");

        // This time the API gets it, because the page then asks for the stored state.
        await _page.RunAndWaitForResponseAsync(() => lampSwitch.PressAsync("Space"), new Regex("/toggle"));

        await Expect(lampSwitch).ToBeEnabledAsync();
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "false");
        await Expect(_page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        await SwitchLampAsync();
    }

    [Fact]
    public async Task AddedDevice_IsStoredOfflineAndCannotBeAddedTwice()
    {
        var id = $"hall-lamp-{Guid.NewGuid():N}";
        // As many as Home names, so that the new one is missing there if it does not come first.
        var older = Enumerable.Range(1, 5).Select(_ => $"older-lamp-{Guid.NewGuid():N}").ToList();
        foreach (var other in older)
        {
            await AddDeviceAsync(other, "Older lamp");
        }

        await SignInAsync("/devices");

        await _page.GetByRole(AriaRole.Link, new() { Name = "Add a device" }).ClickAsync();
        await Expect(Heading("Add a device")).ToBeVisibleAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add device" }).ClickAsync();
        await Expect(_page.GetByText("Enter a name")).ToBeVisibleAsync();
        await FillDeviceAsync("Hall lamp", id, manufacturer: "");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add device" }).ClickAsync();

        await Expect(Heading("Hall lamp")).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Switch, new() { Name = "Hall lamp" })).ToHaveAttributeAsync("aria-checked", "false");
        await Expect(_page.GetByText("Manufacturer")).ToHaveCountAsync(0);
        await Expect(_page.GetByText("Has not reported yet")).ToBeVisibleAsync();
        await Expect(_page.GetByText("Waiting for the first report")).ToBeVisibleAsync();

        await GoToAsync("Home");
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Hall lamp" }).First).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Heading, new() { Name = "Needs attention" })).ToBeVisibleAsync();
        await Expect(_page.GetByText("Has not reported yet").First).ToBeVisibleAsync();
        await Expect(_page.GetByText("last seen just now")).ToHaveCountAsync(0);

        await GoToAsync("Devices");
        await _page.GetByRole(AriaRole.Link, new() { Name = "Add a device" }).ClickAsync();
        await FillDeviceAsync("Second lamp", id);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add device" }).ClickAsync();
        await ExpectProblemAboveAsync("Add device", "already exists");
        await Expect(_page.GetByLabel("Name", new() { Exact = true })).ToHaveValueAsync("Second lamp");

        using var client = await _fixture.SignedInHttpClientAsync();
        foreach (var other in older)
        {
            (await client.DeleteAsync($"/api/v1/SmartDevices/{other}")).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task NewDevice_IsConnectedWithTheExampleOnItsPage()
    {
        var id = $"attic-lamp-{Guid.NewGuid():N}";
        await _context.GrantPermissionsAsync(["clipboard-read", "clipboard-write"]);
        var connecting = ConnectionToAsync("deviceStatus");
        await SignInAsync("/devices/new");
        await FillDeviceAsync("Attic lamp", id);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add device" }).ClickAsync();

        await Expect(_page.GetByText("Waiting for the first report")).ToBeVisibleAsync();
        await Expect(_page.GetByText($"{_fixture.Address}/api/Device/telemetry", new() { Exact = true })).ToBeVisibleAsync();
        (await CopyAsync("the topic")).Should().Be($"nexushome/devices/{id}/telemetry");
        await Expect(_page.GetByText("Its user name is the device ID")).ToBeVisibleAsync();
        await Expect(_page.GetByText("network address")).ToBeVisibleAsync();
        var message = JsonSerializer.Deserialize<JsonElement>(await CopyAsync("the message"));
        message.GetProperty("powerConsumption").GetInt32().Should().Be(40);
        message.TryGetProperty("interval", out var interval).Should().BeTrue("only a measured interval records energy");
        var end = interval.GetProperty("end").GetDateTime();
        end.Should().BeBefore(DateTime.UtcNow).And.BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(2));
        (end - interval.GetProperty("start").GetDateTime()).Should().Be(TimeSpan.FromMinutes(1));
        interval.GetProperty("averageWatts").GetInt32().Should().Be(40);

        using var client = await _fixture.SignedInHttpClientAsync();
        var example = (await CopyAsync("the example")).Replace("TOKEN", client.DefaultRequestHeaders.Authorization!.Parameter);
        using (var shell = Process.Start("bash", ["-c", $"{example} --silent --fail"]))
        {
            await shell.WaitForExitAsync();
            shell.ExitCode.Should().Be(0, "the example must work as it is, with a token");
        }

        Report(await connecting, id);
        await Expect(_page.GetByText("40 W", new() { Exact = true })).ToBeVisibleAsync();
        // 40 W for a minute.
        await Expect(_page.GetByText("0.67 Wh", new() { Exact = true }).First).ToBeVisibleAsync();
        await Expect(_page.GetByText("Waiting for the first report")).ToHaveCountAsync(0);

        async Task<string> CopyAsync(string what)
        {
            var button = _page.GetByRole(AriaRole.Button, new() { Name = $"Copy {what}", Exact = true });
            await button.ClickAsync();
            await Expect(_page.Locator(".copy").Filter(new() { Has = button }).GetByRole(AriaRole.Status)).ToHaveTextAsync("Copied");
            return await _page.EvaluateAsync<string>("() => navigator.clipboard.readText()");
        }
    }

    [Fact]
    public async Task Switch_KeepsItsStateWhenAnOlderAnswerArrivesLate()
    {
        await _fixture.WaitUntilTheApiIsAtTheBrokerAsync();
        var connecting = ConnectionToAsync("deviceStatus");
        await SignInAsync("/devices");
        var lampSwitch = _page.GetByRole(AriaRole.Switch, new() { Name = Lamp });
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "true");
        var asked = new TaskCompletionSource();
        var deliver = new TaskCompletionSource();
        var delivered = new TaskCompletionSource();
        await _page.RouteAsync("**/api/Device", async route =>
        {
            var answer = await route.FetchAsync();
            asked.SetResult();
            await deliver.Task;
            await route.FulfillAsync(new() { Response = answer });
            delivered.SetResult();
        }, new() { Times = 1 });
        try
        {
            Report(await connecting);
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await PressAsync(lampSwitch, expected: false);

            deliver.SetResult();
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await _page.WaitForTimeoutAsync(500);

            // Not with Expect, which would wait until the next refresh repairs it.
            (await lampSwitch.GetAttributeAsync("aria-checked")).Should().Be("false");
        }
        finally
        {
            using var client = await _fixture.SignedInHttpClientAsync();
            (await client.PostAsync($"/api/Device/{LampId}/toggle?on=true", null)).EnsureSuccessStatusCode();
        }
    }

    [Fact]
    public async Task DeviceIdWithAColon_CannotBeTheNameOfItsLogin()
    {
        var number = await AddDeviceAsync($"aa:bb:{Guid.NewGuid():N}", "Porch lamp");

        await SignInAsync($"/devices/{number}");

        await Expect(_page.GetByText("cannot contain a colon")).ToBeVisibleAsync();
        await Expect(_page.GetByText("Its user name is the device ID")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task SolarPanelsAndBatteries_AreShownApartFromUse()
    {
        var suffix = $"{Guid.NewGuid():N}"[..8];
        var midnight = DateTime.UtcNow.AddHours(5.5).Date.AddHours(-5.5);
        var summer = new DateTime(2025, 7, 1, 12, 0, 0, DateTimeKind.Utc);
        using var client = await _fixture.SignedInHttpClientAsync();
        foreach (var (type, name, kilowattHours) in new[] { (4, "Roof", 2m), (5, "Inverter", 1.9m), (6, "Battery", 1m) })
        {
            var id = $"{name}-{suffix}";
            await AddDeviceAsync(id, name, type, "Garden");
            (await client.PostAsJsonAsync("/api/Device/telemetry", new { deviceId = id, powerConsumption = 3000 })).EnsureSuccessStatusCode();
            await _fixture.AddEnergyAsync(id, midnight, kilowattHours);
            await _fixture.AddEnergyAsync(id, summer, kilowattHours);
        }

        // Giving back what it took in.
        await _fixture.AddEnergyAsync($"Battery-{suffix}", summer.AddHours(8), 1);
        await _fixture.AddEnergyAsync($"Roof-{suffix}", summer.AddDays(7), 2);
        await _fixture.AddEnergyAsync(LampId, midnight.AddMinutes(1), 1);
        await _fixture.AddEnergyAsync(LampId, summer, 3);
        await _fixture.AddEnergyAsync(MeterId, summer, 4);
        try
        {
            await SignInAsync("/");
            // The simulation adds readings once a minute, so ask the API again if one arrived in between.
            await EventuallyAsync(async () =>
            {
                await GoToAsync("Energy");
                await GoToAsync("Home");
                var devices = await client.GetFromJsonAsync<JsonElement[]>("/api/Device");
                var watts = devices!.Where(d => d.GetProperty("isOnline").GetBoolean() && CountsAsUse(d)).Sum(d => d.GetProperty("powerConsumption").GetDecimal());
                var today = await client.GetFromJsonAsync<JsonElement>($"/api/Energy/consumption?from={midnight:O}");
                var energy = today.GetProperty("deviceBreakdown").EnumerateArray().Where(CountsAsUse).Sum(d => d.GetProperty("consumption").GetDecimal());

                await Expect(_page.GetByTestId("power-now")).ToHaveTextAsync($"{watts / 1000:0.00} kW", new() { Timeout = 3000 });
                await Expect(_page.GetByTestId("energy-today")).ToHaveTextAsync($"{energy:0.00} kWh", new() { Timeout = 3000 });
            });
            await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Kitchen" })).ToBeVisibleAsync();
            await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Garden" })).ToHaveCountAsync(0);
            await Expect(Rows("Solar production")).ToHaveTextAsync(new[] { "Roof3.00 kW", "Inverter3.00 kW" });
            await Expect(Rows("Home batteries")).ToHaveTextAsync("Battery3.00 kW");
            await CheckOnPhoneAndComputerAsync("home with solar panels");

            // Its readings stay.
            (await client.DeleteAsync($"/api/v1/SmartDevices/Roof-{suffix}?forceDelete=true")).EnsureSuccessStatusCode();
            await GoToAsync("Energy");
            await ShowPeriodAsync("2025-07-01", "2025-07-02");
            await _page.GetByText("Show as a table").ClickAsync();
            await Expect(_page.GetByRole(AriaRole.Table).GetByRole(AriaRole.Row)).ToHaveTextAsync(new[] { "DayEnergy", "1 Jul3.00 kWh", "2 JulNo readings" });
            await Expect(_page.GetByTestId("energy-total")).ToHaveTextAsync("3.00 kWh");
            await Expect(_page.GetByTestId("energy-cost")).ToHaveTextAsync("€0.90");
            await Expect(Rows("What used the most")).ToHaveTextAsync($"{Lamp} 3.00 kWh, 100%");
            await Expect(Rows("Solar production")).ToHaveTextAsync(new[] { "Roof2.00 kWh", "Inverter1.90 kWh" });
            await Expect(Rows("Home batteries")).ToHaveTextAsync("Battery2.00 kWh");
            await Expect(_page.GetByText("do not say whether it takes power in or gives it back")).ToBeVisibleAsync();
            await Expect(Rows("Electricity meter")).ToHaveTextAsync($"{Meter}4.00 kWh");
            await CheckOnPhoneAndComputerAsync("energy with solar panels");

            await ShowPeriodAsync("2025-07-08", "2025-07-08");
            await Expect(_page.GetByText("Nothing that uses power has readings in this period.")).ToBeVisibleAsync();
            await Expect(Rows("Solar production")).ToHaveTextAsync("Roof2.00 kWh");

            await GoToAsync("Devices");
            await Expect(_page.GetByText("Home battery", new() { Exact = true })).ToBeVisibleAsync();
        }
        finally
        {
            foreach (var name in new[] { "Roof", "Inverter", "Battery" })
            {
                await client.DeleteAsync($"/api/v1/SmartDevices/{name}-{suffix}?forceDelete=true");
            }
        }

        await _page.GetByRole(AriaRole.Link, new() { Name = "Add a device" }).ClickAsync();
        (await _page.GetByLabel("Type").Locator("option").AllTextContentsAsync())
            .Should().Contain(new[] { "Light", "Solar panels", "Solar inverter", "Home battery" });

        ILocator Rows(string panel) => _page.GetByRole(AriaRole.Region, new() { Name = panel }).GetByRole(AriaRole.Listitem);

        bool CountsAsUse(JsonElement device) =>
            device.GetProperty("deviceId").GetString() is { } id && id != MeterId && !id.EndsWith(suffix);

        async Task CheckOnPhoneAndComputerAsync(string page)
        {
            foreach (var width in new[] { 320, 1280 })
            {
                await _page.SetViewportSizeAsync(width, 800);
                await CheckPageAsync(page);
            }
        }
    }

    [Fact]
    public async Task Energy_ShowsTotalsForTheChosenDays()
    {
        await SignInAsync("/energy");

        await ShowDemoDaysAsync();

        // Seven demo days: 24 h * (150 + 12 + 50 W) + 3 devices * 138 Wh = 5.502 kWh a day, and the meter 24 h * 1200 W + 138 Wh.
        await Expect(_page.GetByTestId("energy-total")).ToHaveTextAsync("38.51 kWh");
        await Expect(_page.GetByTestId("energy-cost")).ToHaveTextAsync("€11.55");
        await Expect(_page.GetByText("At €0.30 per kWh")).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Img, new() { Name = "Energy per day" })).ToBeVisibleAsync();
        await _page.GetByText("Show as a table").ClickAsync();
        await Expect(_page.GetByRole(AriaRole.Table).GetByRole(AriaRole.Row)).ToHaveCountAsync(9);
        await Expect(_page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = "Living Room Thermostat" })).ToContainTextAsync("68%");
        await Expect(_page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = Meter })).ToHaveTextAsync($"{Meter}202.57 kWh");

        await _page.RouteAsync("**/api/Energy/forecast*", route => route.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = """{ "hasSufficientData": false, "forecast": [] }"""
        }));
        await _page.GetByRole(AriaRole.Button, new() { Name = "Show", Exact = true }).ClickAsync();
        await Expect(_page.GetByText("There is not enough history yet for a forecast")).ToBeVisibleAsync();

        await ShowPeriodAsync("2020-01-01", "2020-01-02");
        await Expect(_page.GetByText("No readings in this period")).ToBeVisibleAsync();
        await Expect(_page.GetByTestId("energy-total")).ToHaveCountAsync(0);
    }

    [Theory]
    [InlineData("Asia/Kolkata", "2025-06-10", "2025-06-09T18:30Z", "2025-06-10T18:30Z")]
    // The clocks go back, so this day has 25 hours.
    [InlineData("Europe/Berlin", "2025-10-26", "2025-10-25T22:00Z", "2025-10-26T23:00Z")]
    // They go back to midnight, so this day starts twice.
    [InlineData("Atlantic/Azores", "2024-10-27", "2024-10-27T00:00Z", "2024-10-28T01:00Z")]
    public async Task Energy_CountsDaysFromMidnightWhereTheBrowserIs(string timeZone, string date, string start, string end)
    {
        var day = DateOnly.Parse(date, CultureInfo.InvariantCulture);
        foreach (var (time, before, after) in new[] { (start, 1, 2), (end, 4, 8) })
        {
            var midnight = DateTime.Parse(time, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
            await _fixture.AddEnergyAsync(LampId, midnight.AddMinutes(-1), before);
            await _fixture.AddEnergyAsync(LampId, midnight, after);
        }

        await _context.DisposeAsync();
        await OpenBrowserAsync(1280, 800, ColorScheme.Light, timeZone);
        await SignInAsync("/energy");
        await ShowPeriodAsync(date, $"{day.AddDays(1):O}");
        await _page.GetByText("Show as a table").ClickAsync();

        await Expect(_page.GetByRole(AriaRole.Table).GetByRole(AriaRole.Row)).ToHaveTextAsync(new[]
        {
            "DayEnergy",
            day.ToString("d MMM", CultureInfo.InvariantCulture) + "6.00 kWh",
            day.AddDays(1).ToString("d MMM", CultureInfo.InvariantCulture) + "8.00 kWh"
        });
        await Expect(_page.GetByTestId("energy-total")).ToHaveTextAsync("14.00 kWh");
        await Expect(_page.GetByTestId("energy-cost")).ToHaveTextAsync("€4.20");
    }

    [Fact]
    public async Task BrowserWithoutAKnownTimeZone_GetsDaysInUtc()
    {
        await _page.AddInitScriptAsync(
            """
            const real = Intl.DateTimeFormat.prototype.resolvedOptions;
            Intl.DateTimeFormat.prototype.resolvedOptions = function () { return { ...real.call(this), timeZone: 'Etc/Unknown' }; };
            """);

        var request = await _page.RunAndWaitForRequestAsync(() => SignInAsync("/"), new Regex("/api/Energy/cost"));

        request.Url.Should().Contain("T00:00:00Z").And.Contain("timeZone=UTC");
        await Expect(_page.GetByTestId("power-now")).ToBeVisibleAsync();
    }

    [Theory]
    [InlineData("de-DE", "EUR", 0.30, "11,55 €", "At 0,30 € per kWh")]
    // Yen have no decimals.
    [InlineData("en-GB", "JPY", 31.5, "JP¥1,213", "At JP¥31.5 per kWh")]
    [InlineData("en-GB", "EUR", 0.0001, "less than €0.01", "At €0.0001 per kWh")]
    public async Task Energy_ShowsCostsInTheCurrencyOfThePrice(string locale, string currency, double price, string cost, string note)
    {
        await _context.DisposeAsync();
        await OpenBrowserAsync(1280, 800, ColorScheme.Light, locale: locale);
        await AnswerWithPriceAsync(currency, price);
        await SignInAsync("/energy");

        await ShowDemoDaysAsync();

        await Expect(_page.GetByTestId("energy-cost")).ToHaveTextAsync(cost);
        await Expect(_page.GetByText(note)).ToBeVisibleAsync();
    }

    [Theory]
    [InlineData(320)]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task WithoutAPrice_NoAmountIsShownAndTheEnergyPageSaysHowToSetOne(int width)
    {
        await AnswerWithPriceAsync(null, null);
        await _page.SetViewportSizeAsync(width, 800);
        await SignInAsync("/");
        await Expect(_page.GetByTestId("energy-today")).ToBeVisibleAsync();
        await Expect(_page.GetByText("Costs")).ToHaveCountAsync(0);
        await CheckPageAsync("home without a price");

        await GoToAsync("Energy");
        await Expect(_page.GetByTestId("energy-total")).ToBeVisibleAsync();
        await Expect(_page.GetByTestId("energy-cost")).ToHaveCountAsync(0);
        await Expect(_page.GetByText("EnergyPrice__PerKwh")).ToBeVisibleAsync();
        await Expect(_page.GetByText("EnergyPrice__Currency")).ToBeVisibleAsync();
        await Expect(_page.GetByText("docker compose up -d")).ToBeVisibleAsync();
        await CheckPageAsync("energy without a price");
    }

    [Fact]
    public async Task WithoutAPrice_AUserReadsWhomToAsk()
    {
        const string password = "another password 1";
        var name = await _fixture.AddUserAsync(TemporaryPassword, password);
        await AnswerWithPriceAsync(null, null);

        await SignInAsync("/energy", password, name);

        await Expect(_page.GetByText("ask the person who runs NexusHome")).ToBeVisibleAsync();
        await Expect(_page.GetByText("EnergyPrice__")).ToHaveCountAsync(0);
        await Expect(_page.GetByTestId("energy-cost")).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Energy_StopsATooLongPeriodAtTheField()
    {
        await _page.SetViewportSizeAsync(320, 800);
        await SignInAsync("/energy");
        await Expect(_page.GetByTestId("energy-total")).ToBeVisibleAsync();
        var asked = 0;
        _page.Request += (_, request) => asked += request.Url.Contains("/api/Energy/cost") ? 1 : 0;

        await ShowPeriodAsync("2023-01-01", "2024-12-31");

        var to = _page.GetByLabel("To", new() { Exact = true });
        await Expect(to).ToHaveAccessibleDescriptionAsync("Choose at most 92 days.");
        await Expect(to).ToHaveAttributeAsync("aria-invalid", "true");
        asked.Should().Be(0);
        await CheckPageAsync("energy with a wrong period");

        await ShowPeriodAsync("2023-01-01", "2023-01-02");
        await Expect(_page.GetByText("No readings in this period")).ToBeVisibleAsync();
        await Expect(to).ToHaveAccessibleDescriptionAsync("");
    }

    [Fact]
    public async Task Energy_StopsADayAfterTodayAtTheField()
    {
        await SignInAsync("/energy");

        // The last day that .NET knows, so it has no next one.
        await ShowPeriodAsync("9999-12-31", "9999-12-31");

        var to = _page.GetByLabel("To", new() { Exact = true });
        await Expect(to).ToHaveAccessibleDescriptionAsync("Choose no day after today.");
        await Expect(to).ToHaveAttributeAsync("max", $"{DateTime.UtcNow.AddHours(5.5):yyyy-MM-dd}");
        await Expect(_page.GetByLabel("From")).ToHaveAttributeAsync("max", $"{DateTime.UtcNow.AddHours(5.5):yyyy-MM-dd}");
        await ShowPeriodAsync("", "");
        await Expect(to).ToHaveAccessibleDescriptionAsync("Choose both days.");
        await ShowDemoDaysAsync();
        await Expect(_page.GetByTestId("energy-total")).ToHaveTextAsync("38.51 kWh");
    }

    [Fact]
    public async Task Device_ShowsTheHoursOfTheClockWhereTheBrowserIs()
    {
        // The hours of India start at half past in UTC.
        var now = DateTime.UtcNow.AddHours(5.5);
        var hour = now.Date.AddHours(now.Hour - 3);
        await _fixture.AddEnergyAsync(ThermostatId, hour.AddHours(-5.5), 3);
        await _fixture.AddEnergyAsync(ThermostatId, hour.AddHours(-5.5).AddMinutes(59), 4);

        await SignInAsync("/devices");
        await _page.GetByRole(AriaRole.Link, new() { Name = "Living Room Thermostat" }).ClickAsync();
        await _page.GetByText("Show as a table").ClickAsync();

        await Expect(_page.GetByRole(AriaRole.Row).Filter(new() { HasText = hour.ToString("ddd HH:mm", CultureInfo.InvariantCulture) }))
            .ToContainTextAsync("7.00 kWh");
    }

    [Fact]
    public async Task Rules_CanBeCreatedChangedAndDeleted()
    {
        var name = $"Laundry {Guid.NewGuid():N}"[..20];
        var deviceId = $"washer-{Guid.NewGuid():N}";
        await SignInAsync("/devices/new");
        await FillDeviceAsync("Washing machine", deviceId);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add device" }).ClickAsync();
        await Expect(Heading("Washing machine")).ToBeVisibleAsync();
        await GoToAsync("Rules");

        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a rule" }).ClickAsync();
        var save = _page.GetByRole(AriaRole.Button, new() { Name = "Save rule" });
        await save.ClickAsync();
        foreach (var missing in new[] { "Enter a name", "Choose a device.", "Enter how many watts", "Enter how many minutes" })
        {
            await Expect(_page.GetByText(missing)).ToBeVisibleAsync();
        }

        await _page.GetByLabel("Name", new() { Exact = true }).FillAsync(name);
        await _page.GetByLabel("Device", new() { Exact = true }).SelectOptionAsync(LampId);
        await _page.GetByLabel("Watts").FillAsync("5");
        await _page.GetByLabel("For this many minutes").FillAsync("10");
        await save.ClickAsync();
        await ExpectProblemAboveAsync("Save rule", "The rule was not saved. smart-light-01 is a demo device");
        await _page.GetByLabel("Device", new() { Exact = true }).SelectOptionAsync(deviceId);
        await save.ClickAsync();
        await Expect(_page.GetByText($"Rule \"{name}\" is saved.")).ToBeVisibleAsync();

        var rule = _page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = name });
        await Expect(rule).ToContainTextAsync("Alerts you when Washing machine uses less than 5 W for 10 minutes");
        await Expect(rule).Not.ToContainTextAsync("Does not run");
        var ruleSwitch = rule.GetByRole(AriaRole.Switch);
        await Expect(ruleSwitch).ToHaveAttributeAsync("aria-checked", "true");
        await ruleSwitch.ClickAsync();
        await Expect(ruleSwitch).ToHaveAttributeAsync("aria-checked", "false");
        (await RuleAsync(name))!.Value.GetProperty("isEnabled").GetBoolean().Should().BeFalse();
        await ruleSwitch.ClickAsync();
        await Expect(ruleSwitch).ToHaveAttributeAsync("aria-checked", "true");
        (await RuleAsync(name))!.Value.GetProperty("isEnabled").GetBoolean().Should().BeTrue();

        await rule.GetByRole(AriaRole.Button, new() { Name = "Edit" }).ClickAsync();
        await Expect(_page.GetByLabel("Device", new() { Exact = true })).ToHaveValueAsync(deviceId);
        await _page.GetByLabel("Alert me when it uses").SelectOptionAsync(new SelectOptionValue { Label = "more than" });
        await _page.GetByLabel("Watts").FillAsync("2000.5");
        await _page.GetByLabel("For this many minutes").FillAsync("1");
        await save.ClickAsync();
        await Expect(rule).ToContainTextAsync("Alerts you when Washing machine uses more than 2000.5 W for 1 minute");
        var trigger = (await RuleAsync(name))!.Value.GetProperty("trigger");
        trigger.GetProperty("deviceId").GetString().Should().Be(deviceId);
        trigger.GetProperty("comparison").GetString().Should().Be("above");
        trigger.GetProperty("watts").GetDecimal().Should().Be(2000.5m);
        trigger.GetProperty("minutes").GetInt32().Should().Be(1);
        await ScreenshotAsync("rules-desktop-light");

        await rule.GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
        await rule.GetByRole(AriaRole.Button, new() { Name = "Keep" }).ClickAsync();
        await Expect(rule.GetByRole(AriaRole.Button, new() { Name = "Delete" })).ToBeFocusedAsync();
        await rule.GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
        await rule.GetByRole(AriaRole.Button, new() { Name = "Delete rule" }).ClickAsync();
        await Expect(_page.GetByText($"Rule \"{name}\" is deleted.")).ToBeVisibleAsync();
        await Expect(rule).ToHaveCountAsync(0);
        (await RuleAsync(name)).Should().BeNull();
    }

    [Fact]
    public async Task Rules_ShowWhatChangedElsewhereAndKeepWhatSomebodyIsDoing()
    {
        var suffix = $"{Guid.NewGuid():N}"[..8];
        await AddDeviceAsync($"porch-{suffix}", "Porch lamp");
        using var client = await _fixture.SignedInHttpClientAsync();
        (await client.PostAsJsonAsync("/api/Automation/rules", new
        {
            name = $"Porch {suffix}",
            trigger = new { deviceId = $"porch-{suffix}", comparison = "above", watts = 5, minutes = 10 }
        })).EnsureSuccessStatusCode();
        var connecting = ConnectionToAsync("deviceStatus");
        await SignInAsync("/automation");
        var release = new TaskCompletionSource();
        await _page.RouteAsync("**/api/Automation/rules/*", async route =>
        {
            await release.Task;
            await route.ContinueAsync();
        });

        var ruleSwitch = _page.GetByRole(AriaRole.Switch, new() { Name = $"Porch {suffix}" });
        await ruleSwitch.ClickAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a rule" }).ClickAsync();
        var name = _page.GetByLabel("Name", new() { Exact = true });
        await name.PressSequentiallyAsync("Laundr");
        await _fixture.AddTextRuleAsync($"Elsewhere {suffix}");
        Report(await connecting);

        await Expect(_page.GetByText($"Elsewhere {suffix}")).ToBeVisibleAsync();
        await Expect(name).ToBeFocusedAsync();
        await Expect(name).ToHaveValueAsync("Laundr");
        await Expect(ruleSwitch).ToBeDisabledAsync();
        release.SetResult();
        await Expect(ruleSwitch).ToBeEnabledAsync();
        await Expect(ruleSwitch).ToHaveAttributeAsync("aria-checked", "false");
    }

    [Fact]
    public async Task LateAnswer_LeavesWhatSomebodyStartedMeanwhile()
    {
        var suffix = $"{Guid.NewGuid():N}"[..8];
        await AddDeviceAsync($"cellar-{suffix}", "Cellar lamp");
        var release = new TaskCompletionSource();
        await _page.RouteAsync(new Regex("/api/(Automation/rules|v1/SmartDevices)$"), async route =>
        {
            if (route.Request.Method == "POST")
            {
                await release.Task;
            }

            await route.ContinueAsync();
        });

        await SignInAsync("/automation");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a rule" }).ClickAsync();
        await _page.GetByLabel("Name", new() { Exact = true }).FillAsync($"First {suffix}");
        await _page.GetByLabel("Device", new() { Exact = true }).SelectOptionAsync($"cellar-{suffix}");
        await _page.GetByLabel("Watts").FillAsync("5");
        await _page.GetByLabel("For this many minutes").FillAsync("10");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Save rule" }).ClickAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a rule" }).ClickAsync();
        await _page.GetByLabel("Name", new() { Exact = true }).FillAsync("Second");
        release.SetResult();

        await Expect(_page.GetByRole(AriaRole.Heading, new() { Name = $"First {suffix}" })).ToBeVisibleAsync();
        await Expect(_page.GetByLabel("Name", new() { Exact = true })).ToHaveValueAsync("Second", new() { Timeout = 1000 });

        release = new();
        await OpenAsync("/devices/new");
        await FillDeviceAsync("Late lamp", $"late-{suffix}");
        await _page.RunAndWaitForResponseAsync(async () =>
        {
            await _page.GetByRole(AriaRole.Button, new() { Name = "Add device" }).ClickAsync();
            await GoToAsync("Energy");
            await Expect(Heading("Energy")).ToBeVisibleAsync();
            release.SetResult();
        }, new Regex("/v1/SmartDevices$"));
        await _page.WaitForTimeoutAsync(500);
        await Expect(Heading("Energy")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task ErrorOfADeletedRule_IsNotShownInTheForm()
    {
        var name = $"Evening {Guid.NewGuid():N}"[..16];
        await _fixture.AddTextRuleAsync(name);
        await _page.RouteAsync("**/api/Automation/rules/*", route => route.FulfillAsync(new() { Status = 500 }), new() { Times = 1 });
        await SignInAsync("/automation");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a rule" }).ClickAsync();
        var rule = _page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = name });
        var delete = rule.GetByRole(AriaRole.Button, new() { Name = $"Delete {name}" });
        await delete.ClickAsync();
        await rule.GetByRole(AriaRole.Button, new() { Name = "Delete rule" }).ClickAsync();
        await Expect(rule.GetByRole(AriaRole.Alert)).ToContainTextAsync($"{name} was not deleted.");

        await delete.ClickAsync();

        await Expect(rule.GetByRole(AriaRole.Button, new() { Name = "Delete rule" })).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task OldTextRule_DoesNotRunAndCanBeDeleted()
    {
        const string name = "Energy Saving Mode";
        await _fixture.AddTextRuleAsync(name);
        await SignInAsync("/automation");

        var rule = _page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = name });
        await Expect(rule).ToContainTextAsync("Does not run");
        await Expect(rule.GetByRole(AriaRole.Switch)).ToHaveCountAsync(0);
        await rule.GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
        await rule.GetByRole(AriaRole.Button, new() { Name = "Delete rule" }).ClickAsync();

        await Expect(rule).ToHaveCountAsync(0);
        (await RuleAsync(name)).Should().BeNull();
    }

    [Fact]
    public async Task Alerts_CanBeReadAndMarkedAsSeen()
    {
        await _fixture.RemoveAlertsAsync();
        var raised = DateTime.UtcNow;
        var text = StoppedReporting(raised);
        await _fixture.AddAlertAsync(Lamp, raised);
        await SignInAsync("/");
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Alerts 1 open", Exact = true })).ToBeVisibleAsync();

        await GoToAsync("Alerts");
        await Expect(_page.GetByText(text)).ToBeVisibleAsync();
        await Expect(_page.GetByText("Warning, raised just now")).ToBeVisibleAsync();
        var markAsSeen = _page.GetByRole(AriaRole.Button, new() { Name = $"Mark as seen: {Lamp}" });

        await _page.RouteAsync("**/acknowledge", route => route.FulfillAsync(new() { Status = 500 }), new() { Times = 1 });
        await markAsSeen.ClickAsync();
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("was not marked as seen");
        await Expect(_page.GetByText(text)).ToBeVisibleAsync();

        await markAsSeen.ClickAsync();
        await Expect(_page.GetByText("No open alerts")).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Alerts", Exact = true })).ToBeVisibleAsync();
        await Expect(Heading("Alerts")).ToBeFocusedAsync();

        await _page.GetByLabel("Show", new() { Exact = true }).SelectOptionAsync("Seen");
        await Expect(_page.GetByText("marked as seen just now")).ToBeVisibleAsync();
        await Expect(markAsSeen).ToHaveCountAsync(0);
        await _page.GetByRole(AriaRole.Link, new() { Name = Lamp }).ClickAsync();
        await Expect(Heading(Lamp)).ToBeVisibleAsync();
    }

    [Fact]
    public async Task AlertOfARule_SaysWhatTheRuleFound()
    {
        const string message = "Laundry: Kitchen Smart Light used less than 5 W for 10 minutes.";
        await _fixture.RemoveAlertsAsync();
        await _fixture.AddAlertAsync(Lamp, ruleMessage: message);

        await SignInAsync("/alerts");

        await Expect(_page.GetByText(message)).ToBeVisibleAsync();
        await Expect(_page.GetByText("Stopped reporting")).ToHaveCountAsync(0);
    }

    // The connection is the real one. Only the message is sent by the test, in the API's own words:
    // OfflineAlertTests covers that the API sends it.
    [Fact]
    public async Task NewAlert_IsShownOnceAndAnnouncedAndNoneIsMissedWhileDisconnected()
    {
        await _fixture.RemoveAlertsAsync();
        var connecting = ConnectionToAsync("notifications");
        await SignInAsync("/alerts");
        await Expect(_page.GetByText("No open alerts")).ToBeVisibleAsync();
        var connection = await connecting;

        var raised = DateTime.UtcNow;
        await _fixture.AddAlertAsync(Lamp, raised);
        using var client = await _fixture.SignedInHttpClientAsync();
        var alerts = await client.GetFromJsonAsync<JsonElement>("/api/v1/Alerts?acknowledged=false");
        connection.Send($$"""{"type":1,"target":"ReceiveDeviceAlert","arguments":{{alerts.GetProperty("items").GetRawText()}}}""" + "\u001e");

        await Expect(_page.GetByText(new Regex($"^New alert about {Lamp}: {StoppedReporting(raised)}"))).ToHaveAttributeAsync("role", "status");
        await Expect(_page.GetByRole(AriaRole.Button, new() { Name = "Mark as seen" })).ToHaveCountAsync(1);
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Alerts 1 open", Exact = true })).ToBeVisibleAsync();

        await _fixture.AddAlertAsync(Lamp);
        await connection.CloseAsync();

        await Expect(_page.GetByRole(AriaRole.Button, new() { Name = "Mark as seen" })).ToHaveCountAsync(2);
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Alerts 2 open", Exact = true })).ToBeVisibleAsync();
    }

    [Theory]
    [InlineData(375)]
    [InlineData(1280)]
    public async Task NewHome_SaysWhatToDoNextOnEveryPage(int width)
    {
        foreach (var (address, nothing) in new[]
        {
            ("**/api/Device", "[]"),
            ("**/api/Automation/rules", "[]"),
            ("**/api/v1/Alerts*", """{ "items": [], "totalCount": 0, "pageNumber": 1, "pageSize": 50 }"""),
            ("**/api/Energy/cost*", """{ "dailyCosts": [] }"""),
            ("**/api/Energy/consumption*", """{ "deviceBreakdown": [], "production": [], "batteries": [] }""")
        })
        {
            await _page.RouteAsync(address, route => route.FulfillAsync(new() { ContentType = "application/json", Body = nothing }));
        }

        await _page.SetViewportSizeAsync(width, 800);
        await SignInAsync("/");

        foreach (var (link, text, next) in new[]
        {
            ("Home", "No devices yet", _page.GetByRole(AriaRole.Link, new() { Name = "Add a device" })),
            ("Devices", "No devices yet", _page.GetByRole(AriaRole.Link, new() { Name = "Add a device" })),
            ("Energy", "No readings in this period", _page.GetByLabel("Period")),
            ("Rules", "No rules yet", _page.GetByRole(AriaRole.Button, new() { Name = "Add a rule" })),
            ("Alerts", "No open alerts", _page.GetByLabel("Show", new() { Exact = true }))
        })
        {
            await GoToAsync(link);
            await Expect(_page.GetByText(text)).ToBeVisibleAsync();
            await Expect(next).ToBeVisibleAsync();
            await CheckPageAsync($"empty {link}");
        }
    }

    [Theory]
    [InlineData(320)]
    [InlineData(375)]
    // A screen of 1280 px at 200% zoom.
    [InlineData(640)]
    [InlineData(1280)]
    public async Task EveryPage_FitsTheScreenAndIsAccessible(int width)
    {
        await _fixture.RemoveAlertsAsync();
        await _fixture.AddAlertAsync(Lamp, new DateTime(2026, 1, 3, 5, 43, 0, DateTimeKind.Utc));
        await _fixture.RemoveRulesAsync();
        await _fixture.AddTextRuleAsync("Evening lights on");
        var newcomer = await _fixture.AddUserAsync(TemporaryPassword);
        await _page.SetViewportSizeAsync(width, 800);
        await OpenAsync("/");
        await Expect(Heading("Sign in")).ToBeVisibleAsync();
        await CheckPageAsync("sign in");
        await SubmitSignInAsync();

        foreach (var (link, ready) in new[]
        {
            ("Home", _page.GetByTestId("power-now")),
            ("Devices", _page.GetByRole(AriaRole.Switch, new() { Name = Lamp })),
            ("Energy", _page.GetByTestId("energy-total")),
            ("Alerts", _page.GetByText("Stopped reporting on 3 Jan 2026 at 11:13")),
            ("Rules", _page.GetByText("Evening lights on"))
        })
        {
            await GoToAsync(link);
            await Expect(ready).ToBeVisibleAsync();
            await CheckPageAsync(link);
        }

        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a rule" }).ClickAsync();
        await CheckPageAsync("rule form");
        await GoToAsync("Devices");
        await _page.GetByRole(AriaRole.Link, new() { Name = "Add a device" }).ClickAsync();
        await Expect(Heading("Add a device")).ToBeVisibleAsync();
        await CheckPageAsync("add a device");
        await FillDeviceAsync("Cellar lamp", $"cellar-lamp-{Guid.NewGuid():N}");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add device" }).ClickAsync();
        await Expect(_page.GetByText("Waiting for the first report")).ToBeVisibleAsync();
        await CheckPageAsync("new device");
        await GoToAsync("Devices");
        await _page.GetByRole(AriaRole.Link, new() { Name = Lamp }).ClickAsync();
        await Expect(_page.GetByText("Energy in the last 24 hours")).ToBeVisibleAsync();
        await CheckPageAsync("device");
        await _page.GetByRole(AriaRole.Link, new() { Name = "Account" }).ClickAsync();
        await Expect(Heading("Account")).ToBeVisibleAsync();
        await CheckPageAsync("account");
        await _page.GetByRole(AriaRole.Link, new() { Name = "Accounts of your household" }).ClickAsync();
        await Expect(_page.GetByText("Administrator, this is you")).ToBeVisibleAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a person" }).ClickAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = $"Make administrator: {newcomer}" }).ClickAsync();
        await CheckPageAsync("household");

        await _page.GetByRole(AriaRole.Link, new() { Name = "Account", Exact = true }).ClickAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await SubmitSignInAsync(TemporaryPassword, newcomer);
        await Expect(Heading("Choose your own password")).ToBeVisibleAsync();
        await CheckPageAsync("first password");
    }

    // A check of our own instead of the axe-core package. It covers what the design can break
    // unnoticed: contrast in both themes, names, touch targets, headings, landmarks, overflow,
    // broken words, words that only an administrator of servers knows, and use with a keyboard.
    private async Task CheckPageAsync(string page)
    {
        foreach (var theme in new[] { "light", "dark" })
        {
            await _page.EmulateMediaAsync(new() { ColorScheme = theme == "dark" ? ColorScheme.Dark : ColorScheme.Light });
            await Expect(_page.Locator("html")).ToHaveAttributeAsync("data-theme", theme);
            await ScreenshotAsync($"{page}-{_page.ViewportSize!.Width}-{theme}".ToLowerInvariant());
            var problems = await _page.EvaluateAsync<string[]>(
                """
                () => {
                  const problems = [];
                  const canvas = Object.assign(document.createElement('canvas'), { width: 1, height: 1 });
                  const context = canvas.getContext('2d', { willReadFrequently: true });
                  const rgba = color => {
                    context.clearRect(0, 0, 1, 1);
                    context.fillStyle = color;
                    context.fillRect(0, 0, 1, 1);
                    return [...context.getImageData(0, 0, 1, 1).data];
                  };
                  const luminance = ([r, g, b]) => [r, g, b]
                    .map(c => c / 255).map(c => c <= 0.04045 ? c / 12.92 : ((c + 0.055) / 1.055) ** 2.4)
                    .reduce((sum, c, i) => sum + c * [0.2126, 0.7152, 0.0722][i], 0);
                  const contrast = (a, b) => {
                    const [light, dark] = [luminance(a), luminance(b)].sort((x, y) => y - x);
                    return (light + 0.05) / (dark + 0.05);
                  };
                  const background = element => {
                    for (let e = element; e; e = e.parentElement) {
                      const color = rgba(getComputedStyle(e).backgroundColor);
                      if (color[3] === 255) return color;
                      if (color[3] > 0) problems.push(`see-through background on ${label(e)}`);
                    }
                    return [255, 255, 255, 255];
                  };
                  const label = e => `${e.tagName.toLowerCase()}.${e.getAttribute('class') ?? ''} "${(e.innerText ?? e.id ?? '').trim().slice(0, 30)}"`;
                  const shown = e => e.checkVisibility({ checkVisibilityCSS: true, checkOpacity: true }) && e.getClientRects().length > 0;

                  const texts = document.createTreeWalker(document.getElementById('app'), NodeFilter.SHOW_TEXT);
                  for (let node; node = texts.nextNode();) {
                    const element = node.parentElement;
                    if (!node.data.trim() || !shown(element) || element.closest('[aria-hidden=true], option, title, :disabled')) continue;
                    if (/\bUTC\b|broker/i.test(node.data)) problems.push(`jargon on ${label(element)}`);
                    for (const word of element.closest('dd, code') ? [] : node.data.matchAll(/[^\s-]+/g)) {
                      const range = document.createRange();
                      range.setStart(node, word.index);
                      range.setEnd(node, word.index + word[0].length);
                      const lines = new Set([...range.getClientRects()].map(box => Math.round(box.top)));
                      if (lines.size > 1) problems.push(`"${word[0]}" is broken on ${label(element)}`);
                    }
                    const style = getComputedStyle(element);
                    const size = parseFloat(style.fontSize);
                    const needed = size >= 24 || (size >= 18.66 && style.fontWeight >= 700) ? 3 : 4.5;
                    const color = element instanceof SVGElement ? style.fill : style.color;
                    const ratio = contrast(rgba(color), background(element));
                    if (ratio < needed) problems.push(`contrast ${ratio.toFixed(2)} on ${label(element)}`);
                  }

                  for (const control of document.querySelectorAll('a[href], button, input, select, summary')) {
                    if (!shown(control) || control.closest('.skip')) continue;
                    const named = control.getAttribute('aria-label') || control.getAttribute('aria-labelledby')
                      || control.innerText?.trim() && control.tagName !== 'SELECT' || control.labels?.length;
                    if (!named) problems.push(`no name on ${label(control)}`);
                    const box = control.getBoundingClientRect();
                    if (box.height < 43.5 || box.width < 43.5) problems.push(`${Math.round(box.width)}x${Math.round(box.height)} target ${label(control)}`);
                  }

                  if (document.querySelectorAll('h1').length !== 1) problems.push('not exactly one h1');
                  if (document.querySelectorAll('main').length !== 1) problems.push('not exactly one main');
                  const ids = [...document.querySelectorAll('[id]')].map(e => e.id);
                  ids.filter((id, i) => ids.indexOf(id) !== i).forEach(id => problems.push(`id ${id} is used twice`));
                  if (document.documentElement.scrollWidth > innerWidth) problems.push(`page is ${document.documentElement.scrollWidth}px wide on a ${innerWidth}px screen`);
                  return problems;
                }
                """);
            problems.Should().BeEmpty("the {0} page must be usable by everyone in the {1} theme", page, theme);
        }

        var stops = await _page.EvaluateAsync<int>(
            """
            () => {
              window.stops = [...document.querySelectorAll('a[href], button, input, select, summary, [tabindex="0"]')]
                .filter(e => e.checkVisibility({ checkVisibilityCSS: true }));
              stops[0].focus();
              return stops.length;
            }
            """);
        for (var stop = 1; stop < stops; stop++)
        {
            // A date has a stop for each of its parts.
            do
            {
                await _page.Keyboard.PressAsync("Tab");
            }
            while (await _page.EvaluateAsync<bool>("last => stops[last].type === 'date' && document.activeElement === stops[last]", stop - 1));

            (await _page.EvaluateAsync<string>(
                """
                expected => {
                  const e = document.activeElement;
                  const box = e.getBoundingClientRect();
                  const top = document.elementFromPoint(box.x + box.width / 2, box.y + box.height / 2);
                  const style = getComputedStyle(e);
                  const name = e.getAttribute('aria-label') ?? e.innerText ?? e.id;
                  return e !== stops[expected] ? `goes to "${name}" instead of "${stops[expected].innerText || stops[expected].id}"`
                    : style.outlineStyle === 'none' || parseFloat(style.outlineWidth) < 2 ? `does not show on "${name}"`
                    : !e.contains(top) ? `is covered on "${name}"` : '';
                }
                """, stop)).Should().BeEmpty("the keyboard focus must be easy to follow on the {0} page", page);
        }
    }

    private async Task ShowPeriodAsync(string from, string to)
    {
        await _page.GetByLabel("Period").SelectOptionAsync("custom");
        await _page.GetByLabel("From").FillAsync(from);
        await _page.GetByLabel("To", new() { Exact = true }).FillAsync(to);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Show", Exact = true }).ClickAsync();
    }

    // The last of the seven days ends on 1 January at 5:30 in India.
    private Task ShowDemoDaysAsync() => ShowPeriodAsync("2024-12-25", "2025-01-01");

    // The API reads the price only when it starts, so the test changes its answer.
    private Task AnswerWithPriceAsync(string? currency, double? price) =>
        _page.RouteAsync("**/api/Energy/cost*", async route =>
        {
            var answer = await route.FetchAsync();
            var report = JsonNode.Parse(await answer.TextAsync())!.AsObject();
            report.Remove("currency");
            report.Remove("pricePerKwh");
            if (price != null)
            {
                report["currency"] = currency;
                report["pricePerKwh"] = price;
            }

            await route.FulfillAsync(new() { Response = answer, Body = report.ToJsonString() });
        });

    private IEnumerable<string?> LampCommands() =>
        _fixture.Commands.Where(sent => sent.Topic.Split('/').Contains(LampId)).Select(sent => sent.Command);

    private async Task FillDeviceAsync(string name, string id, string manufacturer = "Acme")
    {
        await _page.GetByLabel("Name", new() { Exact = true }).FillAsync(name);
        await _page.GetByLabel("Device ID").FillAsync(id);
        await _page.GetByLabel("Type").SelectOptionAsync(new SelectOptionValue { Label = "Light" });
        await _page.GetByLabel("Room").FillAsync("Hall");
        await _page.GetByLabel("Manufacturer").FillAsync(manufacturer);
    }

    // The browser runs in India. Not on the same day there, the text has a date too.
    private static Regex StoppedReporting(DateTime utc) => new($"Stopped reporting .*at {utc.AddHours(5.5):HH:mm}");

    private async Task<JsonElement?> RuleAsync(string name)
    {
        using var client = await _fixture.SignedInHttpClientAsync();
        var rules = await client.GetFromJsonAsync<JsonElement[]>("/api/Automation/rules");
        return rules!.Cast<JsonElement?>().SingleOrDefault(r => r!.Value.GetProperty("name").GetString() == name);
    }

    private static async Task EventuallyAsync(Func<Task> check)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await check();
                return;
            }
            catch (PlaywrightException) when (attempt < 3)
            {
            }
        }
    }
}
