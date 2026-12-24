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

    protected async Task OpenBrowserAsync(int width, int height, ColorScheme colors, string timeZone = "Asia/Kolkata", string locale = "en-GB")
    {
        _context = await _fixture.Browser.NewContextAsync(new()
        {
            BaseURL = _fixture.Address,
            ColorScheme = colors,
            Locale = locale,
            TimezoneId = timeZone,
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

    /// <summary>Call this before the page connects. The connection is the real one, and the test can add messages to it.</summary>
    protected async Task<IWebSocketRoute> ConnectionToAsync(string hub)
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

    /// <summary>Makes the page load its values again, within about two seconds.</summary>
    protected static void Report(IWebSocketRoute connection, string deviceId = LampId) =>
        connection.Send($$"""{"type":1,"target":"ReceiveStatusUpdate","arguments":["{{deviceId}}","online"]}""" + "\u001e");

    /// <summary>A phone shows only a part of a form, so the message must be next to the button that was pressed.</summary>
    protected async Task ExpectProblemAboveAsync(string button, string text)
    {
        var alert = _page.GetByRole(AriaRole.Alert);
        await Expect(alert).ToContainTextAsync(text);
        var problem = await alert.BoundingBoxAsync();
        var pressed = await _page.GetByRole(AriaRole.Button, new() { Name = button }).BoundingBoxAsync();
        (pressed!.Y - problem!.Y - problem.Height).Should().BeInRange(0, 40, "\"{0}\" belongs directly above \"{1}\"", text, button);
    }

    /// <summary>Adds a device without the form, a light if there is no other <paramref name="type"/>.</summary>
    /// <returns>The number in the address of its page.</returns>
    protected async Task<int> AddDeviceAsync(string id, string name, int type = 1, string? room = null)
    {
        using var client = await _fixture.SignedInHttpClientAsync();
        var response = await client.PostAsJsonAsync("/api/v1/SmartDevices", new
        {
            uniqueDeviceIdentifier = id,
            deviceFriendlyName = name,
            deviceType = type,
            physicalLocation = room,
            manufacturerName = "Acme",
            modelNumber = ""
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
    }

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
