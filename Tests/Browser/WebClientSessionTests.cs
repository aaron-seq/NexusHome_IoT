using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace NexusHome.IoT.Tests.Browser;

/// <summary>Who is signed in, what they may do, and what happens when the API is away.</summary>
[Trait("Category", "Browser")]
[Trait("Component", "WebClient")]
public sealed class WebClientSessionTests(WebClientFixture fixture) : WebClientTestBase(fixture)
{
    private const string SensorId = "motion-sensor-01";
    private const string OwnPassword = "a password of my own";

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

        await _page.RunAndWaitForConsoleMessageAsync(
            () => _page.EvaluateAsync(
                "() => document.head.append(Object.assign(document.createElement('script'), { textContent: 'window.injected = true' }))"),
            new() { Predicate = message => message.Text.Contains("Content Security Policy") });

        (await _page.EvaluateAsync<bool>("() => window.injected === true")).Should().BeFalse();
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
        var rule = $"Refreshed {Guid.NewGuid():N}";
        await _fixture.AddTextRuleAsync(rule);
        await SignInAsync("/");
        await _page.RouteAsync("**/api/Automation/rules", route => route.FulfillAsync(new() { Status = 401 }), new() { Times = 1 });
        await _page.RouteAsync("**/api/v1/Auth/refresh", route => route.FulfillAsync(new() { Status = 429 }), new() { Times = 1 });

        await GoToAsync("Rules");
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Too many requests. Wait a minute, then try again.");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Try again" }).ClickAsync();
        await Expect(_page.GetByText(rule)).ToBeVisibleAsync();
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
    public async Task DisabledAccount_IsSignedOutAndCannotSignIn()
    {
        var name = await _fixture.AddUserAsync(TemporaryPassword, OwnPassword);
        await SignInAsync("/devices", OwnPassword, name);
        using var administrator = await _fixture.SignedInHttpClientAsync();
        var id = (await AccountAsync(name)).GetProperty("id").GetInt32();
        (await administrator.PatchAsJsonAsync($"/api/v1/Accounts/{id}", new { isActive = false })).EnsureSuccessStatusCode();

        await GoToAsync("Energy");
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Your session has ended");
        await SubmitSignInAsync(OwnPassword, name);

        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Wrong user name or password");
        await Expect(Heading("Sign in")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task PasswordChangedOnAnotherDevice_AsksForTheNewOne()
    {
        const string changed = "changed on another device";
        var name = await _fixture.AddUserAsync(TemporaryPassword, OwnPassword);
        await SignInAsync("/devices", OwnPassword, name);
        using var otherDevice = await _fixture.SignedInHttpClientAsync(name, OwnPassword);
        (await otherDevice.PostAsJsonAsync("/api/v1/Auth/change-password", new { currentPassword = OwnPassword, newPassword = changed }))
            .EnsureSuccessStatusCode();

        await GoToAsync("Energy");
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Your session has ended");
        await SubmitSignInAsync(changed, name);

        await Expect(Heading("Energy")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Password_CanBeChanged()
    {
        const string changed = "a longer demo password";
        await SignInAsync("/account");

        await ChangePasswordAsync("not-the-password", changed);
        await ExpectProblemAboveAsync("Change password", "The current password is wrong");
        await ChangePasswordAsync(_fixture.Password, "too short");
        await Expect(_page.GetByText("Use at least 12 characters")).ToBeVisibleAsync();
        await ChangePasswordAsync(_fixture.Password, changed);
        await Expect(_page.GetByText("Password changed. Your other devices are signed out.")).ToBeVisibleAsync();
        _fixture.Password = changed;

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
        var otherTab = await _context.NewPageAsync();
        await otherTab.GotoAsync("/devices");
        await Expect(otherTab.GetByRole(AriaRole.Heading, new() { Name = "Choose your own password" })).ToBeVisibleAsync();
        await _page.ReloadAsync();
        await ChangePasswordAsync(TemporaryPassword, TemporaryPassword, "Password you were given");
        await Expect(_page.GetByRole(AriaRole.Alert)).ToContainTextAsync("Choose another password than the temporary one");
        await ChangePasswordAsync(TemporaryPassword, OwnPassword, "Password you were given");

        await Expect(Heading("Energy")).ToBeFocusedAsync();
        await Expect(_page.GetByTestId("energy-total")).ToBeVisibleAsync();
        await Expect(otherTab.GetByRole(AriaRole.Switch, new() { Name = Lamp })).ToBeVisibleAsync();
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
        await ExpectProblemAboveAsync("Add account", "The account was not added. There is an account called ADMIN already.");
        await AddAccountAsync(name, TemporaryPassword);

        await Expect(_page.GetByText($"{name} can now sign in.")).ToBeVisibleAsync();
        await Expect(_page.GetByText(TemporaryPassword, new() { Exact = true })).ToBeVisibleAsync();
        await Expect(_page.GetByText("nobody can look up the password later")).ToBeVisibleAsync();
        await Expect(Heading("Household")).ToBeFocusedAsync();
        var row = _page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = name });
        await Expect(row).ToContainTextAsync("Has not chosen a password yet");
        await ScreenshotAsync("household-desktop-light");

        var makeAdministrator = row.GetByRole(AriaRole.Button, new() { Name = $"Make administrator: {name}" });
        await makeAdministrator.ClickAsync();
        await row.GetByRole(AriaRole.Button, new() { Name = "Keep as user" }).ClickAsync();
        await Expect(makeAdministrator).ToBeFocusedAsync();
        (await AccountAsync(name)).GetProperty("role").GetString().Should().Be("User");
        await Expect(_page.GetByText(TemporaryPassword, new() { Exact = true })).ToHaveCountAsync(0);
        await makeAdministrator.ClickAsync();
        await row.GetByRole(AriaRole.Button, new() { Name = "Yes, make administrator" }).ClickAsync();
        await Expect(row.GetByRole(AriaRole.Button, new() { Name = $"Make user: {name}" })).ToBeFocusedAsync();
        (await AccountAsync(name)).GetProperty("role").GetString().Should().Be("Administrator");
        await _page.RouteAsync("**/api/v1/Accounts/*", route => route.FulfillAsync(new()
        {
            Status = 409,
            ContentType = "application/problem+json",
            Body = """{ "detail": "Nobody else could manage the accounts." }"""
        }), new() { Times = 1 });
        await row.GetByRole(AriaRole.Button, new() { Name = $"Make user: {name}" }).ClickAsync();
        await Expect(row.GetByRole(AriaRole.Alert)).ToHaveTextAsync($"The role of {name} was not changed. Nobody else could manage the accounts.");
        await Expect(row.GetByRole(AriaRole.Button, new() { Name = $"Make user: {name}" })).ToBeVisibleAsync();

        var canSignIn = row.GetByRole(AriaRole.Switch, new() { Name = $"{name} can sign in" });
        await Expect(canSignIn).ToContainTextAsync("Can sign in");
        await canSignIn.ClickAsync();
        await Expect(row).ToContainTextAsync("cannot sign in");
        await Expect(canSignIn).ToHaveAttributeAsync("aria-checked", "false");
        (await AccountAsync(name)).GetProperty("isActive").GetBoolean().Should().BeFalse();
        await canSignIn.ClickAsync();
        await Expect(canSignIn).ToHaveAttributeAsync("aria-checked", "true");
        (await AccountAsync(name)).GetProperty("isActive").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Household_ShowsWhatChangedElsewhereAndKeepsWhatSomebodyTypes()
    {
        var connecting = ConnectionToAsync("deviceStatus");
        await SignInAsync("/household");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a person" }).ClickAsync();
        var userName = _page.GetByLabel("User name");
        await userName.PressSequentiallyAsync("Rav");

        var elsewhere = await _fixture.AddUserAsync(TemporaryPassword);
        Report(await connecting);

        await Expect(_page.GetByRole(AriaRole.Heading, new() { Name = elsewhere })).ToBeVisibleAsync();
        await Expect(userName).ToBeFocusedAsync();
        await Expect(userName).ToHaveValueAsync("Rav");
    }

    [Fact]
    public async Task Household_ClosesAQuestionThatSomebodyElseAnswered()
    {
        var name = await _fixture.AddUserAsync(TemporaryPassword);
        var connecting = ConnectionToAsync("deviceStatus");
        await SignInAsync("/household");
        var row = _page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = name });
        await row.GetByRole(AriaRole.Button, new() { Name = $"Make administrator: {name}" }).ClickAsync();
        var yes = row.GetByRole(AriaRole.Button, new() { Name = "Yes, make administrator" });
        await Expect(yes).ToBeVisibleAsync();

        using var administrator = await _fixture.SignedInHttpClientAsync();
        var id = (await AccountAsync(name)).GetProperty("id").GetInt32();
        (await administrator.PatchAsJsonAsync($"/api/v1/Accounts/{id}", new { role = "Administrator" })).EnsureSuccessStatusCode();
        Report(await connecting);

        await Expect(row.GetByText("Administrator", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(yes).ToHaveCountAsync(0);
        await Expect(row.GetByRole(AriaRole.Button, new() { Name = $"Make user: {name}" })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Household_ErrorOfARoleIsNotShownInTheForm()
    {
        var name = await _fixture.AddUserAsync(TemporaryPassword);
        await _page.RouteAsync("**/api/v1/Accounts/*", route => route.FulfillAsync(new() { Status = 500 }), new() { Times = 2 });
        await SignInAsync("/household");
        var addPerson = _page.GetByRole(AriaRole.Button, new() { Name = "Add a person" });
        await addPerson.ClickAsync();
        var row = _page.GetByRole(AriaRole.Listitem).Filter(new() { HasText = name });
        var ask = row.GetByRole(AriaRole.Button, new() { Name = $"Make administrator: {name}" });
        var yes = row.GetByRole(AriaRole.Button, new() { Name = "Yes, make administrator" });
        await ask.ClickAsync();
        await yes.ClickAsync();
        await Expect(row.GetByRole(AriaRole.Alert)).ToContainTextAsync($"The role of {name} was not changed.");

        await ask.ClickAsync();
        await Expect(yes).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);

        await yes.ClickAsync();
        await Expect(row.GetByRole(AriaRole.Alert)).ToBeVisibleAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await addPerson.ClickAsync();
        await Expect(_page.GetByLabel("User name")).ToBeVisibleAsync();
        await Expect(_page.GetByRole(AriaRole.Alert)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task TemporaryPassword_WorksExactlyAsItIsShown()
    {
        var name = $"Ravi-{Guid.NewGuid():N}"[..12];
        await SignInAsync("/household");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a person" }).ClickAsync();
        await AddAccountAsync(name, "eleven-char ");
        await Expect(_page.GetByText("Use at least 12 characters")).ToBeVisibleAsync();
        await AddAccountAsync(name, "  three  words here ");
        await Expect(_page.GetByText($"{name} can now sign in.")).ToBeVisibleAsync();

        // As a person sees it, and not as it is in the page.
        var shown = await _page.Locator("dt:has-text('Temporary password') + dd").InnerTextAsync();
        shown.Should().Be("three  words here");
        await _context.DisposeAsync();
        await OpenBrowserAsync(1280, 800, ColorScheme.Light);
        await OpenAsync("/");
        await SubmitSignInAsync(shown, name);
        await Expect(Heading("Choose your own password")).ToBeVisibleAsync();
        await ChangePasswordAsync(shown, OwnPassword, "Password you were given");
        await Expect(Heading("Home")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Household_LateAnswerLeavesTheNextForm()
    {
        var first = $"first-{Guid.NewGuid():N}"[..14];
        var release = new TaskCompletionSource();
        await _page.RouteAsync("**/api/v1/Accounts", async route =>
        {
            if (route.Request.Method == "POST")
            {
                await release.Task;
            }

            await route.ContinueAsync();
        });
        await SignInAsync("/household");
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a person" }).ClickAsync();
        await AddAccountAsync(first, TemporaryPassword);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Cancel" }).ClickAsync();
        await _page.GetByRole(AriaRole.Button, new() { Name = "Add a person" }).ClickAsync();
        await _page.GetByLabel("User name").FillAsync("second");

        release.SetResult();

        await Expect(_page.GetByRole(AriaRole.Heading, new() { Name = first })).ToBeVisibleAsync();
        await Expect(_page.GetByLabel("User name")).ToHaveValueAsync("second", new() { Timeout = 1000 });
    }

    [Fact]
    public async Task User_UsesSwitchesButIsNotOfferedWhatOnlyAnAdministratorCanDo()
    {
        var suffix = $"{Guid.NewGuid():N}"[..8];
        await _fixture.AddTextRuleAsync($"Evening {suffix}");
        await _fixture.AddTextRuleAsync($"Morning {suffix}");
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
        await SwitchLampAsync();
        await Expect(_page.GetByRole(AriaRole.Link, new() { Name = "Add a device" })).ToHaveCountAsync(0);
        await GoToAsync("Rules");
        // Both, one after the other.
        await Expect(_page.GetByText($"Evening {suffix}")).ToBeVisibleAsync();
        await Expect(_page.GetByText($"Morning {suffix}")).ToBeVisibleAsync();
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

        await ExpectProblemAboveAsync("Sign in", "Wrong user name or password");
        await Expect(Heading("Sign in")).ToBeVisibleAsync();
        await ScreenshotAsync("sign-in-wrong-password");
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
        await Expect(Heading("Rules")).ToBeVisibleAsync();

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

    private Task<string> ThemeAsync() => _page.EvaluateAsync<string>("() => document.documentElement.dataset.theme");

    /// <summary>Of all devices except those that only measure.</summary>
    private async Task<int> SwitchCountAsync()
    {
        using var client = await _fixture.SignedInHttpClientAsync();
        var devices = await client.GetFromJsonAsync<JsonElement[]>("/api/Device");
        return devices!.Count(device => device.GetProperty("deviceId").GetString() is not (MeterId or SensorId));
    }

    private async Task<JsonElement> AccountAsync(string name)
    {
        using var client = await _fixture.SignedInHttpClientAsync();
        var accounts = await client.GetFromJsonAsync<JsonElement[]>("/api/v1/Accounts");
        return accounts!.Single(account => account.GetProperty("username").GetString() == name);
    }
}
