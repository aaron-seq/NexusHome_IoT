using System.Data.Common;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using NexusHome.IoT.Infrastructure.Services;
using Xunit;
using Xunit.Abstractions;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// A power rule creates one alert when a device was measured below or above a limit for some minutes.
/// The whole application runs on real databases. The tests set the time and start the checks themselves.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "AutomationRules")]
public sealed class PowerRuleTests
{
    private const string Washer = "washer-plug";

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task Crossing_CreatesOneAlertUntilThePowerWasBackAndAlsoAfterARestart(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));

        await app.MeasureAsync(Washer, 500, 500, 2, 2);
        var tooEarly = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 2);
        var firstRun = app.Now;
        var alerts = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 2, 2, 2, 2);
        await app.RestartAsync();
        var afterRestart = await app.RuleAsync(id);
        await app.MeasureAsync(Washer, 2, 2, 2, 2);
        var stillIdle = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 500, 2, 2, 2, 2);

        using var all = new AssertionScope();
        tooEarly.Should().BeEmpty("two minutes are not three");
        var alert = alerts.Should().ContainSingle().Subject;
        Text(alert, "type").Should().Be("PowerRule");
        Text(alert, "severity").Should().Be("Information");
        Text(alert, "deviceId").Should().Be(Washer);
        Text(alert, "message").Should().Be("Washing machine is done: Device washer-plug used less than 5 W for 3 minutes.");
        alert.GetProperty("createdAt").GetDateTime().Should().Be(firstRun);
        afterRestart.GetProperty("lastExecuted").GetDateTime().Should().Be(firstRun);
        stillIdle.Should().ContainSingle("the power never went back over the limit");
        (await app.AlertsAsync()).Should().HaveCount(2);
        (await app.RuleAsync(id)).GetProperty("lastExecuted").GetDateTime().Should().Be(app.Now.AddMinutes(-1));
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task OldReading_IsNoProof(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Washer);
        await app.RegisterAsync("fresh");
        await app.CreateRuleAsync("Old", Trigger("below", 5, 3));
        await app.CreateRuleAsync("Fresh", Trigger("below", 5, 3, "fresh"));
        await app.MeasureAsync(Washer, 500);
        await app.MeasureAsync("fresh", 500);

        var end = app.Now.AddMinutes(3);
        app.Now = end.AddMinutes(5);
        await app.SendAsync("fresh", end.AddMinutes(-3), end, 2);
        await app.SendAsync(Washer, end.AddMinutes(-4), end.AddTicks(-1), 2);
        await app.CheckAsync();

        (await app.AlertsAsync()).Select(alert => Text(alert, "deviceId")).Should()
            .Equal(["fresh"], "a reading counts until five minutes after its end");
    }

    [Theory]
    [InlineData("above", 2000, 100, 2000.01)]
    [InlineData("below", 5, 5, 4.99)]
    public async Task PowerAtTheLimit_IsNeitherAboveNorBelow(string comparison, double limit, double other, double beyond)
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Limit", Trigger(comparison, limit, 2));

        await app.MeasureAsync(Washer, other, limit, limit, limit);
        var atTheLimit = await app.AlertsAsync();
        await app.MeasureAsync(Washer, beyond, beyond);

        atTheLimit.Should().BeEmpty();
        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task MachineThatNeverRan_IsNotDone()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.MeasureAsync(Washer, 500);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));

        await app.MeasureAsync(Washer, 2, 2, 2, 2, 2);

        (await app.AlertsAsync()).Should().BeEmpty("it has not run since the rule was made");
    }

    [Fact]
    public async Task Restart_WithoutNewReadings_ProvesNothing()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await app.MeasureAsync(Washer, 500, 2, 2);

        await app.RestartAsync();
        await app.CheckAsync();
        app.Now = app.Now.AddMinutes(1);
        await app.CheckAsync();
        app.Now = app.Now.AddHours(1);
        await app.CheckAsync();
        var withoutReadings = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 2, 2);
        var withTwoMinutes = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 2);

        withoutReadings.Should().BeEmpty();
        withTwoMinutes.Should().BeEmpty("the hour without readings does not count");
        (await app.AlertsAsync()).Should().ContainSingle("the machine did stop since it ran");
    }

    [Theory]
    [InlineData(5, 1)]
    [InlineData(6, 0)]
    public async Task MissingReading_StartsTheMinutesAgain(int gapSeconds, int expectedAlerts)
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));

        await app.MeasureAsync(Washer, 500, 2);
        app.Now = app.Now.AddSeconds(gapSeconds);
        await app.MeasureAsync(Washer, 2, 2);

        (await app.AlertsAsync()).Should().HaveCount(expectedAlerts);
    }

    [Fact]
    public async Task ReadingsWithoutAMeasuredPeriod_AreNoProof()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await app.MeasureAsync(Washer, 500);

        for (var minute = 0; minute < 5; minute++)
        {
            app.Now = app.Now.AddMinutes(1);
            (await app.Client.PostAsJsonAsync("/api/Device/telemetry", new { deviceId = Washer, powerConsumption = 2 }))
                .StatusCode.Should().Be(HttpStatusCode.Accepted);
            await using (var context = app.CreateContext())
            {
                // As versions before measured intervals stored it.
                context.EnergyConsumptions.Add(new DeviceEnergyConsumption
                {
                    SmartHomeDeviceId = await context.SmartDevices.Select(device => device.Id).SingleAsync(),
                    MeasurementTimestamp = app.Now,
                    PowerConsumptionKilowattHours = 0.002m
                });
                await context.SaveChangesAsync();
            }

            await app.CheckAsync();
        }

        (await app.AlertsAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task LongReading_CountsOnceItsEndHasPassed()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await app.MeasureAsync(Washer, 500);

        // The clock of this device is four minutes ahead.
        var start = app.Now;
        app.Now = start.AddMinutes(11);
        await app.SendAsync(Washer, start, start.AddMinutes(15), 2);
        await app.CheckAsync();
        var early = await app.AlertsAsync();
        app.Now = start.AddMinutes(15);
        await app.CheckAsync();

        early.Should().BeEmpty();
        (await app.AlertsAsync()).Should().ContainSingle("one reading can cover all the minutes");
    }

    [Fact]
    public async Task DeviceThatUploadsItsReadingsTogether_GetsItsAlert()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));

        var start = app.Now;
        app.Now = start.AddMinutes(15);
        for (var minute = 0; minute < 15; minute++)
        {
            await app.SendAsync(Washer, start.AddMinutes(minute), start.AddMinutes(minute + 1), minute < 5 ? 500 : 2);
        }

        await app.CheckAsync();

        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Theory]
    [InlineData(62, false, 1)]
    [InlineData(62, true, 1)]
    [InlineData(64, false, 0)]
    [InlineData(64, true, 0)]
    public async Task Rule_LooksBackAnHourAndItsMinutesWhateverOtherRulesThereAre(
        int minutesSinceItRan, bool withLongerRule, int expectedAlerts)
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        if (withLongerRule)
        {
            await app.RegisterAsync("heater");
            await app.CreateRuleAsync("Heater runs all day", Trigger("above", 1000, 1440, "heater"));
        }

        var stopped = app.Now.AddMinutes(5);
        app.Now = stopped.AddMinutes(minutesSinceItRan);
        await app.SendAsync(Washer, stopped.AddMinutes(-5), stopped, 500);
        await app.SendAsync(Washer, stopped, app.Now, 2);
        await app.CheckAsync();

        (await app.AlertsAsync()).Should().HaveCount(expectedAlerts);
    }

    [Fact]
    public async Task ReadingThatBeganBeforeTheRuleWasTurnedOn_DoesNotCount()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3), isEnabled: false);

        // The machine ran for the first minute of these ten.
        app.Now = app.Now.AddMinutes(5);
        await app.UpdateRuleAsync(id, new { isEnabled = true });
        app.Now = app.Now.AddMinutes(5);
        await app.SendAsync(Washer, app.Now.AddMinutes(-10), app.Now, 50);
        await app.MeasureAsync(Washer, 2, 2, 2);
        var stoppedBefore = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 500, 2, 2, 2);

        stoppedBefore.Should().BeEmpty("the machine may have stopped before the rule was turned on");
        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Theory, InlineData(60), InlineData(3)]
    public async Task RuleSavedWhileTheClockWasAhead_Runs(int minutesAhead)
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        app.Now = app.Now.AddMinutes(minutesAhead);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        app.Now = app.Now.AddMinutes(-minutesAhead);
        await app.CheckAsync();

        await app.MeasureAsync(Washer, 2, 2, 2, 500, 2, 2, 2, 2);

        (await app.AlertsAsync()).Should().ContainSingle();
    }

    /// <summary>The same happens with a second server whose clock is a little behind.</summary>
    [Fact]
    public async Task ClockSetBackAfterAnAlert_CreatesNoSecondOne()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await app.MeasureAsync(Washer, 500, 2, 2, 2);

        app.Now = app.Now.AddSeconds(-5);
        await app.CheckAsync();
        app.Now = app.Now.AddSeconds(10);
        await app.CheckAsync();

        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task ClockSetBackWhileTheMachineStarts_DoesNotSayThatItIsDone()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await app.MeasureAsync(Washer, 2, 2, 2, 2, 500);

        app.Now = app.Now.AddSeconds(-5);
        await app.CheckAsync();
        var started = await app.AlertsAsync();
        app.Now = app.Now.AddSeconds(5);
        await app.MeasureAsync(Washer, 2, 2, 2);

        started.Should().BeEmpty();
        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task LateReadingFromBeforeARun_DoesNotMakeTheRuleRunAgain()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await app.MeasureAsync(Washer, 500);
        app.Now = app.Now.AddMinutes(1);
        await app.MeasureAsync(Washer, 2, 2, 2);
        var before = await app.AlertsAsync();

        await app.SendAsync(Washer, app.Now.AddMinutes(-4), app.Now.AddMinutes(-3), 500);
        await app.CheckAsync();
        await app.MeasureAsync(Washer, 2, 2, 2);

        before.Should().ContainSingle();
        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task DeviceThatIsRegisteredAgain_StartsItsRulesAgain()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await app.MeasureAsync(Washer, 500);
        (await app.Client.DeleteAsync($"/api/v1/SmartDevices/{Washer}?forceDelete=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        // The plug now measures a lamp that is off.
        await app.RegisterAsync(Washer);
        await app.MeasureAsync(Washer, 2, 2, 2, 2);
        var lampIsOff = await app.AlertsAsync();
        var rule = await app.RuleAsync(id);
        await app.MeasureAsync(Washer, 500, 2, 2, 2);

        lampIsOff.Should().BeEmpty("nothing ran on the plug since it was registered again");
        Flag(rule, "isRunnable").Should().BeTrue();
        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task SimulatedReadings_AreNoProof()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await using (var context = app.CreateContext())
        {
            // The demo devices have no owner, and Development invents their readings.
            await context.SmartDevices.ExecuteUpdateAsync(row => row.SetProperty(d => d.CreatedByUserId, (string?)null));
        }

        await app.RestartAsync("Development");
        await app.MeasureAsync(Washer, 500, 2, 2, 2);

        (await app.AlertsAsync()).Should().BeEmpty();
        var rule = await app.RuleAsync(id);
        Flag(rule, "isRunnable").Should().BeFalse();
        Text(rule, "notRunnableReason").Should().Contain("simulated");
        (await app.PostRuleAsync(new { name = "Another", trigger = Trigger("below", 5, 3) }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task RuleThatIsTurnedOff_NeverRuns()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3), isEnabled: false);

        await app.MeasureAsync(Washer, 500, 2, 2, 2);
        var off = await app.RuleAsync(id);
        await app.UpdateRuleAsync(id, new { isEnabled = true });
        await app.MeasureAsync(Washer, 2, 2, 2);
        var turnedOn = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 500, 2, 2, 2);
        var on = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 500);
        await app.UpdateRuleAsync(id, new { isEnabled = false });
        await app.MeasureAsync(Washer, 2, 2, 2);

        Flag(off, "isEnabled").Should().BeFalse();
        Has(off, "lastExecuted").Should().BeFalse();
        turnedOn.Should().BeEmpty("the machine stopped while the rule was off");
        on.Should().ContainSingle();
        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task EditingTheNameAndDescription_LeavesTheTriggerAndItsProgress()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        var before = await app.RuleAsync(id);
        await app.MeasureAsync(Washer, 500, 2, 2);

        // A form sends the trigger back as it was.
        await app.UpdateRuleAsync(id, new { description = "Hang up the laundry", trigger = Trigger("below", 5.0, 3) });
        await app.UpdateRuleAsync(id, new { name = "Laundry" });
        await app.MeasureAsync(Washer, 2);

        using var all = new AssertionScope();
        var after = await app.RuleAsync(id);
        Text(after, "description").Should().Be("Hang up the laundry");
        after.GetProperty("trigger").GetProperty("watts").GetDecimal().Should().Be(5);
        Text(after, "triggerCondition").Should().Be(Text(before, "triggerCondition"));
        (await app.AlertsAsync()).Should().ContainSingle().Which.GetProperty("message").GetString().Should().StartWith("Laundry: ");
    }

    [Fact]
    public async Task EditingTheTrigger_StartsAgain()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await app.MeasureAsync(Washer, 500, 2, 2);

        await app.UpdateRuleAsync(id, new { trigger = Trigger("below", 10, 1) });
        await app.MeasureAsync(Washer, 2, 2);
        var withoutRunning = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 500, 8);

        withoutRunning.Should().BeEmpty();
        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ChangesDuringACheck_Win(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        var rules = new Dictionary<string, int>();
        foreach (var device in new[] { "turned-off", "edited", "unchanged" })
        {
            await app.RegisterAsync(device);
            rules[device] = await app.CreateRuleAsync($"Rule {device}", Trigger("below", 5, 1, device));
        }

        foreach (var watts in new[] { 500, 2 })
        {
            await app.CheckAsync();
            app.Now = app.Now.AddMinutes(1);
            foreach (var device in rules.Keys)
            {
                await app.SendAsync(device, app.Now.AddMinutes(-1), app.Now, watts);
            }
        }

        app.AfterReading("EnergyConsumptions", async () =>
        {
            await app.UpdateRuleAsync(rules["turned-off"], new { isEnabled = false });
            await app.UpdateRuleAsync(rules["edited"], new { trigger = Trigger("below", 5, 60, "edited") });
        });
        await app.CheckAsync();

        using var all = new AssertionScope();
        app.HasActed.Should().BeTrue("the changes must happen during the check");
        (await app.AlertsAsync()).Select(alert => Text(alert, "deviceId")).Should()
            .Equal(["unchanged"], "the rules that changed have to start again");
        Flag(await app.RuleAsync(rules["turned-off"]), "isEnabled").Should().BeFalse();
        var edited = await app.RuleAsync(rules["edited"]);
        edited.GetProperty("trigger").GetProperty("minutes").GetInt32().Should().Be(60);
        Has(edited, "lastExecuted").Should().BeFalse();
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task ChangeThatMeetsACheck_IsRefusedAndCanBeRepeated(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 1));
        await app.MeasureAsync(Washer, 500);
        app.Now = app.Now.AddMinutes(1);
        await app.SendAsync(Washer, app.Now.AddMinutes(-1), app.Now, 2);
        var change = new { description = "Hang up the laundry" };

        app.AfterReading("AutomationRules", app.CheckAsync);
        var refused = await app.Client.PutAsJsonAsync($"/api/Automation/rules/{id}", change);
        var afterRefusal = await app.RuleAsync(id);
        await app.UpdateRuleAsync(id, change);
        await app.CheckAsync();

        using var all = new AssertionScope();
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        Has(afterRefusal, "description").Should().BeFalse();
        Has(afterRefusal, "lastExecuted").Should().BeTrue();
        Text(await app.RuleAsync(id), "description").Should().Be("Hang up the laundry");
        (await app.AlertsAsync()).Should().ContainSingle("the change must not make the rule run again");
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task TwoChecksAtTheSameTime_CreateOneAlert(string provider)
    {
        await using var app = await TestApp.StartAsync(provider);
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 1));
        await app.MeasureAsync(Washer, 500);
        app.Now = app.Now.AddMinutes(1);
        await app.SendAsync(Washer, app.Now.AddMinutes(-1), app.Now, 2);

        app.AfterReading("EnergyConsumptions", app.CheckAsync);
        await app.CheckAsync();

        app.HasActed.Should().BeTrue("the second check must run during the first");
        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task NewRule_IsReturnedWithItsTrigger()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);

        var response = await app.PostRuleAsync(new
        {
            name = "Heater runs long",
            description = "More than usual",
            priority = 7,
            trigger = Trigger("above", 1500.5, 60)
        });

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var created = await response.Content.ReadFromJsonAsync<JsonElement>();
        using var all = new AssertionScope();
        created.GetProperty("trigger").GetRawText().Should()
            .Be("""{"deviceId":"washer-plug","comparison":"above","watts":1500.5,"minutes":60}""");
        Flag(created, "isEnabled").Should().BeTrue();
        Flag(created, "isRunnable").Should().BeTrue();
        Has(created, "notRunnableReason").Should().BeFalse();
        Text(created, "description").Should().Be("More than usual");
        Text(created, "triggerCondition").Should().Be("Uses more than 1500.5 W for 60 minutes");
        Text(created, "actionCommand").Should().Be("Create an alert");
        created.GetProperty("priority").GetInt32().Should().Be(7);
        (await app.RuleAsync(created.GetProperty("id").GetInt32())).GetRawText().Should().Be(created.GetRawText());
        (await app.RulesAsync()).Should().ContainSingle().Which.GetRawText().Should().Be(created.GetRawText());
    }

    [Theory]
    [InlineData("""{ "name": "Text only", "triggerCondition": "power < 5", "actionCommand": "Notify" }""")]
    [InlineData("""{ "name": "No trigger" }""")]
    [InlineData("""{ "name": "Time", "trigger": { "type": "time", "at": "18:00" } }""")]
    [InlineData("""{ "name": "Action", "actionCommand": "TurnOff", "trigger": { "deviceId": "washer-plug", "comparison": "below", "watts": 5, "minutes": 3 } }""")]
    [InlineData("""{ "name": "Extra", "trigger": { "deviceId": "washer-plug", "comparison": "below", "watts": 5, "minutes": 3, "at": "18:00" } }""")]
    [InlineData("""{ "name": "Comparison", "trigger": { "deviceId": "washer-plug", "comparison": "equal", "watts": 5, "minutes": 3 } }""")]
    [InlineData("""{ "name": "No limit", "trigger": { "deviceId": "washer-plug", "comparison": "below", "minutes": 3 } }""")]
    [InlineData("""{ "name": "Negative", "trigger": { "deviceId": "washer-plug", "comparison": "above", "watts": -1, "minutes": 3 } }""")]
    [InlineData("""{ "name": "Too much", "trigger": { "deviceId": "washer-plug", "comparison": "below", "watts": 100001, "minutes": 3 } }""")]
    [InlineData("""{ "name": "Below zero", "trigger": { "deviceId": "washer-plug", "comparison": "below", "watts": 0, "minutes": 3 } }""")]
    [InlineData("""{ "name": "Above all", "trigger": { "deviceId": "washer-plug", "comparison": "above", "watts": 100000, "minutes": 3 } }""")]
    [InlineData("""{ "name": "No minutes", "trigger": { "deviceId": "washer-plug", "comparison": "below", "watts": 5, "minutes": 0 } }""")]
    [InlineData("""{ "name": "Over a day", "trigger": { "deviceId": "washer-plug", "comparison": "below", "watts": 5, "minutes": 1441 } }""")]
    [InlineData("""{ "name": "Half a minute", "trigger": { "deviceId": "washer-plug", "comparison": "below", "watts": 5, "minutes": 0.5 } }""")]
    [InlineData("""{ "name": "Unknown device", "trigger": { "deviceId": "nothing-here", "comparison": "below", "watts": 5, "minutes": 3 } }""")]
    [InlineData("""{ "name": "Deleted device", "trigger": { "deviceId": "deleted", "comparison": "below", "watts": 5, "minutes": 3 } }""")]
    public async Task UnsupportedRule_IsRefusedAndNotStored(string body)
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.RegisterAsync("deleted");
        (await app.Client.DeleteAsync("/api/v1/SmartDevices/deleted?forceDelete=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        var id = await app.CreateRuleAsync("Existing", Trigger("above", 1000, 10));
        var before = await app.RuleAsync(id);
        var request = JsonSerializer.Deserialize<JsonElement>(body);

        var created = await app.PostRuleAsync(request);

        using var all = new AssertionScope();
        created.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Has(await created.Content.ReadFromJsonAsync<JsonElement>(), "errors").Should().BeTrue("the answer must say what is wrong");
        // A name alone is a valid change.
        if (request.EnumerateObject().Count() > 1)
        {
            (await app.Client.PutAsJsonAsync($"/api/Automation/rules/{id}", request)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        (await app.RulesAsync()).Should().ContainSingle().Which.GetRawText().Should().Be(before.GetRawText());
    }

    [Fact]
    public async Task FreeTextRules_AreKeptAndShownAsNotRunnable()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        int id;
        await using (var context = app.CreateContext())
        {
            var washer = await context.SmartDevices.Select(device => device.Id).SingleAsync();
            // Different ways in which earlier versions and imports stored them.
            string?[] conditions = ["""{"condition":"power < 5"}""", """{"type":"time","value":"sunset"}""", null, "sunset"];
            var rules = Array.ConvertAll(conditions, serialized => new IntelligentAutomationRule
            {
                Name = "Free text",
                Condition = "power < 5",
                Action = "Notify User",
                SmartHomeDeviceId = washer,
                SerializedConditions = serialized,
                SerializedActions = """{"action":"Notify User"}"""
            });
            context.AddRange(rules.AsEnumerable<object>());
            await context.SaveChangesAsync();
            id = rules[0].Id;
        }

        await app.MeasureAsync(Washer, 500, 2, 2, 2, 2);
        var listed = await app.RulesAsync();
        await app.UpdateRuleAsync(id, new { description = "Was a note", isEnabled = false });
        var edited = await app.RuleAsync(id);
        await app.UpdateRuleAsync(id, new { isEnabled = true, trigger = Trigger("below", 5, 3) });
        var converted = await app.RuleAsync(id);
        var beforeConversion = await app.AlertsAsync();
        await app.MeasureAsync(Washer, 500, 2, 2, 2);

        using var all = new AssertionScope();
        listed.Should().HaveCount(4).And.OnlyContain(rule =>
            Text(rule, "triggerCondition") == "power < 5" && Text(rule, "actionCommand") == "Notify User"
            && Flag(rule, "isEnabled") == true && Flag(rule, "isRunnable") == false
            && !string.IsNullOrEmpty(Text(rule, "notRunnableReason"))
            && !Has(rule, "trigger") && !Has(rule, "lastExecuted") && !Has(rule, "description"));
        beforeConversion.Should().BeEmpty();
        Text(edited, "description").Should().Be("Was a note");
        Text(edited, "triggerCondition").Should().Be("power < 5");
        Flag(edited, "isEnabled").Should().BeFalse();
        Flag(edited, "isRunnable").Should().BeFalse();
        Flag(converted, "isRunnable").Should().BeTrue();
        Text(converted, "description").Should().Be("Was a note");
        (await app.AlertsAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task RuleOfADeletedDevice_IsKeptButDoesNotRun()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 1));
        await app.MeasureAsync(Washer, 500);
        app.Now = app.Now.AddMinutes(1);
        await app.SendAsync(Washer, app.Now.AddMinutes(-1), app.Now, 2);

        (await app.Client.DeleteAsync($"/api/v1/SmartDevices/{Washer}?forceDelete=true")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        await app.CheckAsync();

        (await app.AlertsAsync()).Should().BeEmpty();
        var rule = await app.RuleAsync(id);
        Flag(rule, "isRunnable").Should().BeFalse();
        Text(rule, "notRunnableReason").Should().Contain("deleted");
        rule.GetProperty("trigger").GetProperty("deviceId").GetString().Should().Be(Washer);
    }

    [Fact]
    public async Task MoreRulesAndDevices_NeedNoMoreQueries()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        await app.CreateRuleAsync("Above", Trigger("above", 1000, 1));
        await app.CreateRuleAsync("Below", Trigger("below", 1000, 1440));
        await app.MeasureAsync(Washer, 2);
        app.Queries = 0;
        await app.CheckAsync();
        var forOne = app.Queries;

        for (var i = 0; i < 10; i++)
        {
            var device = $"device-{i}";
            await app.RegisterAsync(device);
            await app.CreateRuleAsync($"Above {i}", Trigger("above", 1000, 1, device));
            await app.CreateRuleAsync($"Below {i}", Trigger("below", 1000, 1440, device));
            await app.SendAsync(device, app.Now.AddMinutes(-1), app.Now, 2);
        }

        // The first check may save that a rule can run from now on.
        await app.CheckAsync();
        app.Queries = 0;
        await app.CheckAsync();

        forOne.Should().BePositive();
        app.Queries.Should().Be(forOne);
    }

    [Fact]
    public async Task RunningApi_ChecksTheRulesByItself()
    {
        await using var app = await TestApp.StartAsync();
        await app.RegisterAsync(Washer);
        var id = await app.CreateRuleAsync("Washing machine is done", Trigger("below", 5, 3));
        await app.MeasureAsync(Washer, 500);
        app.Now = app.Now.AddMinutes(3);
        await app.SendAsync(Washer, app.Now.AddMinutes(-3), app.Now, 2);

        await app.RestartAsync(withRuleWorker: true);
        for (var i = 0; i < 100 && (await app.AlertsAsync()).Count == 0; i++)
        {
            await Task.Delay(100);
        }

        (await app.AlertsAsync()).Should().ContainSingle();
        Has(await app.RuleAsync(id), "lastExecuted").Should().BeTrue();
    }

    /// <summary>In the collection of the other measurements, which run alone.</summary>
    [Collection(nameof(EnergyReportQueryTests))]
    public sealed class Measurement(ITestOutputHelper output)
    {
        /// <summary>The times are for people to compare. How much a check reads is what makes it slow.</summary>
        [Theory, InlineData("Sqlite"), SqlServerData]
        public async Task Check_With100DevicesThatReportEveryMinute_ReadsOnlyWhatItNeeds(string provider)
        {
            const int devices = 100;
            const int minutes = 3 * 24 * 60; // Longer than any rule looks back.
            await using var app = await TestApp.StartAsync(provider);
            // SQLite moves the copies below by whole seconds only.
            app.Now = app.Now.Date.AddDays(1);
            for (var i = 0; i < devices; i++)
            {
                await app.RegisterAsync($"device-{i}");
                await app.CreateRuleAsync($"Short {i}", Trigger("below", 5, 3, $"device-{i}"));
                await app.CreateRuleAsync($"Day {i}", Trigger("above", 100, 1440, $"device-{i}"), isEnabled: false);
            }

            await using var context = app.CreateContext();
            context.Database.SetCommandTimeout(TimeSpan.FromMinutes(5));
            var start = app.Now;
            app.Now = start.AddMinutes(minutes);
            await AddHistoryAsync(context, start, minutes);

            var everyRuleRuns = await TimeAsync(app);
            var idle = await TimeAsync(app, 10);
            await context.AutomationRules.Where(rule => rule.Name == "Day 0")
                .ExecuteUpdateAsync(rule => rule.SetProperty(r => r.IsActive, true));
            var withOneOfADay = await TimeAsync(app, 10);
            app.RowsRead = 0;
            await app.CheckAsync();
            var rowsRead = app.RowsRead;
            await context.AutomationRules.ExecuteUpdateAsync(rule => rule.SetProperty(r => r.IsActive, true));
            await app.CheckAsync();
            var withAllOfADay = await TimeAsync(app, 10);

            output.WriteLine($"Power rule check on {provider}, {await context.EnergyConsumptions.CountAsync():N0} readings, " +
                $"{devices} rules of 3 minutes: all run {everyRuleRuns}; none runs {idle}; " +
                $"and one rule of 24 hours {withOneOfADay}, {rowsRead:N0} rows; and {devices} rules of 24 hours {withAllOfADay}");
            (await context.DeviceAlerts.CountAsync()).Should().Be(devices);
            rowsRead.Should().BeInRange(devices * 60, devices * 60 + 3000, "only one device needs the readings of a day");
        }

        private static async Task<string> TimeAsync(TestApp app, int times = 1)
        {
            var milliseconds = new List<double>();
            for (var i = 0; i < times; i++)
            {
                var elapsed = Stopwatch.StartNew();
                await app.CheckAsync();
                milliseconds.Add(elapsed.Elapsed.TotalMilliseconds);
            }

            return times == 1 ? $"{milliseconds[0]:N0} ms" : $"{milliseconds.Min():N0} to {milliseconds.Max():N0} ms";
        }

        /// <summary>One reading a minute of 500 W for each device, and of 2 W in the last three minutes.</summary>
        private static async Task AddHistoryAsync(SmartHomeDbContext context, DateTime start, int minutes)
        {
            var devices = await context.SmartDevices.Select(device => device.Id).ToListAsync();
            context.AddRange(devices.Select(id => new DeviceEnergyConsumption
            {
                SmartHomeDeviceId = id,
                MeasurementTimestamp = start,
                IntervalEnd = start.AddMinutes(1),
                PowerConsumptionKilowattHours = 0.5m / 60
            }).AsEnumerable<object>());
            await context.SaveChangesAsync();

            var columns = context.Model.FindEntityType(typeof(DeviceEnergyConsumption))!.GetProperties()
                .Where(property => !property.IsPrimaryKey())
                .Select(property => property.GetColumnName())
                .ToArray();
            for (var copied = 1; copied < minutes; copied *= 2)
            {
                string Later(string column) => context.Database.IsSqlite()
                    ? $"strftime('%Y-%m-%d %H:%M:%S', {column}, '{copied} minutes')"
                    : $"DATEADD(minute, {copied}, {column})";
                var copy = $"INSERT INTO EnergyConsumptions ({string.Join(", ", columns)}) " +
                    $"SELECT {string.Join(", ", columns.Select(column => column is "MeasurementTimestamp" or "IntervalEnd" ? Later(column) : column))} " +
                    "FROM EnergyConsumptions WHERE MeasurementTimestamp < {0}";
                await context.Database.ExecuteSqlRawAsync(copy, start.AddMinutes(minutes - copied));
            }

            await context.EnergyConsumptions.Where(reading => reading.MeasurementTimestamp >= start.AddMinutes(minutes - 3))
                .ExecuteUpdateAsync(reading => reading.SetProperty(r => r.PowerConsumptionKilowattHours, 0.002m / 60));
        }
    }

    private static object Trigger(string comparison, double watts, int minutes, string deviceId = Washer) =>
        new { deviceId, comparison, watts, minutes };

    private static bool Has(JsonElement item, string property) => item.TryGetProperty(property, out _);

    private static string? Text(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) ? value.GetString() : null;

    private static bool? Flag(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) ? value.GetBoolean() : null;

    private sealed class TestApp : IAsyncDisposable
    {
        private readonly TestClock _clock = new();
        private readonly QueryHook _hook = new();
        private readonly string _adminPassword = $"test-{Guid.NewGuid():N}";
        private readonly string _provider;
        private readonly string _connection;
        private WebApplicationFactory<Program> _factory = new();
        private WebApplicationFactory<Program> _host = null!;

        private TestApp(string provider)
        {
            var name = $"power-rules-{Guid.NewGuid():N}";
            _provider = provider;
            _connection = provider == "SqlServer"
                ? new SqlConnectionStringBuilder(SqlServerDataAttribute.Connection) { InitialCatalog = name }.ConnectionString
                : $"Data Source={Path.Combine(Path.GetTempPath(), $"{name}.db")}";
        }

        public HttpClient Client { get; private set; } = null!;

        public DateTime Now
        {
            get => _clock.Now;
            set => _clock.Now = value;
        }

        /// <summary>Runs an action once, right after the next query on a table.</summary>
        public void AfterReading(string table, Func<Task> action) => (_hook.Table, _hook.Then) = (table, action);

        public bool HasActed => _hook.Then == null;

        public int Queries
        {
            get => _hook.Queries;
            set => _hook.Queries = value;
        }

        public int RowsRead
        {
            get => _hook.RowsRead;
            set => _hook.RowsRead = value;
        }

        public static async Task<TestApp> StartAsync(string provider = "Sqlite")
        {
            var app = new TestApp(provider);
            await app.StartHostAsync("Production", withRuleWorker: false);
            return app;
        }

        public async Task RestartAsync(string environment = "Production", bool withRuleWorker = false)
        {
            await _factory.DisposeAsync();
            _factory = new WebApplicationFactory<Program>();
            await StartHostAsync(environment, withRuleWorker);
        }

        private async Task StartHostAsync(string environment, bool withRuleWorker)
        {
            _host = _factory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment(environment);
                builder.UseSetting("Database:Provider", _provider);
                builder.UseSetting("ConnectionStrings:DefaultConnection", _connection);
                builder.UseSetting("ConnectionStrings:Redis", string.Empty);
                builder.UseSetting("JwtAuthentication:SecretKey", "integration-test-signing-key-not-used-in-production");
                builder.UseSetting("InitialAdmin:Password", _adminPassword);
                builder.UseSetting("Security:UseHttpsRedirection", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.AddSingleton<TimeProvider>(_clock);
                    services.AddInterceptor(_hook);
                    // The tests decide when the rules are checked, and the other workers have nothing to do here.
                    foreach (var worker in services.Where(service => service.ServiceType == typeof(IHostedService)
                        && service.ImplementationType?.Assembly == typeof(SmartHomeDbContext).Assembly
                        && !(withRuleWorker && service.ImplementationType == typeof(AutomationRuleProcessorService))).ToList())
                    {
                        services.Remove(worker);
                    }
                });
            });

            Client = _host.CreateClient();
            var response = await Client.PostAsJsonAsync("/api/v1/Auth/login", new { username = "admin", password = _adminPassword });
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        }

        public SmartHomeDbContext CreateContext()
        {
            var options = new DbContextOptionsBuilder<SmartHomeDbContext>();
            return new SmartHomeDbContext((_provider == "SqlServer"
                ? options.UseSqlServer(_connection)
                : options.UseSqlite(_connection)).Options);
        }

        public async Task RegisterAsync(string deviceId)
        {
            var response = await Client.PostAsJsonAsync("/api/v1/SmartDevices", new
            {
                uniqueDeviceIdentifier = deviceId,
                deviceFriendlyName = $"Device {deviceId}",
                manufacturerName = "Acme",
                deviceType = (int)DeviceCategory.EnergyMeter
            });
            response.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        public Task<HttpResponseMessage> PostRuleAsync(object rule) => Client.PostAsJsonAsync("/api/Automation/rules", rule);

        public async Task<int> CreateRuleAsync(string name, object trigger, bool isEnabled = true)
        {
            var response = await PostRuleAsync(new { name, trigger, isEnabled });
            response.StatusCode.Should().Be(HttpStatusCode.Created, "the answer was {0}", await response.Content.ReadAsStringAsync());
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        }

        public async Task UpdateRuleAsync(int id, object change)
        {
            var response = await Client.PutAsJsonAsync($"/api/Automation/rules/{id}", change);
            response.StatusCode.Should().Be(HttpStatusCode.OK, "the answer was {0}", await response.Content.ReadAsStringAsync());
        }

        public Task<JsonElement> RuleAsync(int id) => Client.GetFromJsonAsync<JsonElement>($"/api/Automation/rules/{id}");

        public async Task<List<JsonElement>> RulesAsync() =>
            (await Client.GetFromJsonAsync<List<JsonElement>>("/api/Automation/rules"))!;

        public async Task<List<JsonElement>> AlertsAsync() =>
            (await Client.GetFromJsonAsync<JsonElement>("/api/v1/Alerts?pageSize=100")).GetProperty("items").EnumerateArray().ToList();

        public async Task SendAsync(string deviceId, DateTime start, DateTime end, double averageWatts)
        {
            var response = await Client.PostAsJsonAsync("/api/Device/telemetry",
                new { deviceId, interval = new { start, end, averageWatts } });
            response.StatusCode.Should().Be(HttpStatusCode.Accepted, "the answer was {0}", await response.Content.ReadAsStringAsync());
        }

        /// <summary>Sends one reading for each of the next minutes, with two checks after each.</summary>
        public async Task MeasureAsync(string deviceId, params double[] wattsEachMinute)
        {
            foreach (var watts in wattsEachMinute)
            {
                Now = Now.AddMinutes(1);
                await SendAsync(deviceId, Now.AddMinutes(-1), Now, watts);
                await CheckAsync();
                await CheckAsync();
            }
        }

        public async Task CheckAsync()
        {
            await using var scope = _host.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IAutomationRuleEngine>().EvaluateRulesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await _factory.DisposeAsync();
            SqliteConnection.ClearAllPools();
            await using var context = CreateContext();
            await context.Database.EnsureDeletedAsync();
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTime Now { get; set; } = DateTime.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Counts queries and what they read, and can act right after one.</summary>
    private sealed class QueryHook : DbCommandInterceptor
    {
        public string Table { get; set; } = string.Empty;

        public Func<Task>? Then { get; set; }

        public int Queries { get; set; }

        public int RowsRead { get; set; }

        public override ValueTask<InterceptionResult> DataReaderClosingAsync(
            DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        {
            RowsRead += eventData.ReadCount;
            return ValueTask.FromResult(result);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            Queries++;
            if (Then is { } then && command.CommandText.Contains(Table))
            {
                Then = null;
                await then();
            }

            return result;
        }
    }
}
