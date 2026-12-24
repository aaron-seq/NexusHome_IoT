using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace NexusHome.IoT.Tests.Browser;

[Trait("Category", "Browser")]
[Trait("Component", "WebClient")]
public sealed class WebClientTests : IClassFixture<WebClientFixture>, IAsyncLifetime
{
    private const string Lamp = "Kitchen Smart Light";
    private const string LampId = "smart-light-01";
    private const string Meter = "Main Power Monitor";
    private const string MeterId = "energy-monitor-01";
    private const string SensorId = "motion-sensor-01";
    private const string TemporaryPassword = "temporary password 1";
    private const string OwnPassword = "a password of my own";
    private readonly WebClientFixture _fixture;
    private readonly ConcurrentQueue<string> _blocked = new();
    private IBrowserContext _context = null!;
    private IPage _page = null!;

    public WebClientTests(WebClientFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => OpenBrowserAsync(1280, 800, ColorScheme.Light);

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        _blocked.Should().BeEmpty("the content security policy must allow what the pages need");
    }

    [Fact]
    public async Task ClientRoutes_ServeTheClientAndServerRoutesKeepTheirAnswers()
    {
        using var anonymous = new HttpClient { BaseAddress = new Uri(_fixture.Address) };
        foreach (var path in new[] { "/", "/devices", "/devices/1", "/energy", "/automation" })
        {
            var response = await anonymous.GetAsync(path);
            response.StatusCode.Should().Be(HttpStatusCode.OK, "{0} is a page of the web client", path);
            (await response.Content.ReadAsStringAsync()).Should().Contain("blazor.webassembly.js");
            response.Headers.GetValues("Content-Security-Policy").Should().ContainSingle()
                .Which.Should().Contain("default-src 'self'").And.Contain("script-src 'self' 'wasm-unsafe-eval';").And.Contain("connect-src 'self';");
        }

        foreach (var path in new[] { "/api/nothing", "/hubs/nothing", "/health/nothing", "/swagger/nothing/here", "/missing.js" })
        {
            (await anonymous.GetAsync(path)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "{0} is not a page", path);
        }

        (await anonymous.GetStringAsync("/health/live")).Should().Be("Healthy");
        (await anonymous.GetStringAsync("/swagger/index.html")).Should().Contain("swagger-ui");

        using var signedIn = await _fixture.SignedInHttpClientAsync();
        (await signedIn.GetAsync("/api/nothing")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await signedIn.GetAsync("/api/v1/Auth/login")).StatusCode.Should().Be(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task ContentSecurityPolicy_StopsAddedScriptsAndLeavesSwaggerAlone()
    {
        await OpenAsync("/");
        await Expect(Heading("Sign in")).ToBeVisibleAsync();

        await _page.EvaluateAsync(
            "() => document.head.append(Object.assign(document.createElement('script'), { textContent: 'window.injected = true' }))");

        (await _page.EvaluateAsync<bool>("() => window.injected === true")).Should().BeFalse();
        await _page.WaitForTimeoutAsync(200);
        _blocked.Should().ContainSingle();
        _blocked.Clear();

        await OpenAsync("/swagger/index.html");
        await Expect(_page.Locator("#operations-tag-Auth")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task SignIn_ReturnsToTheRequestedPageAndSurvivesAReload()
    {
        await SignInAsync("/devices");
        await Expect(Heading("Devices")).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Switch)).ToHaveCountAsync(await SwitchCountAsync());

        await _page.ReloadAsync();

        await Expect(Heading("Devices")).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Switch, new() { Name = Lamp })).ToBeVisibleAsync();
        (await _page.EvaluateAsync<int>("() => Object.values({ ...localStorage, ...sessionStorage }).filter(v => v.includes('eyJ')).length"))
            .Should().Be(0, "the access token must not be stored where scripts can read it later");
    }

    [Fact]
    public async Task SignOut_EndsTheSessionInEveryTab()
    {
        await SignInAsync("/devices");
        var otherTab = await _context.NewPageAsync();
        await otherTab.GotoAsync("/energy");
        await Expect(otherTab.GetByRole(AriaRole.Heading, new() { Name = "Energy", Level = 1, Exact = true })).ToBeVisibleAsync();

        await _page.GetByRole(AriaRole.Link, new() { Name = "Account" }).ClickAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();

        await Expect(Heading("Sign in")).ToBeFocusedAsync();
        var otherSignIn = otherTab.GetByRole(AriaRole.Heading, new() { Name = "Sign in", Level = 1, Exact = true });
        await Expect(otherSignIn).ToBeVisibleAsync();
        await otherTab.ReloadAsync();
        await Expect(otherSignIn).ToBeVisibleAsync();
    }

    [Fact]
    public async Task RejectedToken_IsRefreshedOnceAndThenEndsTheSession()
    {
        await SignInAsync("/");
        var refreshes = 0;
        _page.Request += (_, request) => refreshes += request.Url.EndsWith("/api/v1/Auth/refresh") ? 1 : 0;
        await _page.RouteAsync("**/api/Automation/rules", route => route.FulfillAsync(new() { Status = 401 }));

        await GoToAsync("Rules");

        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Your session has ended");
        refreshes.Should().Be(1);
    }

    [Fact]
    public async Task TooManyRefreshes_AreExplainedAndDoNotEndTheSession()
    {
        await SignInAsync("/");
        await _page.RouteAsync("**/api/Automation/rules", route => route.FulfillAsync(new() { Status = 401 }), new() { Times = 1 });
        await _page.RouteAsync("**/api/v1/Auth/refresh", route => route.FulfillAsync(new() { Status = 429 }), new() { Times = 1 });

        await GoToAsync("Rules");
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Too many requests. Wait a minute, then try again.");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Try again" }).ClickAsync();
        await Expect(_page.GetByText("Evening Lights On")).ToBeVisibleAsync();
        await Expect(Heading("Rules")).ToBeFocusedAsync();

        await _page.RouteAsync("**/api/v1/Auth/refresh", route => route.FulfillAsync(new() { Status = 429 }), new() { Times = 1 });
        await _page.ReloadAsync();
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Could not load your session. Too many requests.");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Try again" }).ClickAsync();
        await Expect(Heading("Rules")).ToBeVisibleAsync();
    }

    // Browsers have no locks on a plain HTTP address, so the sign-out cannot wait for the refresh there.
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task SignOut_IsNotUndoneByARefreshInFlight(bool browserHasLocks, bool inAnotherTab)
    {
        if (!browserHasLocks)
        {
            await _context.AddInitScriptAsync("Object.defineProperty(navigator, 'locks', { value: undefined })");
        }

        await SignInAsync("/");
        var signOutTab = _page;
        if (inAnotherTab)
        {
            signOutTab = await _context.NewPageAsync();
            await signOutTab.GotoAsync("/account");
            await Expect(signOutTab.GetByRole(AriaRole.Button, new() { Name = "Sign out" })).ToBeVisibleAsync();
        }

        // The server has already renewed the session, but its answer is still on the way.
        var renewed = new TaskCompletionSource<int>();
        var deliver = new TaskCompletionSource();
        var delivered = new TaskCompletionSource();
        await _page.RouteAsync("**/api/v1/Auth/refresh", async route =>
        {
            var answer = await route.FetchAsync();
            renewed.TrySetResult(answer.Status);
            await deliver.Task;
            await route.FulfillAsync(new() { Response = answer });
            delivered.TrySetResult();
        });
        await _page.RouteAsync("**/api/Automation/rules", route => route.FulfillAsync(new() { Status = 401 }), new() { Times = 1 });
        await GoToAsync("Rules");
        (await renewed.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(200);

        if (!inAnotherTab)
        {
            await _page.GetByRole(AriaRole.Link, new() { Name = "Account" }).ClickAsync();
        }

        await signOutTab.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        if (!browserHasLocks)
        {
            await Expect(Heading("Sign in")).ToBeVisibleAsync();
        }

        deliver.SetResult();
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await Expect(Heading("Sign in")).ToBeVisibleAsync();
        await _page.WaitForTimeoutAsync(500);
        await Expect(Heading("Sign in")).ToBeVisibleAsync();
        await _page.UnrouteAllAsync();
        await _page.ReloadAsync();
        await Expect(Heading("Sign in")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Refresh_ForAnotherUserEndsTheSessionAndSendsNothingInTheirName()
    {
        await SignInAsync("/devices");
        await Expect(_page.GetByRole(AriaRole.Switch, new() { Name = Lamp })).ToBeVisibleAsync();
        await _page.RouteAsync("**/api/v1/Auth/refresh", AnswerAsSomeoneElseAsync);
        var commands = 0;
        await _page.RouteAsync("**/toggle*", route =>
        {
            commands++;
            return route.FulfillAsync(new() { Status = 401 });
        });

        await _page.GetByRole(AriaRole.Switch, new() { Name = Lamp }).ClickAsync();

        await Expect(Heading("Sign in")).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Someone else signed in");
        await Expect(_page.GetByText(Lamp)).ToHaveCountAsync(0);
        commands.Should().Be(1, "the command belongs to the first user");
    }

    [Fact]
    public async Task SignIn_AsAnotherUserEndsTheSessionInOtherTabs()
    {
        await SignInAsync("/devices");
        await Expect(_page.GetByRole(AriaRole.Switch, new() { Name = Lamp })).ToBeVisibleAsync();
        var firstTab = _page;
        _page = await _context.NewPageAsync();
        await _page.RouteAsync("**/api/v1/Auth/refresh", route => route.FulfillAsync(new() { Status = 401 }));
        await _page.RouteAsync("**/api/v1/Auth/login", AnswerAsSomeoneElseAsync);

        await SignInAsync("/account");

        await Expect(_page.GetByText("Signed in as someone-else")).ToBeVisibleAsync();
        await Expect(firstTab.GetByRole(AriaRole.Alert)).ToContainTextAsync("Someone else signed in");
        await Expect(firstTab.GetByText(Lamp)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task Password_CanBeChanged()
    {
        const string changed = "a longer demo password";
        await SignInAsync("/account");

        await ChangePasswordAsync("not-the-password", changed);
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("The current password is wrong");
        await ChangePasswordAsync(_fixture.Password, "too short");
        await Expect(_page.GetByText("Use at least 12 characters")).ToBeVisibleAsync();
        await ChangePasswordAsync(_fixture.Password, changed);
        await Expect(_page.GetByText("Password changed")).ToBeVisibleAsync();
        _fixture.Password = changed;
        await ScreenshotAsync("account-desktop-light");

        await _page.ReloadAsync();
        await Expect(Heading("Account")).ToBeVisibleAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await SubmitSignInAsync();
        await Expect(Heading("Account")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task FirstSignIn_AsksForAnOwnPassword()
    {
        var name = await _fixture.AddUserAsync(TemporaryPassword);
        await OpenAsync("/energy");
        await SubmitSignInAsync(TemporaryPassword, name);

        await Expect(Heading("Choose your own password")).ToBeFocusedAsync();
        await Expect(_page.GetByRole(AriaRole.Navigation)).ToHaveCountAsync(0);
        await _page.ReloadAsync();
        await ChangePasswordAsync(TemporaryPassword, TemporaryPassword, "Password you were given");
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Choose another password than the temporary one");
        await ChangePasswordAsync(TemporaryPassword, OwnPassword, "Password you were given");

        await Expect(Heading("Energy")).ToBeFocusedAsync();
        await Expect(_page.GetByTestId("energy-total")).ToBeVisibleAsync();
        await _page.ReloadAsync();
        await Expect(Heading("Energy")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Household_AddsChangesAndDisablesAccounts()
    {
        var name = $"Ravi-{Guid.NewGuid():N}"[..12];
        await SignInAsync("/account");
        await _page.GetByRole(AriaRole.Link, new() { Name = "Accounts of your household" }).ClickAsync();
        await Expect(Heading("Household")).ToBeVisibleAsync();
        var own = _page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = "Administrator, this is you" });
        await Expect(own.GetByRole(AriaRole.Heading)).ToHaveTextAsync("admin");
        await Expect(own.GetByRole(AriaRole.Switch)).ToHaveCountAsync(0);

        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a person" }).ClickAsync();
        await Expect(_page.GetByLabel("User name")).ToBeFocusedAsync();
        await AddAccountAsync("Ravi K", "too short");
        await Expect(_page.GetByText("Use only letters from a to z")).ToBeVisibleAsync();
        await Expect(_page.GetByText("Use at least 12 characters")).ToBeVisibleAsync();
        await AddAccountAsync("ADMIN", TemporaryPassword);
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("The account was not added. There is an account called ADMIN already.");
        await AddAccountAsync(name, TemporaryPassword);

        await Expect(_page.GetByText($"{name} can now sign in with the temporary password.")).ToBeVisibleAsync();
        await Expect(Heading("Household")).ToBeFocusedAsync();
        var row = _page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = name });
        await Expect(row).ToContainTextAsync("Has not chosen a password yet");
        await ScreenshotAsync("household-desktop-light");

        await row.GetByRole(AriaRole.Button, new() { Name = $"Make administrator: {name}" }).ClickAsync();
        await Expect(row.GetByRole(AriaRole.Button, new() { Name = $"Make user: {name}" })).ToBeFocusedAsync();
        (await AccountAsync(name)).GetProperty("role").GetString().Should().Be("Administrator");
        await _page.RouteAsync("**/api/v1/Accounts/*", route => route.FulfillAsync(new()
        {
            Status = 409, ContentType = "application/problem+json", Body = """{ "detail": "Nobody else could manage the accounts." }"""
        }), new() { Times = 1 });
        await row.GetByRole(AriaRole.Button, new() { Name = $"Make user: {name}" }).ClickAsync();
        await Expect(row.GetByRole(AriaRole.Alert)).ToHaveTextAsync($"The role of {name} was not changed. Nobody else could manage the accounts.");
        await Expect(row.GetByRole(AriaRole.Button, new() { Name = $"Make user: {name}" })).ToBeVisibleAsync();

        var canSignIn = row.GetByRole(AriaRole.Switch, new() { Name = $"{name} can sign in" });
        await canSignIn.ClickAsync();
        await Expect(row).ToContainTextAsync("cannot sign in");
        await Expect(canSignIn).ToHaveAttributeAsync("aria-checked", "false");
        (await AccountAsync(name)).GetProperty("isActive").GetBoolean().Should().BeFalse();
        await canSignIn.ClickAsync();
        await Expect(canSignIn).ToHaveAttributeAsync("aria-checked", "true");
        (await AccountAsync(name)).GetProperty("isActive").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task User_UsesSwitchesButIsNotOfferedWhatOnlyAnAdministratorCanDo()
    {
        var name = await _fixture.AddUserAsync(TemporaryPassword, OwnPassword);
        var refused = new ConcurrentQueue<string>();
        _page.Response += (_, response) =>
        {
            if (response.Status == 403)
            {
                refused.Enqueue(response.Url);
            }
        };
        await SignInAsync("/devices", OwnPassword, name);

        await SwitchLampAsync();
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Add a device" })).ToHaveCountAsync(0);
        await GoToAsync("Rules");
        // Both demo rules, one after the other.
        await Expect(_page.GetByText("Evening Lights On")).ToBeVisibleAsync();
        await Expect(_page.GetByText("Motion Detected Security")).ToBeVisibleAsync();
        await Expect(_page.GetByText("Does not run")).Not.ToHaveCountAsync(0);
        await Expect(_page.GetByRole(AriaRole.Main).GetByRole(AriaRole.Button)).ToHaveCountAsync(0);
        await Expect(_page.GetByRole(AriaRole.Switch)).ToHaveCountAsync(0);
        await ScreenshotAsync("rules-user");
        await GoToAsync("Alerts");
        await Expect(Heading("Alerts")).ToBeVisibleAsync();
        await _page.GetByRole(AriaRole.Link, new() { Name = "Account" }).ClickAsync();
        await Expect(_page.GetByText($"Signed in as {name}, a user")).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Accounts of your household" })).ToHaveCountAsync(0);
        foreach (var page in new[] { "/household", "/devices/new" })
        {
            await OpenAsync(page);
            await Expect(_page.GetByText("Only an administrator of your household can do this")).ToBeVisibleAsync();
            await Expect(_page.GetByRole(AriaRole.Textbox)).ToHaveCountAsync(0);
        }

        refused.Should().BeEmpty("the client must not ask for what the user may not see");
    }

    [Fact]
    public async Task WrongPassword_IsExplainedAndSignsNobodyIn()
    {
        await OpenAsync("/");

        await SubmitSignInAsync("not-the-password");

        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Wrong user name or password");
        await Expect(Heading("Sign in")).ToBeVisibleAsync();
        await ScreenshotAsync("sign-in-wrong-password");
    }

    [Fact]
    public async Task Home_ShowsWhatTheApiReports()
    {
        await SignInAsync("/");

        // The simulation adds readings once a minute, so ask the API again if one arrived in between.
        await EventuallyAsync(async () =>
        {
            await GoToAsync("Energy");
            await GoToAsync("Home");
            using var client = await _fixture.SignedInHttpClientAsync();
            var devices = await client.GetFromJsonAsync<JsonElement[]>("/api/Device");
            var today = DateTime.UtcNow.Date;
            var cost = await client.GetFromJsonAsync<JsonElement>($"/api/Energy/cost?from={today:yyyy-MM-dd}T00:00:00Z");
            var online = devices!.Where(d => d.GetProperty("isOnline").GetBoolean()).ToLookup(d => d.GetProperty("deviceId").GetString() == MeterId);
            var watts = online[false].Sum(d => d.GetProperty("powerConsumption").GetDecimal());
            var meterWatts = online[true].Single().GetProperty("powerConsumption").GetDecimal();

            await Expect(_page.GetByTestId("power-now")).ToHaveTextAsync($"{watts / 1000m:0.00} kW", new() { Timeout = 3000 });
            await Expect(_page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = Meter }))
                .ToContainTextAsync(meterWatts >= 1000 ? $"{meterWatts / 1000:0.00} kW" : $"{meterWatts:0.#} W", new() { Timeout = 3000 });
            var costToday = cost.GetProperty("dailyCosts")[0];
            var energy = costToday.GetProperty("consumption").GetDecimal() - costToday.GetProperty("meterConsumption").GetDecimal();
            await Expect(_page.GetByTestId("energy-today"))
                .ToHaveTextAsync(energy < 0.1m ? $"{energy * 1000:0.##} Wh" : $"{energy:0.00} kWh", new() { Timeout = 3000 });
        });

        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Kitchen" })).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Electrical Panel" })).ToHaveCountAsync(0);
        await Expect(_page.GetByText("switches are on. Your devices use")).ToBeVisibleAsync();
        await Expect(_page.GetByText("Costs roughly")).ToBeVisibleAsync();
        await ScreenshotAsync("home-desktop-light");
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
        await ScreenshotAsync("device-desktop-light");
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
            connection.Send("""{"type":1,"target":"ReceiveStatusUpdate","arguments":["smart-light-01","online"]}""" + "\u001e");
        }

        await _page.WaitForTimeoutAsync(5000);
        loads.Should().Be(1);
    }

    [Fact]
    public async Task Switch_KeepsTheNewStateOnlyWhenTheCommandWasSent()
    {
        await SignInAsync("/devices");
        var lampSwitch = _page.GetByRole(AriaRole.Switch, new() { Name = Lamp });
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "true");
        var answer = new TaskCompletionSource<RouteFulfillOptions>();
        await _page.RouteAsync("**/toggle*", async route => await route.FulfillAsync(await answer.Task));

        await lampSwitch.PressAsync("Space");
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "false");
        await Expect(lampSwitch).ToBeDisabledAsync();
        answer.SetResult(new() { Status = 503, ContentType = "application/json", Body = """{ "error": "The connection is down" }""" });

        await Expect(_page.GetByRole(AriaRole.Alert)).ToHaveTextAsync($"The command for {Lamp} could not be sent. The connection is down.");
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "true");
        await Expect(lampSwitch).ToBeEnabledAsync();
        await Expect(lampSwitch).ToBeFocusedAsync();
        await ScreenshotAsync("devices-command-not-sent");

        answer = new();
        answer.SetResult(new() { Status = 200, ContentType = "application/json", Body = """{ "isActive": false }""" });
        await lampSwitch.PressAsync("Space");

        await Expect(lampSwitch).ToBeEnabledAsync();
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", "false");
        await Expect(_page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task AddedDevice_IsStoredOfflineAndCannotBeAddedTwice()
    {
        var id = $"hall-lamp-{Guid.NewGuid():N}";
        await SignInAsync("/devices");

        await _page.GetByRole(AriaRole.Link, new() { Name = "Add a device" }).ClickAsync();
        await Expect(Heading("Add a device")).ToBeVisibleAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add device" }).ClickAsync();
        await Expect(_page.GetByText("Enter a name")).ToBeVisibleAsync();
        await FillDeviceAsync("Hall lamp", id);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add device" }).ClickAsync();

        await Expect(Heading("Hall lamp")).ToBeVisibleAsync();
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
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("already exists");
        await Expect(_page.GetByLabel("Name", new() { Exact = true })).ToHaveValueAsync("Second lamp");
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
        (await CopyAsync("the message")).Should().Be("""{"powerConsumption": 40}""");
        await ScreenshotAsync("device-waiting-desktop-light");

        using var client = await _fixture.SignedInHttpClientAsync();
        var example = (await CopyAsync("the example")).Replace("TOKEN", client.DefaultRequestHeaders.Authorization!.Parameter);
        using (var shell = Process.Start("bash", ["-c", $"{example} --silent --fail"]))
        {
            await shell.WaitForExitAsync();
            shell.ExitCode.Should().Be(0, "the example must work as it is, with a token");
        }

        (await connecting).Send($$"""{"type":1,"target":"ReceiveStatusUpdate","arguments":["{{id}}","online"]}""" + "\u001e");
        await Expect(_page.GetByText("40 W", new() { Exact = true })).ToBeVisibleAsync();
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
    public async Task Energy_ShowsTotalsForTheChosenDays()
    {
        await SignInAsync("/energy");

        await _page.GetByLabel("Period").SelectOptionAsync("custom");
        await _page.GetByLabel("From").FillAsync("2024-12-25");
        await _page.GetByLabel("To", new() { Exact = true }).FillAsync("2024-12-31");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Show", Exact = true }).ClickAsync();

        // Seven demo days: 24 h * (150 + 12 + 50 W) + 3 devices * 138 Wh = 5.502 kWh a day, and the meter 24 h * 1200 W + 138 Wh.
        await Expect(_page.GetByTestId("energy-total")).ToHaveTextAsync("38.51 kWh");
        await Expect(_page.GetByTestId("energy-cost")).ToHaveTextAsync("4.62");
        await Expect(_page.GetByText("A rough estimate without a currency")).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Img, new() { Name = "Energy per day" })).ToBeVisibleAsync();
        await _page.GetByText("Show as a table").ClickAsync();
        await Expect(_page.GetByRole(AriaRole.Table).GetByRole(AriaRole.Row)).ToHaveCountAsync(8);
        await Expect(_page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = "Living Room Thermostat" })).ToContainTextAsync("68%");
        await Expect(_page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = Meter })).ToHaveTextAsync($"{Meter}202.57 kWh");
        await ScreenshotAsync("energy-desktop-light");

        await _page.RouteAsync("**/api/Energy/forecast*", route => route.FulfillAsync(new()
        {
            ContentType = "application/json",
            Body = """{ "hasSufficientData": false, "forecast": [] }"""
        }));
        await _page.GetByRole(AriaRole.Button, new() { Name = "Show", Exact = true }).ClickAsync();
        await Expect(_page.GetByText("There is not enough history yet for a forecast")).ToBeVisibleAsync();

        await _page.GetByLabel("From").FillAsync("2020-01-01");
        await _page.GetByLabel("To", new() { Exact = true }).FillAsync("2020-01-02");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Show", Exact = true }).ClickAsync();
        await Expect(_page.GetByText("No readings in this period")).ToBeVisibleAsync();
        await Expect(_page.GetByTestId("energy-total")).ToHaveCountAsync(0);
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
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("The rule was not saved. smart-light-01 is a demo device");
        await _page.GetByLabel("Device", new() { Exact = true }).SelectOptionAsync(deviceId);
        await save.ClickAsync();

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
        await Expect(rule).ToHaveCountAsync(0);
        (await RuleAsync(name)).Should().BeNull();
    }

    [Fact]
    public async Task OldTextRule_DoesNotRunAndCanBeDeleted()
    {
        const string name = "Energy Saving Mode";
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
        await ScreenshotAsync("alerts-desktop-light");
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

    [Fact]
    public async Task StoppedApi_IsReportedAndThePageRecoversWithoutANewSignIn()
    {
        await SignInAsync("/");
        await Expect(_page.GetByTestId("power-now")).ToBeVisibleAsync();

        await _fixture.StopApiAsync();
        try
        {
            await GoToAsync("Devices");
            await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("NexusHome cannot be reached");
            await Expect(_page.GetByText("No devices yet")).ToHaveCountAsync(0);
            await Expect(_page.GetByRole(AriaRole.Switch)).ToHaveCountAsync(0);
            await ScreenshotAsync("devices-api-stopped");
        }
        finally
        {
            await _fixture.StartApiAsync();
        }

        // Development signs with a new random key after a restart, so the API refuses the old access token.
        await _page.GetByRole(AriaRole.Button, new() { Name = "Try again" }).ClickAsync();
        await Expect(_page.GetByRole(AriaRole.Switch, new() { Name = Lamp })).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
        await Expect(Heading("Devices")).ToBeFocusedAsync();
    }

    [Fact]
    public async Task ExpiredSession_AsksToSignInAndReturnsToThePage()
    {
        await SignInAsync("/automation");
        await Expect(_page.GetByText("Evening Lights On")).ToBeVisibleAsync();

        // Without the cookie nothing can replace the access token, which the restarted API refuses.
        await _context.ClearCookiesAsync();
        await _fixture.StopApiAsync();
        await _fixture.StartApiAsync();
        await GoToAsync("Energy");

        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Your session has ended");
        await ScreenshotAsync("session-ended");
        await SubmitSignInAsync();
        await Expect(Heading("Energy")).ToBeVisibleAsync();
        await Expect(_page.GetByTestId("energy-total")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Theme_FollowsTheSystemUntilOneIsChosenAndIsRemembered()
    {
        await _context.DisposeAsync();
        await OpenBrowserAsync(1280, 800, ColorScheme.Dark);
        await SignInAsync("/");
        (await ThemeAsync()).Should().Be("dark");

        await _page.GetByLabel("Theme").SelectOptionAsync("light");
        (await ThemeAsync()).Should().Be("light");

        await _page.ReloadAsync();
        await Expect(_page.GetByLabel("Theme")).ToHaveValueAsync("light");
        (await ThemeAsync()).Should().Be("light");
    }

    [Theory]
    [InlineData(320, ColorScheme.Light)]
    [InlineData(375, ColorScheme.Dark)]
    // A screen of 1280 px at 200% zoom.
    [InlineData(640, ColorScheme.Light)]
    [InlineData(1280, ColorScheme.Dark)]
    public async Task EveryPage_FitsTheScreenAndIsAccessible(int width, ColorScheme colors)
    {
        await _fixture.RemoveAlertsAsync();
        await _fixture.AddAlertAsync(Lamp, new DateTime(2026, 1, 3, 5, 43, 0, DateTimeKind.Utc));
        await _context.DisposeAsync();
        await OpenBrowserAsync(width, 800, colors);
        var name = $"{width}-{colors}".ToLowerInvariant();
        await OpenAsync("/");
        await Expect(Heading("Sign in")).ToBeVisibleAsync();
        await CheckPageAsync("sign-in");
        await SubmitSignInAsync();

        foreach (var (link, ready) in new[]
        {
            ("Home", _page.GetByTestId("power-now")),
            ("Devices", _page.GetByRole(AriaRole.Switch, new() { Name = Lamp })),
            ("Energy", _page.GetByTestId("energy-total")),
            ("Alerts", _page.GetByText("Stopped reporting on 3 Jan 2026 at 11:13")),
            ("Rules", _page.GetByText("Evening Lights On"))
        })
        {
            await GoToAsync(link);
            await Expect(ready).ToBeVisibleAsync();
            await ScreenshotAsync($"{link}-{name}".ToLowerInvariant());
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
        await ScreenshotAsync($"device-waiting-{name}");
        await CheckPageAsync("new device");
        await GoToAsync("Devices");
        await _page.GetByRole(AriaRole.Link, new() { Name = Lamp }).ClickAsync();
        await Expect(_page.GetByText("Energy in the last 24 hours")).ToBeVisibleAsync();
        await ScreenshotAsync($"device-{name}");
        await CheckPageAsync("device");
        await _page.GetByRole(AriaRole.Link, new() { Name = "Account" }).ClickAsync();
        await Expect(Heading("Account")).ToBeVisibleAsync();
        await ScreenshotAsync($"account-{name}");
        await CheckPageAsync("account");
        await _page.GetByRole(AriaRole.Link, new() { Name = "Accounts of your household" }).ClickAsync();
        await Expect(_page.GetByText("Administrator, this is you")).ToBeVisibleAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a person" }).ClickAsync();
        await ScreenshotAsync($"household-{name}");
        await CheckPageAsync("household");

        var newcomer = await _fixture.AddUserAsync(TemporaryPassword);
        await _page.GetByRole(AriaRole.Link, new() { Name = "Account", Exact = true }).ClickAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await SubmitSignInAsync(TemporaryPassword, newcomer);
        await Expect(Heading("Choose your own password")).ToBeVisibleAsync();
        await ScreenshotAsync($"first-password-{name}");
        await CheckPageAsync("first password");
    }

    // A check of our own instead of the axe-core package. It covers what the design can break
    // unnoticed: contrast in both themes, names, touch targets, headings, landmarks, overflow,
    // broken words, words that only an administrator of servers knows, and use with a keyboard.
    private async Task CheckPageAsync(string page)
    {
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
        problems.Should().BeEmpty("the {0} page must be usable by everyone", page);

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
            await _page.Keyboard.PressAsync("Tab");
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

    private async Task OpenBrowserAsync(int width, int height, ColorScheme colors)
    {
        _context = await _fixture.Browser.NewContextAsync(new()
        {
            BaseURL = _fixture.Address,
            ColorScheme = colors,
            Locale = "en-GB",
            TimezoneId = "Asia/Kolkata",
            ViewportSize = new() { Width = width, Height = height }
        });
        _context.SetDefaultTimeout(15_000);
        _context.Console += (_, message) =>
        {
            if (message.Text.Contains("Content Security Policy"))
            {
                _blocked.Enqueue(message.Text);
            }
        };
        _page = await _context.NewPageAsync();
    }

    private async Task OpenAsync(string path)
    {
        var response = await _page.GotoAsync(path);
        response!.Status.Should().Be(200, "the API serves the web client");
    }

    private async Task SignInAsync(string path, string? password = null, string userName = "admin")
    {
        await OpenAsync(path);
        await SubmitSignInAsync(password, userName);
        await Expect(_page.GetByRole(AriaRole.Navigation)).ToBeVisibleAsync();
    }

    private async Task SubmitSignInAsync(string? password = null, string userName = "admin")
    {
        await _page.GetByLabel("User name").FillAsync(userName);
        await _page.GetByLabel("Password").FillAsync(password ?? _fixture.Password);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).ClickAsync();
    }

    private async Task AddAccountAsync(string name, string password)
    {
        await _page.GetByLabel("User name").FillAsync(name);
        await _page.GetByLabel("Temporary password").FillAsync(password);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add account" }).ClickAsync();
    }

    private async Task ChangePasswordAsync(string current, string replacement, string currentLabel = "Current password")
    {
        await _page.GetByLabel(currentLabel).FillAsync(current);
        await _page.GetByLabel("New password", new() { Exact = true }).FillAsync(replacement);
        await _page.GetByLabel("New password again").FillAsync(replacement);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Change password" }).ClickAsync();
    }

    private async Task SwitchLampAsync()
    {
        await _fixture.WaitUntilTheApiIsAtTheBrokerAsync();
        var before = await LampIsActiveAsync();
        var lampSwitch = _page.GetByRole(AriaRole.Switch, new() { Name = Lamp });
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", before ? "true" : "false");

        await PressAsync(lampSwitch, expected: !before);

        (await LampIsActiveAsync()).Should().Be(!before);
    }

    private static async Task PressAsync(ILocator pressed, bool expected)
    {
        await pressed.Page.RunAndWaitForResponseAsync(() => pressed.ClickAsync(), new Regex("/toggle"));
        await Expect(pressed).ToBeEnabledAsync();
        await Expect(pressed).ToHaveAttributeAsync("aria-checked", expected ? "true" : "false");
    }

    private IEnumerable<string?> LampCommands() =>
        _fixture.Commands.Where(sent => sent.Topic.Split('/').Contains(LampId)).Select(sent => sent.Command);

    /// <summary>Call this before the page connects. The connection is the real one, and the test can add messages to it.</summary>
    private async Task<IWebSocketRoute> ConnectionToAsync(string hub)
    {
        var connected = new TaskCompletionSource<IWebSocketRoute>();
        await _page.RouteWebSocketAsync(new Regex($"/hubs/{hub}"), socket =>
            socket.ConnectToServer().OnMessage(message =>
            {
                // The server's first message completes the handshake.
                socket.Send(message.Text!);
                connected.TrySetResult(socket);
            }));
        return await connected.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    private async Task FillDeviceAsync(string name, string id)
    {
        await _page.GetByLabel("Name", new() { Exact = true }).FillAsync(name);
        await _page.GetByLabel("Device ID").FillAsync(id);
        await _page.GetByLabel("Type").SelectOptionAsync(new SelectOptionValue { Label = "Light" });
        await _page.GetByLabel("Room").FillAsync("Hall");
        await _page.GetByLabel("Manufacturer").FillAsync("Acme");
    }

    // Development has only one account, so the real answer gets another name.
    private static async Task AnswerAsSomeoneElseAsync(IRoute route)
    {
        var answer = await route.FetchAsync();
        await route.FulfillAsync(new()
        {
            Response = answer,
            Body = Regex.Replace(await answer.TextAsync(), "\"username\":\"[^\"]*\"", "\"username\":\"someone-else\"")
        });
    }

    // Not exact: the name of Alerts includes how many are open.
    private Task GoToAsync(string page) =>
        _page.GetByRole(AriaRole.Navigation).GetByRole(AriaRole.Link, new() { Name = page }).ClickAsync();

    private ILocator Heading(string name) => _page.GetByRole(AriaRole.Heading, new() { Name = name, Level = 1, Exact = true });

    private Task<string> ThemeAsync() => _page.EvaluateAsync<string>("() => document.documentElement.dataset.theme");

    // The browser runs in India. Not on the same day there, the text has a date too.
    private static Regex StoppedReporting(DateTime utc) => new($"Stopped reporting .*at {utc.AddHours(5.5):HH:mm}");

    /// <summary>Of all devices except those that only measure.</summary>
    private async Task<int> SwitchCountAsync()
    {
        using var client = await _fixture.SignedInHttpClientAsync();
        var devices = await client.GetFromJsonAsync<JsonElement[]>("/api/Device");
        return devices!.Count(device => device.GetProperty("deviceId").GetString() is not (MeterId or SensorId));
    }

    private async Task<bool> LampIsActiveAsync()
    {
        using var client = await _fixture.SignedInHttpClientAsync();
        return (await client.GetFromJsonAsync<JsonElement>($"/api/Device/{LampId}")).GetProperty("isActive").GetBoolean();
    }

    private async Task<JsonElement> AccountAsync(string name)
    {
        using var client = await _fixture.SignedInHttpClientAsync();
        var accounts = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/Accounts");
        return accounts!.Single(account => account.GetProperty("username").GetString() == name);
    }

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

    private async Task ScreenshotAsync(string name)
    {
        if (Environment.GetEnvironmentVariable("SCREENSHOT_DIRECTORY") is { Length: > 0 } directory)
        {
            await _page.ScreenshotAsync(new()
            {
                Path = Path.Combine(directory, Regex.Replace(name, "[^a-z0-9-]", "-") + ".png"),
                FullPage = true
            });
        }
    }
}
