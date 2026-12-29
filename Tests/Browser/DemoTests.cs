using FluentAssertions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace NexusHome.IoT.Tests.Browser;

/// <summary>
/// Looks at the running demo. demo/smoke-test.sh starts it in CI; elsewhere these tests are skipped.
/// </summary>
[Trait("Category", "Browser")]
[Trait("Component", "Demo")]
public sealed class DemoTests
{
    [DemoFact]
    public async Task Dashboard_ShowsChangingValuesOfThreeDevices()
    {
        const string setting = "InitialAdmin__Password=";
        var password = File.ReadLines(DemoFactAttribute.Secrets!).Single(line => line.StartsWith(setting, StringComparison.Ordinal))[setting.Length..];
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Channel = "chrome" });
        var page = await browser.NewPageAsync(new()
        {
            BaseURL = "http://127.0.0.1:5080",
            ColorScheme = ColorScheme.Light,
            Locale = "en-GB",
            ViewportSize = new() { Width = 1280, Height = 720 }
        });

        await page.GotoAsync("/devices");
        await page.GetByLabel("User name").FillAsync("demo");
        await page.GetByLabel("Password").FillAsync(password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).ClickAsync();
        var devices = page.GetByRole(AriaRole.Listitem).Filter(new() { Has = page.GetByRole(AriaRole.Switch) });
        await Expect(devices).ToHaveCountAsync(5);

        // The page must show new values by itself.
        var seen = new HashSet<(string Device, string Value)>();
        for (var second = 0; second < 60 && ChangingDevices() < 3; second++)
        {
            foreach (var text in await devices.AllInnerTextsAsync())
            {
                var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                foreach (var value in lines.Where(line => line.EndsWith('W')))
                {
                    seen.Add((lines[0], value));
                }
            }

            await Task.Delay(1000);
        }

        ChangingDevices().Should().BeGreaterThanOrEqualTo(3, "these values were shown: {0}", string.Join(", ", seen));

        if (Environment.GetEnvironmentVariable("SCREENSHOT_DIRECTORY") is { Length: > 0 } directory)
        {
            await page.GetByRole(AriaRole.Link, new() { Name = "Home", Exact = true }).ClickAsync();
            await Expect(page.GetByTestId("energy-today")).ToBeVisibleAsync();
            await Expect(page.GetByRole(AriaRole.Link, new() { Name = "Kitchen" })).ToBeVisibleAsync();
            await page.ScreenshotAsync(new() { Path = Path.Combine(directory, "demo.png") });
        }

        int ChangingDevices() => seen.GroupBy(value => value.Device).Count(values => values.Count() > 1);
    }

    private sealed class DemoFactAttribute : FactAttribute
    {
        public static readonly string? Secrets = Environment.GetEnvironmentVariable("DEMO_SECRETS");

        public DemoFactAttribute()
        {
            if (string.IsNullOrEmpty(Secrets))
            {
                Skip = "DEMO_SECRETS is not set.";
            }
        }
    }
}
