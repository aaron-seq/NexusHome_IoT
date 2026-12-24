using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Moq;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Core.Services.Interfaces;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Integration.Controllers;

/// <summary>
/// Administrators add accounts for the household, and what those accounts may do. Tests that
/// depend on how the database settles a race run on each database that has transactions.
/// </summary>
[Trait("Category", "Integration")]
[Trait("Component", "AccountsController")]
public sealed class HouseholdAccountTests : IAsyncLifetime
{
    private const string Accounts = "/api/v1/Accounts";
    private const string Auth = "/api/v1/Auth";
    private const string Devices = "/api/v1/SmartDevices";
    private const string Handshake = "{\"protocol\":\"json\",\"version\":1}\u001e";

    private static readonly string[] AdministratorOnly =
    [
        $"GET {Accounts}", $"POST {Accounts}", $"PATCH {Accounts}/1",
        $"POST {Devices}", $"PUT {Devices}/1", $"DELETE {Devices}/1", $"POST {Devices}/1/commands",
        "POST /api/Automation/rules", "PUT /api/Automation/rules/1", "DELETE /api/Automation/rules/1"
    ];

    private static readonly string[] OpenWithoutARole =
    [
        $"POST {Auth}/login", $"POST {Auth}/refresh", $"POST {Auth}/logout", $"POST {Auth}/change-password",
        "ANY /health/live", "ANY /health/ready"
    ];

    // Everything but GET, so that a new route must be put on one of these lists on purpose.
    private static readonly string[] MayChangeSomethingAsAUser =
    [
        .. OpenWithoutARole,
        $"POST {Devices}/1/toggle", "POST /api/Device/1/toggle",
        $"POST {Devices}/1/telemetry", "POST /api/Device/telemetry",
        "POST /api/v1/Alerts/1/acknowledge",
        .. new[] { "deviceStatus", "energy", "notifications", "maintenance" }
            .SelectMany(hub => new[] { $"ANY /hubs/{hub}", $"ANY /hubs/{hub}/negotiate" })
    ];

    private readonly string _password = NewPassword();
    private readonly string _databaseName = $"NexusHomeTest_{Guid.NewGuid():N}";
    private readonly Dictionary<string, string> _settings = new()
    {
        // These tests sign in more often than a household does.
        ["RateLimit:AttemptsPerAddress"] = "1000",
        ["RateLimit:AttemptsPerAccount"] = "1000"
    };

    private string _provider = "InMemory";
    private WebApplicationFactory<Program>? _factory;
    private WebApplicationFactory<Program>? _host;
    private HttpClient? _client;

    [Fact]
    public async Task EveryRoute_IsOpenToAUserExceptTheAdministratorsOwn()
    {
        await AddAccountAsync("guest");
        var guest = await SignInAsync("guest");
        var owner = await SignInAsync();

        (await RoutesAsync(guest, status => status == HttpStatusCode.Forbidden)).Should().BeEquivalentTo(AdministratorOnly);
        (await RoutesAsync(guest, status => status != HttpStatusCode.Forbidden))
            .Where(route => !route.StartsWith("GET ")).Should().BeEquivalentTo(MayChangeSomethingAsAUser);
        (await RoutesAsync(owner, status => status == HttpStatusCode.Forbidden)).Should().BeEmpty();
    }

    [Fact]
    public async Task User_CanSwitchADevice()
    {
        await AddAccountAsync("guest");
        var guest = await SignInAsync("guest");
        await UseContextAsync(context => context.SmartDevices.Add(
            new SmartHomeDevice { UniqueDeviceIdentifier = "lamp-01", DeviceFriendlyName = "Lamp" }));

        (await SendAsync(HttpMethod.Post, $"{Devices}/lamp-01/toggle", guest)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await SendAsync(HttpMethod.Post, "/api/Device/lamp-01/toggle", guest)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(HttpMethod.Post, "/api/Device/telemetry", guest, new { deviceId = "lamp-01", powerConsumption = 7 }))
            .StatusCode.Should().Be(HttpStatusCode.Accepted, "a device may report with a household login");
    }

    [Fact]
    public async Task NewAccount_CanDoNothingUntilItsOwnerChoosesAPassword()
    {
        var temporary = NewPassword();
        var own = NewPassword();
        var created = await CreateAsync(await SignInAsync(), "anna", temporary);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var anna = await SignInAsync("anna", temporary);

        anna.MustChangePassword.Should().BeTrue();
        (await RoutesAsync(anna, status => status != HttpStatusCode.Forbidden)).Should().BeEquivalentTo(OpenWithoutARole);
        var refused = await SendAsync(HttpMethod.Get, Devices, anna);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("change-password", "a script must see why it is refused");
        anna = await ReadAsync(await SendAsync(HttpMethod.Post, $"{Auth}/refresh", cookie: anna.Cookie));
        anna.MustChangePassword.Should().BeTrue();

        (await ChangePasswordAsync(anna, temporary, temporary)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ChangePasswordAsync(anna, temporary, own)).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await SendAsync(HttpMethod.Get, Devices, anna)).StatusCode.Should().Be(HttpStatusCode.OK, "no second sign-in is needed");
        (await SignInAsync("anna", own)).MustChangePassword.Should().BeFalse();
        (await LoginAsync("anna", temporary)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ExistingAccount_KeepsItsPassword() => (await SignInAsync()).MustChangePassword.Should().BeFalse();

    [Fact]
    public async Task WhoeverUsedTheTemporaryPasswordBefore_IsSignedOutWhenTheOwnerChooses()
    {
        var temporary = NewPassword();
        await CreateAsync(await SignInAsync(), "anna", temporary);
        var other = await SignInAsync("anna", temporary);
        var anna = await SignInAsync("anna", temporary);

        await ChangePasswordAsync(anna, temporary, NewPassword());

        (await SendAsync(HttpMethod.Get, Devices, other)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await SendAsync(HttpMethod.Post, $"{Auth}/refresh", cookie: other.Cookie)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory, InlineData("InMemory"), InlineData("Sqlite"), SqlServerData]
    public async Task TwoPasswordChangesAtOnce_OnlyOneCounts(string provider)
    {
        _provider = provider;
        await AddAccountAsync("guest");
        var signIns = new[] { await SignInAsync("guest"), await SignInAsync("guest") };
        var passwords = new[] { NewPassword(), NewPassword() };

        var responses = await Task.WhenAll(signIns.Zip(passwords, (signIn, own) => ChangePasswordAsync(signIn, _password, own)));

        responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.NoContent, HttpStatusCode.Unauthorized]);
        var winner = Array.FindIndex(responses, r => r.IsSuccessStatusCode);
        (await SendAsync(HttpMethod.Get, Devices, signIns[winner])).StatusCode.Should().Be(HttpStatusCode.OK);
        await SignInAsync("guest", passwords[winner]);
    }

    [Fact]
    public async Task SigningOut_StopsTheAccessTokenToo()
    {
        var owner = await SignInAsync();

        await SendAsync(HttpMethod.Post, $"{Auth}/logout", cookie: owner.Cookie);

        (await SendAsync(HttpMethod.Get, Devices, owner)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task TokenWithoutASignIn_IsRefused()
    {
        // As versions without refresh tokens issued them, for a whole day.
        var owner = await SignInAsync();
        var signedIn = new JwtSecurityTokenHandler().ReadJwtToken(owner.Token);
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(
            Host.Services.GetRequiredService<IConfiguration>()["JwtAuthentication:SecretKey"]!));
        string Sign(IEnumerable<Claim> claims) => new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            signedIn.Issuer, claims: claims, expires: signedIn.ValidTo,
            signingCredentials: new SigningCredentials(key, SecurityAlgorithms.HmacSha256)));

        var same = await SendAsync(HttpMethod.Get, Devices, owner with { Forged = Sign(signedIn.Claims) });
        var old = await SendAsync(HttpMethod.Get, Devices, owner with { Forged = Sign(signedIn.Claims.Where(c => c.Type != "session")) });

        same.StatusCode.Should().Be(HttpStatusCode.OK, "only the missing sign-in may make the difference");
        old.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Theory, InlineData("InMemory"), InlineData("Sqlite"), SqlServerData]
    public async Task DisabledAccount_LosesEverySignInAtOnce(string provider)
    {
        _provider = provider;
        var id = await AddAccountAsync("guest");
        var owner = await SignInAsync();
        var guest = await SignInAsync("guest");
        UserSession? late = null;
        await UseContextAsync(context => late = context.UserSessions.AsNoTracking().Single(s => s.UserId == id));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var live = await ConnectAsync(guest, timeout.Token);
        using var ownersLive = await ConnectAsync(owner, timeout.Token);

        (await UpdateAsync(owner, id, new { isActive = false })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await SendAsync(HttpMethod.Get, Devices, guest)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await SendAsync(HttpMethod.Post, $"{Auth}/refresh", cookie: guest.Cookie)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoginAsync("guest", _password)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await IsClosedAsync(live, timeout.Token)).Should().BeTrue("a live connection must not outlive the account");
        ownersLive.State.Should().Be(WebSocketState.Open);

        // A sign-in that was checked just before the account was disabled is stored just after.
        await UseContextAsync(context => context.UserSessions.Add(late!));

        (await UpdateAsync(owner, id, new { isActive = true })).StatusCode.Should().Be(HttpStatusCode.OK);

        (await SendAsync(HttpMethod.Get, Devices, guest)).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "enabling must not revive old sign-ins");
        (await SignInAsync("guest")).MustChangePassword.Should().BeFalse();
    }

    [Fact]
    public async Task LiveConnectionThatFinishesOpeningAfterTheAccountWasDisabled_IsClosed()
    {
        var id = await AddAccountAsync("guest");
        var guest = await SignInAsync("guest");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var live = await OpenAsync(guest, timeout.Token);

        await UpdateAsync(await SignInAsync(), id, new { isActive = false });
        await SendAsync(live, Handshake, timeout.Token);

        (await IsClosedAsync(live, timeout.Token)).Should().BeTrue();
    }

    [Fact]
    public async Task ChangedPassword_ClosesTheLiveConnectionsOfTheUsersOtherSignIns()
    {
        await AddAccountAsync("guest");
        var laptop = await SignInAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var phonesLive = await ConnectAsync(await SignInAsync(), timeout.Token);
        using var laptopsLive = await ConnectAsync(laptop, timeout.Token);
        using var guestsLive = await ConnectAsync(await SignInAsync("guest"), timeout.Token);

        (await ChangePasswordAsync(laptop, _password, NewPassword())).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await IsClosedAsync(phonesLive, timeout.Token)).Should().BeTrue("a live connection must not outlive the sign-in");
        await laptopsLive.Invoking(live => CallAsync(live, timeout.Token)).Should().NotThrowAsync("the user stays signed in there");
        await guestsLive.Invoking(live => CallAsync(live, timeout.Token)).Should().NotThrowAsync("other users are not affected");
    }

    [Fact]
    public async Task LiveConnectionThatFinishesOpeningAfterThePasswordWasChanged_IsClosed()
    {
        var phone = await SignInAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var live = await OpenAsync(phone, timeout.Token);

        await ChangePasswordAsync(await SignInAsync(), _password, NewPassword());
        await SendAsync(live, Handshake, timeout.Token);

        (await IsClosedAsync(live, timeout.Token)).Should().BeTrue();
    }

    [Fact]
    public async Task ChangedRole_CountsForTheNextRequest()
    {
        var id = await AddAccountAsync("guest");
        var owner = await SignInAsync();
        var guest = await SignInAsync("guest");

        (await UpdateAsync(owner, id, new { role = "Administrator" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var promoted = await SendAsync(HttpMethod.Get, Accounts, guest);
        (await UpdateAsync(owner, id, new { role = "User" })).StatusCode.Should().Be(HttpStatusCode.OK);
        var demoted = await SendAsync(HttpMethod.Get, Accounts, guest);

        promoted.StatusCode.Should().Be(HttpStatusCode.OK);
        demoted.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task LastAdministrator_CannotBeDisabledOrDemoted()
    {
        var owner = await SignInAsync();
        var ownerId = await IdOfAsync("owner");
        var temporary = NewPassword();
        await CreateAsync(owner, "partner", temporary, "Administrator");

        // Nobody has proved yet that they can sign in as the partner.
        foreach (var change in new object[] { new { isActive = false }, new { role = "User" } })
        {
            (await UpdateAsync(owner, ownerId, change)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        }

        (await SendAsync(HttpMethod.Get, Accounts, owner)).StatusCode.Should().Be(HttpStatusCode.OK, "nothing may have changed");
        await ChangePasswordAsync(await SignInAsync("partner", temporary), temporary, NewPassword());
        (await UpdateAsync(owner, ownerId, new { role = "User" })).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task TwoAdministratorsWhoLeaveAtOnce_LeaveOneBehind(string provider)
    {
        _provider = provider;
        var partnerId = await AddAccountAsync("partner", "Administrator");
        var ownerId = await IdOfAsync("owner");

        for (var round = 0; round < 5; round++)
        {
            var owner = await SignInAsync();
            var partner = await SignInAsync("partner");

            var responses = await Task.WhenAll(
                UpdateAsync(owner, ownerId, new { isActive = false }),
                UpdateAsync(partner, partnerId, new { role = "User" }));

            responses.Select(r => r.StatusCode).Should().BeEquivalentTo([HttpStatusCode.OK, HttpStatusCode.Conflict]);
            await UseContextAsync(context =>
            {
                context.Users.Count(u => u.IsActive && u.Role == "Administrator").Should().Be(1);
                foreach (var user in context.Users)
                {
                    user.IsActive = true;
                    user.Role = "Administrator";
                }
            });
        }
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task UserNamesThatDifferOnlyInCase_AreOneName(string provider)
    {
        _provider = provider;
        var owner = await SignInAsync();

        var responses = await Task.WhenAll(new[] { "anna", "Anna", "ANNA", "anna", "aNNa" }
            .Select(name => CreateAsync(owner, name, NewPassword())));

        responses.Select(r => r.StatusCode).Order().Should().Equal(
            [HttpStatusCode.Created, .. Enumerable.Repeat(HttpStatusCode.Conflict, 4)]);
        (await CreateAsync(owner, "OWNER", NewPassword())).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory, InlineData("Sqlite"), SqlServerData]
    public async Task SigningIn_IgnoresTheCaseOfTheUserName(string provider)
    {
        _provider = provider;
        await AddAccountAsync("anna");
        // SQLite changes the case of a to z only.
        await AddAccountAsync("Änne");

        foreach (var (typed, name) in new[] { ("anna", "anna"), ("Anna", "anna"), ("ANNA", "anna"), ("Änne", "Änne") })
        {
            (await SignInAsync(typed)).Body.GetProperty("username").GetString().Should().Be(name);
        }
    }

    [Fact]
    public async Task ExistingNamesThatDifferOnlyInCase_KeepTheirOwnAccounts()
    {
        _provider = "Sqlite";
        await AddAccountAsync("anna");
        await AddAccountAsync("Anna");

        foreach (var name in new[] { "anna", "Anna" })
        {
            (await SignInAsync(name)).Body.GetProperty("username").GetString().Should().Be(name);
        }
    }

    [Fact]
    public async Task SpellingsOfAnUnknownName_ShareOneLimit()
    {
        // As those of a known one do. Otherwise the limit would tell which names exist.
        _settings["RateLimit:AttemptsPerAccount"] = "1";
        await AddAccountAsync("anna");

        foreach (var name in new[] { "anna", "nobody" })
        {
            (await LoginAsync(name, NewPassword())).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await LoginAsync(name.ToUpperInvariant(), NewPassword())).StatusCode.Should().Be(HttpStatusCode.TooManyRequests, name);
        }
    }

    [Fact]
    public async Task NameOfTheFirstAdministratorsAddress_IsFree()
    {
        // The first administrator is called owner here, but their address starts with admin.
        var response = await CreateAsync(await SignInAsync(), "admin", NewPassword());

        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task List_ShowsEveryAccountWithoutItsHash()
    {
        var owner = await SignInAsync();
        var created = await CreateAsync(owner, "anna", NewPassword());
        await UpdateAsync(owner, (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32(), new { isActive = false });

        var response = await SendAsync(HttpMethod.Get, Accounts, owner);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var accounts = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        accounts.Select(a => $"{a.GetProperty("username")} {a.GetProperty("role")} {a.GetProperty("isActive")} {a.GetProperty("mustChangePassword")}")
            .Should().Equal("anna User False True", "owner Administrator True False");
        foreach (var body in new[] { response, created })
        {
            (await body.Content.ReadAsStringAsync()).ToLowerInvariant().Should().NotContain("$2").And.NotContain("hash");
        }
    }

    // BCrypt ignores everything after 72 bytes; each "é" takes two.
    [Theory]
    [InlineData("anna", 11, 'x', "User")]
    [InlineData("anna", 73, 'x', "User")]
    [InlineData("anna", 37, 'é', "User")]
    [InlineData("anna", 12, 'x', "Technician")]
    [InlineData("anna", 12, 'x', "administrator")]
    [InlineData("", 12, 'x', "User")]
    [InlineData("anna smith", 12, 'x', "User")]
    [InlineData("anna\n", 12, 'x', "User")]
    public async Task InvalidAccount_IsRefusedWithoutRepeatingThePassword(string username, int length, char character, string role)
    {
        var password = new string(character, length);

        var response = await CreateAsync(await SignInAsync(), username, password, role);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().NotContain(password);
        await UseContextAsync(context => context.Users.Should().ContainSingle());
    }

    [Fact]
    public async Task UpdateThatChangesNothingOrNobody_IsRefused()
    {
        var owner = await SignInAsync();
        var id = await AddAccountAsync("guest");

        (await UpdateAsync(owner, id, new { active = false })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await UpdateAsync(owner, id, new { role = "Device" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await UpdateAsync(owner, 12345, new { isActive = false })).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task CreatingAccounts_IsLimitedLikeSigningIn()
    {
        _settings["RateLimit:AttemptsPerAddress"] = "2";
        var owner = await SignInAsync();

        var statuses = new List<HttpStatusCode>();
        foreach (var name in new[] { "anna", "ben", "cleo" })
        {
            statuses.Add((await CreateAsync(owner, name, NewPassword())).StatusCode);
        }

        statuses.Should().Equal(HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.TooManyRequests);
    }

    /// <summary>Calls every route of the API without a body and returns those whose answer fits.</summary>
    private async Task<List<string>> RoutesAsync(SignIn signIn, Func<HttpStatusCode, bool> fits)
    {
        var routes = new List<string>();
        foreach (var endpoint in Host.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var path = "/" + Regex.Replace(endpoint.RoutePattern.RawText!.TrimStart('/'), @"\{[^}]*\}", "1");
            foreach (var method in endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
            {
                if (fits((await SendAsync(method == "ANY" ? HttpMethod.Get : new HttpMethod(method), path, signIn)).StatusCode))
                {
                    routes.Add($"{method} {path}");
                }
            }
        }

        return routes;
    }

    private Task<HttpResponseMessage> CreateAsync(SignIn signIn, string username, string temporaryPassword, string role = "User") =>
        SendAsync(HttpMethod.Post, Accounts, signIn, new { username, temporaryPassword, role });

    private Task<HttpResponseMessage> UpdateAsync(SignIn signIn, int id, object change) =>
        SendAsync(HttpMethod.Patch, $"{Accounts}/{id}", signIn, change);

    private Task<HttpResponseMessage> ChangePasswordAsync(SignIn signIn, string currentPassword, string newPassword) =>
        SendAsync(HttpMethod.Post, $"{Auth}/change-password", signIn, new { currentPassword, newPassword });

    private Task<HttpResponseMessage> LoginAsync(string username, string password) =>
        SendAsync(HttpMethod.Post, $"{Auth}/login", body: new { username, password });

    private async Task<SignIn> SignInAsync(string username = "owner", string? password = null) =>
        await ReadAsync(await LoginAsync(username, password ?? _password));

    private static async Task<SignIn> ReadAsync(HttpResponseMessage response)
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return new SignIn(response.Headers.GetValues("Set-Cookie").Single().Split(';')[0],
            await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    private Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string path, SignIn? signIn = null, object? body = null, string? cookie = null)
    {
        var request = new HttpRequestMessage(method, path) { Content = body == null ? null : JsonContent.Create(body) };
        if (signIn != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", signIn.Token);
        if (cookie != null) request.Headers.Add("Cookie", cookie);
        return Client.SendAsync(request);
    }

    private Task<WebSocket> OpenAsync(SignIn signIn, CancellationToken cancellationToken) =>
        Host.Server.CreateWebSocketClient().ConnectAsync(
            new Uri($"ws://localhost/hubs/notifications?access_token={signIn.Token}"), cancellationToken);

    private static Task SendAsync(WebSocket socket, string message, CancellationToken cancellationToken) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, endOfMessage: true, cancellationToken);

    private async Task<WebSocket> ConnectAsync(SignIn signIn, CancellationToken cancellationToken)
    {
        var socket = await OpenAsync(signIn, cancellationToken);
        await SendAsync(socket, Handshake, cancellationToken);
        await CallAsync(socket, cancellationToken);
        return socket;
    }

    /// <summary>Calls a method that does not exist. The server answers once the connection is fully open.</summary>
    private static async Task CallAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        await SendAsync(socket, "{\"type\":1,\"invocationId\":\"1\",\"target\":\"none\",\"arguments\":[]}\u001e", cancellationToken);
        var buffer = new byte[1024];
        var received = string.Empty;
        while (!received.Contains("\"type\":3"))
        {
            received += Encoding.UTF8.GetString(buffer, 0, (await socket.ReceiveAsync(buffer, cancellationToken)).Count);
        }
    }

    private static async Task<bool> IsClosedAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        try
        {
            while ((await socket.ReceiveAsync(new byte[1024], cancellationToken)).MessageType != WebSocketMessageType.Close)
            {
            }

            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Cut off without a goodbye.
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<int> AddAccountAsync(string username, string role = "User")
    {
        await UseContextAsync(context => context.Users.Add(new User
        {
            Username = username,
            Email = $"{username}@example.test",
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(_password, workFactor: 4),
            Role = role
        }));
        return await IdOfAsync(username);
    }

    private async Task<int> IdOfAsync(string username)
    {
        var id = 0;
        await UseContextAsync(context => id = context.Users.Single(u => u.Username == username).Id);
        return id;
    }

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

            builder.ConfigureServices(services => services.AddSingleton(Mock.Of<IMqttClientService>()));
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
        public string? Forged { get; init; }

        public string? Token => Forged ?? Body.GetProperty("token").GetString();

        public bool? MustChangePassword => Body.TryGetProperty("mustChangePassword", out var value) ? value.GetBoolean() : null;
    }
}
