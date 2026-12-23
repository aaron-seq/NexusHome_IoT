using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;
using Xunit.Sdk;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// Signing in, staying signed in and signing out. Tests that depend on how the
/// database settles a race run on each provider; SQL Server only when
/// <c>TEST_SQLSERVER_CONNECTION</c> is set, as it is in CI.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "AuthController")]
public sealed class RefreshTokenTests : IAsyncLifetime
{
    private const string AuthPath = "/api/v1/Auth";
    private const string Home = "192.0.2.1";
    private readonly string _password = NewPassword();
    private readonly string _databaseName = $"NexusHomeTest_{Guid.NewGuid():N}";
    private readonly Clock _clock = new();
    private readonly Dictionary<string, string> _settings = [];
    private string _provider = "InMemory";
    private WebApplicationFactory<Program>? _factory;
    private WebApplicationFactory<Program>? _host;
    private HttpClient? _client;

    [Theory]
    [InlineData("http://localhost", false)]
    [InlineData("https://localhost", true)]
    public async Task SignIn_KeepsTheRefreshTokenInACookieThatScriptsCannotRead(string origin, bool secure)
    {
        using var client = Host.CreateClient(new() { BaseAddress = new Uri(origin), HandleCookies = false });

        var response = await client.PostAsJsonAsync($"{AuthPath}/login", new { username = "owner", password = _password });

        var attributes = SetCookie(response).ToLowerInvariant().Split("; ")[1..];
        attributes.Should().Contain(["httponly", "samesite=strict", $"path={AuthPath.ToLowerInvariant()}", "max-age=604800"]);
        attributes.Contains("secure").Should().Be(secure, "plain HTTP on a home network must keep working");
        (await response.Content.ReadAsStringAsync()).Should().NotContain(CookieOf(response).Split('=')[1]);
    }

    [Fact]
    public async Task Refresh_ReplacesTheCookieAndReturnsAWorkingAccessToken()
    {
        var first = await SignInAsync();

        var second = await RefreshAsync(first.Cookie);
        var third = await RefreshAsync(second.Cookie);

        new[] { first.Cookie, second.Cookie, third.Cookie }.Should().OnlyHaveUniqueItems();
        third.Body.GetProperty("username").GetString().Should().Be("owner");
        third.Body.GetProperty("role").GetString().Should().Be("Administrator");
        (await GetDevicesAsync(third.AccessToken)).Should().Be(HttpStatusCode.OK);
    }

    [Theory, InlineData("InMemory"), InlineData("Sqlite"), SqlServerData]
    public async Task UsingAReplacedToken_EndsThatSignInOnly(string provider)
    {
        _provider = provider;
        var phone = await SignInAsync();
        var laptop = await SignInAsync();
        var renewed = await RefreshAsync(phone.Cookie);

        var reuse = await PostAsync("refresh", cookie: phone.Cookie);

        reuse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        SetCookie(reuse).Should().Contain("expires=Thu, 01 Jan 1970", "the browser must forget the ended sign-in");
        (await RefreshStatusAsync(renewed.Cookie)).Should().Be(HttpStatusCode.Unauthorized, "one of the two holders is not the user");
        (await RefreshStatusAsync(laptop.Cookie)).Should().Be(HttpStatusCode.OK, "the other sign-in is not affected");
    }

    [Theory, InlineData("InMemory"), InlineData("Sqlite"), SqlServerData]
    public async Task ParallelRefreshesWithOneToken_RenewItOnceAndEndTheSignIn(string provider)
    {
        _provider = provider;
        var signIn = await SignInAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PostAsync("refresh", cookie: signIn.Cookie)));

        responses.Select(r => r.StatusCode).Order().Should().Equal(
            [HttpStatusCode.OK, .. Enumerable.Repeat(HttpStatusCode.Unauthorized, 5)]);
        var winner = responses.Single(r => r.StatusCode == HttpStatusCode.OK);
        (await RefreshStatusAsync(CookieOf(winner))).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task RefreshToken_ExpiresSevenDaysAfterItWasIssued()
    {
        var signIn = await SignInAsync();

        _clock.Now += TimeSpan.FromDays(6.9);
        var renewed = await RefreshAsync(signIn.Cookie);
        _clock.Now += TimeSpan.FromDays(6.9);
        renewed = await RefreshAsync(renewed.Cookie);
        _clock.Now += TimeSpan.FromDays(7);

        (await RefreshStatusAsync(renewed.Cookie)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData(14, HttpStatusCode.OK)]
    [InlineData(16, HttpStatusCode.Unauthorized)]
    public async Task AccessToken_WorksForFifteenMinutes(int age, HttpStatusCode expected)
    {
        _clock.Now -= TimeSpan.FromMinutes(age);
        var response = await PostAsync("login", new { username = "owner", password = _password });
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();

        var status = await GetDevicesAsync(body.GetProperty("token").GetString());

        status.Should().Be(expected);
    }

    [Fact]
    public async Task LiveConnection_ClosesWhenItsAccessTokenExpires()
    {
        _ = Client; // Starting the host takes longer than this token lives.
        _clock.Now = DateTimeOffset.UtcNow.AddMinutes(-15).AddSeconds(5);
        var login = await PostAsync("login", new { username = "owner", password = _password });
        var token = (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var socket = await Host.Server.CreateWebSocketClient().ConnectAsync(
            new Uri($"ws://localhost/hubs/notifications?access_token={token}"), timeout.Token);
        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"protocol\":\"json\",\"version\":1}\u001e"),
            WebSocketMessageType.Text, endOfMessage: true, timeout.Token);

        var closed = false;
        try
        {
            while (!closed)
            {
                closed = (await socket.ReceiveAsync(new byte[1024], timeout.Token)).MessageType == WebSocketMessageType.Close;
            }
        }
        catch (OperationCanceledException)
        {
            // Still open after 20 seconds.
        }

        closed.Should().BeTrue("a live connection must not outlive the token it was opened with");
    }

    [Fact]
    public async Task SignOut_EndsTheSignInAndClearsTheCookie()
    {
        var phone = await SignInAsync();
        var laptop = await SignInAsync();

        var response = await PostAsync("logout", cookie: phone.Cookie);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        SetCookie(response).Should().Contain("expires=Thu, 01 Jan 1970");
        (await RefreshStatusAsync(phone.Cookie)).Should().Be(HttpStatusCode.Unauthorized);
        (await RefreshStatusAsync(laptop.Cookie)).Should().Be(HttpStatusCode.OK);
        (await PostAsync("logout", cookie: phone.Cookie)).StatusCode.Should().Be(HttpStatusCode.NoContent, "signing out twice is fine");
        (await PostAsync("logout")).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    [Theory, InlineData("InMemory"), InlineData("Sqlite"), SqlServerData]
    public async Task PasswordChange_EndsTheUsersOtherSignIns(string provider)
    {
        _provider = provider;
        await AddUserAsync("guest");
        var phone = await SignInAsync();
        var laptop = await SignInAsync();
        var guest = await SignInAsync("guest");

        var response = await PostAsync("change-password",
            new { currentPassword = _password, newPassword = NewPassword() }, accessToken: laptop.AccessToken);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await RefreshStatusAsync(phone.Cookie)).Should().Be(HttpStatusCode.Unauthorized, "the change must end other sign-ins");
        (await RefreshStatusAsync(CookieOf(response))).Should().Be(HttpStatusCode.OK, "the user stays signed in where they changed it");
        (await RefreshStatusAsync(laptop.Cookie)).Should().Be(HttpStatusCode.Unauthorized, "the change must replace the cookie it was made with");
        (await RefreshStatusAsync(guest.Cookie)).Should().Be(HttpStatusCode.OK, "other users are not affected");
    }

    [Fact]
    public async Task InactiveUser_CannotSignInOrRefresh()
    {
        var signIn = await SignInAsync();
        await SetOwnerActiveAsync(false);

        var login = await PostAsync("login", new { username = "owner", password = _password });
        var refresh = await PostAsync("refresh", cookie: signIn.Cookie);

        login.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await login.Content.ReadAsStringAsync()).Should().Contain("Invalid credentials", "the answer must not say why");
        refresh.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        await SetOwnerActiveAsync(true);
        (await RefreshStatusAsync(signIn.Cookie)).Should().Be(HttpStatusCode.Unauthorized, "reactivation needs a new sign-in");
        await SignInAsync();
    }

    [Fact]
    public async Task RejectedSignIn_AlwaysGetsTheSameAnswer()
    {
        await AddUserAsync("guest");
        await SetOwnerActiveAsync(false);
        var answers = new List<string>();

        foreach (var (username, password) in new[]
        {
            ("guest", NewPassword()), ("nobody", _password), ("owner", _password), ("owner", NewPassword())
        })
        {
            var response = await PostAsync("login", new { username, password });
            answers.Add($"{(int)response.StatusCode}\n{response.Headers}{response.Content.Headers}{await response.Content.ReadAsStringAsync()}");
        }

        answers.Should().OnlyContain(answer => answer == answers[0]);
        answers[0].Should().StartWith("401");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("nexushome-refresh=")]
    [InlineData("nexushome-refresh=not-a-token")]
    [InlineData("nexushome-refresh=0123456789abcdef0123456789abcdef0123")]
    public async Task RefreshWithoutAUsableCookie_AsksForANewSignIn(string? cookie)
    {
        var response = await PostAsync("refresh", cookie: cookie);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Sign in again");
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("logout")]
    public async Task HtmlForm_CannotUseTheCookie(string action)
    {
        var signIn = await SignInAsync();
        var request = new HttpRequestMessage(HttpMethod.Post, $"{AuthPath}/{action}")
        {
            Content = new FormUrlEncodedContent([])
        };
        request.Headers.Add("Cookie", signIn.Cookie);

        var response = await Client.SendAsync(request);

        // Routing rejects the content type before the action runs, and the fallback policy answers 401 for it.
        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        response.Headers.Contains("Set-Cookie").Should().BeFalse("the action must not run");
        (await RefreshStatusAsync(signIn.Cookie)).Should().Be(HttpStatusCode.OK, "the form must not have used the token");
    }

    [Theory]
    [InlineData("login", HttpStatusCode.OK)]
    [InlineData("refresh", HttpStatusCode.OK)]
    [InlineData("change-password", HttpStatusCode.NoContent)]
    public async Task ClientOutOfAttempts_DoesNotUseUpAnotherClients(string action, HttpStatusCode success)
    {
        _settings["RateLimit:AttemptsPerAddress"] = "3";
        var signIn = await SignInAsync();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 4; i++)
        {
            // A new X-Forwarded-For must not count as a new client.
            statuses.Add((await AttemptAsync(action, signIn, NewPassword(), "nexushome-refresh=wrong", "198.51.100.7", $"203.0.113.{i}")).StatusCode);
        }

        statuses[..3].Should().NotContain(HttpStatusCode.TooManyRequests);
        statuses[3].Should().Be(HttpStatusCode.TooManyRequests);
        (await AttemptAsync(action, signIn, _password, signIn.Cookie, Home)).StatusCode.Should().Be(success);
    }

    [Theory]
    [InlineData("login")]
    [InlineData("change-password")]
    public async Task AttemptsOnOneAccount_AreLimitedAcrossClients(string action)
    {
        _settings["RateLimit:AttemptsPerAccount"] = "4";
        await AddUserAsync("guest");
        var signIn = await SignInAsync();
        // Signing in already counted once.
        var left = action == "login" ? 3 : 4;

        for (var i = 0; i < left; i++)
        {
            (await AttemptAsync(action, signIn, NewPassword(), signIn.Cookie, $"198.51.100.{i}")).StatusCode
                .Should().NotBe(HttpStatusCode.TooManyRequests);
        }

        (await AttemptAsync(action, signIn, _password, signIn.Cookie, "198.51.100.99")).StatusCode
            .Should().Be(HttpStatusCode.TooManyRequests, "guessing from many addresses must not help");
        await SignInAsync("guest");
    }

    [Fact]
    public async Task UserNameThatLooksLikeAnId_DoesNotUseUpThatUsersAttempts()
    {
        _settings["RateLimit:AttemptsPerAccount"] = "2";
        var ownerId = string.Empty;
        await UseContextAsync(context => ownerId = context.Users.Single(u => u.Username == "owner").Id.ToString());

        for (var i = 0; i < 2; i++)
        {
            await PostAsync("login", new { username = ownerId, password = _password });
        }

        await SignInAsync();
    }

    [Fact]
    public async Task ClientAtTheGeneralLimit_DoesNotStopAnotherClient()
    {
        _settings["RateLimit:PermitLimit"] = "1";
        var token = (await SignInAsync()).AccessToken;
        using var stop = new CancellationTokenSource();
        await GetDevicesAsync(token, "198.51.100.7");
        var waiting = GetDevicesAsync(token, "198.51.100.7", stop.Token);

        var other = GetDevicesAsync(token, Home);
        await Task.WhenAny(other, Task.Delay(TimeSpan.FromSeconds(10)));

        other.IsCompletedSuccessfully.Should().BeTrue("each client has its own allowance");
        (await other).Should().Be(HttpStatusCode.OK);
        waiting.IsCompleted.Should().BeFalse("this client is over its limit");
        await stop.CancelAsync();
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("10.9.8.7", true)]
    [InlineData("10.1.2.4", false)]
    public async Task ForwardedHeaders_CountOnlyFromATrustedProxy(string sender, bool trusted)
    {
        _settings["ForwardedHeaders:TrustedProxies"] = "10.1.2.3, 10.9.0.0/16";
        _settings["RateLimit:AttemptsPerAddress"] = "1";

        var first = await PostAsync("login", new { username = "owner", password = _password }, address: sender, forwardedFor: "203.0.113.1");
        var second = await PostAsync("login", new { username = "owner", password = _password }, address: sender, forwardedFor: "203.0.113.2");

        SetCookie(first).Contains("; secure").Should().Be(trusted, "the proxy says that the client uses HTTPS");
        second.StatusCode.Should().Be(trusted ? HttpStatusCode.OK : HttpStatusCode.TooManyRequests, "the proxy names two clients");
    }

    [Fact]
    public void TrustedProxyThatIsNotAnAddress_StopsTheStart()
    {
        _settings["ForwardedHeaders:TrustedProxies"] = "proxy.example";

        var start = () => Client;

        start.Should().Throw<InvalidOperationException>().WithMessage("*ForwardedHeaders:TrustedProxies*proxy.example*");
    }

    private Task<HttpResponseMessage> AttemptAsync(
        string action, SignIn signIn, string password, string cookie, string address, string? forwardedFor = null) => action switch
        {
            "login" => PostAsync(action, new { username = "owner", password }, address: address, forwardedFor: forwardedFor),
            "refresh" => PostAsync(action, cookie: cookie, address: address, forwardedFor: forwardedFor),
            _ => PostAsync(action, new { currentPassword = password, newPassword = NewPassword() },
                accessToken: signIn.AccessToken, address: address, forwardedFor: forwardedFor)
        };

    private async Task<SignIn> SignInAsync(string username = "owner") =>
        await ReadAsync(await PostAsync("login", new { username, password = _password }));

    private async Task<SignIn> RefreshAsync(string cookie) => await ReadAsync(await PostAsync("refresh", cookie: cookie));

    private async Task<HttpStatusCode> RefreshStatusAsync(string cookie) => (await PostAsync("refresh", cookie: cookie)).StatusCode;

    private async Task<HttpStatusCode> GetDevicesAsync(
        string? accessToken, string address = Home, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/device");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.Add(ClientAddressFilter.Header, address);
        return (await Client.SendAsync(request, cancellationToken)).StatusCode;
    }

    private Task<HttpResponseMessage> PostAsync(string action, object? body = null, string? cookie = null,
        string? accessToken = null, string address = Home, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{AuthPath}/{action}")
        {
            Content = body == null ? null : JsonContent.Create(body)
        };
        request.Headers.Add(ClientAddressFilter.Header, address);
        if (cookie != null) request.Headers.Add("Cookie", cookie);
        if (accessToken != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        if (forwardedFor != null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
            request.Headers.Add("X-Forwarded-Proto", "https");
        }

        return Client.SendAsync(request);
    }

    private static async Task<SignIn> ReadAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return new SignIn(CookieOf(response), await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private static string CookieOf(HttpResponseMessage response) => SetCookie(response).Split(';')[0];

    private static string SetCookie(HttpResponseMessage response)
    {
        response.Headers.TryGetValues("Set-Cookie", out var cookies).Should().BeTrue("the response must set the refresh cookie");
        return cookies.Should().ContainSingle().Subject;
    }

    private Task AddUserAsync(string username) => UseContextAsync(context => context.Users.Add(new User
    {
        Username = username,
        Email = $"{username}@example.test",
        PasswordHash = BCrypt.Net.BCrypt.HashPassword(_password, workFactor: 4)
    }));

    private Task SetOwnerActiveAsync(bool active) =>
        UseContextAsync(context => context.Users.Single(u => u.Username == "owner").IsActive = active);

    private async Task UseContextAsync(Action<SmartHomeDbContext> action)
    {
        using var scope = Host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
        action(context);
        await context.SaveChangesAsync();
    }

    private HttpClient Client => _client ??= Host.CreateClient(new() { HandleCookies = false });

    private WebApplicationFactory<Program> Host => _host ??= (_factory = _provider == "InMemory"
            ? new SmartDeviceWebApplicationFactory()
            : new WebApplicationFactory<Program>())
        .WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            if (_provider != "InMemory")
            {
                // The application's own setup: migrations on SQL Server, EnsureCreated on SQLite.
                builder.UseSetting("JwtAuthentication:SecretKey", "integration-test-signing-key-not-used-in-production");
                builder.UseSetting("ConnectionStrings:Redis", string.Empty);
                builder.UseSetting("Database:Provider", _provider);
                builder.UseSetting("ConnectionStrings:DefaultConnection", _provider == "Sqlite"
                    ? new SqliteConnectionStringBuilder { DataSource = SqliteFile, Pooling = false }.ConnectionString
                    : new SqlConnectionStringBuilder(SqlServerDataAttribute.Connection) { InitialCatalog = _databaseName }.ConnectionString);
            }

            builder.UseSetting("Security:UseHttpsRedirection", "false");
            builder.UseSetting("InitialAdmin:Username", "owner");
            builder.UseSetting("InitialAdmin:Password", _password);
            foreach (var (key, value) in _settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices(services =>
            {
                services.AddSingleton<TimeProvider>(_clock);
                services.AddSingleton<IStartupFilter, ClientAddressFilter>();
            });
        });

    private string SqliteFile => Path.Combine(Path.GetTempPath(), $"{_databaseName}.db");

    private static string NewPassword() => Guid.NewGuid().ToString("N");

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_provider == "SqlServer" && _host != null)
        {
            using var scope = _host.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>().Database.EnsureDeletedAsync();
        }

        _client?.Dispose();
        _host?.Dispose();
        _factory?.Dispose();
        File.Delete(SqliteFile);
    }

    private sealed record SignIn(string Cookie, JsonElement Body)
    {
        public string? AccessToken => Body.GetProperty("token").GetString();
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>The test server has no network, so a header says where a request comes from.</summary>
    private sealed class ClientAddressFilter : IStartupFilter
    {
        public const string Header = "X-Test-Client-Address";

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, following) =>
            {
                if (IPAddress.TryParse(context.Request.Headers[Header], out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }

                return following(context);
            });
            next(app);
        };
    }

    private sealed class SqlServerDataAttribute : DataAttribute
    {
        public static readonly string? Connection = Environment.GetEnvironmentVariable("TEST_SQLSERVER_CONNECTION");

        public SqlServerDataAttribute()
        {
            if (string.IsNullOrEmpty(Connection))
            {
                Skip = "TEST_SQLSERVER_CONNECTION is not set.";
            }
        }

        public override IEnumerable<object[]> GetData(MethodInfo testMethod) => [["SqlServer"]];
    }
}
