using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace NexusHome.IoT.Tests.Browser;

/// <summary>One page of its own for every test. Each class has its own API, broker and Chrome, so the classes run side by side.</summary>
public abstract class WebClientTestBase : IClassFixture<WebClientFixture>, IAsyncLifetime
{
    protected const string Lamp = "Kitchen Smart Light";
    protected const string LampId = "smart-light-01";
    protected const string MeterId = "energy-monitor-01";
    protected const string TemporaryPassword = "temporary password 1";
    protected readonly WebClientFixture _fixture;
    protected readonly ConcurrentQueue<string> _blocked = new();
    protected IBrowserContext _context = null!;
    protected IPage _page = null!;

    protected WebClientTestBase(WebClientFixture fixture) => _fixture = fixture;

    public Task InitializeAsync() => OpenBrowserAsync(1280, 800, ColorScheme.Light);

    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        _blocked.Should().BeEmpty("the content security policy must allow what the pages need");
    }

    protected async Task OpenBrowserAsync(int width, int height, ColorScheme colors)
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

    protected async Task OpenAsync(string path)
    {
        var response = await _page.GotoAsync(path);
        response!.Status.Should().Be(200, "the API serves the web client");
    }

    protected async Task SignInAsync(string path, string? password = null, string userName = "admin")
    {
        await OpenAsync(path);
        await SubmitSignInAsync(password, userName);
        await Expect(_page.GetByRole(AriaRole.Navigation)).ToBeVisibleAsync();
    }

    protected async Task SubmitSignInAsync(string? password = null, string userName = "admin")
    {
        await _page.GetByLabel("User name").FillAsync(userName);
        await _page.GetByLabel("Password").FillAsync(password ?? _fixture.Password);
        await _page.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).ClickAsync();
    }

    protected async Task SwitchLampAsync()
    {
        await _fixture.WaitUntilTheApiIsAtTheBrokerAsync();
        var before = await LampIsActiveAsync();
        var lampSwitch = _page.GetByRole(AriaRole.Switch, new() { Name = Lamp });
        await Expect(lampSwitch).ToHaveAttributeAsync("aria-checked", before ? "true" : "false");

        await PressAsync(lampSwitch, expected: !before);

        (await LampIsActiveAsync()).Should().Be(!before);
    }

    protected static async Task PressAsync(ILocator pressed, bool expected)
    {
        await pressed.Page.RunAndWaitForResponseAsync(() => pressed.ClickAsync(), new Regex("/toggle"));
        await Expect(pressed).ToBeEnabledAsync();
        await Expect(pressed).ToHaveAttributeAsync("aria-checked", expected ? "true" : "false");
    }

    // Not exact: the name of Alerts includes how many are open.
    protected Task GoToAsync(string page) =>
        _page.GetByRole(AriaRole.Navigation).GetByRole(AriaRole.Link, new() { Name = page }).ClickAsync();

    protected ILocator Heading(string name) => _page.GetByRole(AriaRole.Heading, new() { Name = name, Level = 1, Exact = true });

    protected async Task<bool> LampIsActiveAsync()
    {
        using var client = await _fixture.SignedInHttpClientAsync();
        return (await client.GetFromJsonAsync<JsonElement>($"/api/Device/{LampId}")).GetProperty("isActive").GetBoolean();
    }

    protected async Task ScreenshotAsync(string name)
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
