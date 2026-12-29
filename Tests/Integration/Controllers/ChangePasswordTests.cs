using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NexusHome.IoT.Core.Domain;
using NexusHome.IoT.Infrastructure.Data;
using Xunit;

namespace NexusHome.IoT.Tests.Integration.Controllers;

[Trait("Category", "Integration")]
[Trait("Component", "AuthController")]
public sealed class ChangePasswordTests : IDisposable
{
    private const string Route = "/api/v1/Auth/change-password";
    private readonly string _password = NewPassword(37);
    private readonly SmartDeviceWebApplicationFactory _factory = new();
    private readonly WebApplicationFactory<Program> _host;

    public ChangePasswordTests() => _host = _factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Security:UseHttpsRedirection", "false");
        builder.UseSetting("InitialAdmin:Username", "owner");
        builder.UseSetting("InitialAdmin:Password", _password);
    });

    [Theory]
    [InlineData("Administrator", 12)]
    [InlineData("User", 37)]
    [InlineData("Technician", 37)]
    [InlineData("Device", 72)]
    public async Task CorrectCurrentPassword_ReplacesItForEveryRole(string role, int newLength)
    {
        await UpdateOwnerAsync(owner => owner.Role = role);
        using var client = await SignInAsync();
        var newPassword = NewPassword(newLength);

        var response = await ChangeAsync(client, _password, newPassword);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await LoginStatusAsync(_password)).Should().Be(HttpStatusCode.Unauthorized, "the old password must stop working");
        (await LoginStatusAsync(newPassword)).Should().Be(HttpStatusCode.OK, "the new password must sign in");
    }

    [Fact]
    public async Task WrongCurrentPassword_IsRejectedAndChangesNothing()
    {
        using var client = await SignInAsync();
        var wrong = NewPassword(37);
        var newPassword = NewPassword(37);

        var response = await ChangeAsync(client, wrong, newPassword);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("CurrentPassword")
            .And.NotContain(wrong).And.NotContain(newPassword);
        (await LoginStatusAsync(newPassword)).Should().Be(HttpStatusCode.Unauthorized);
        (await LoginStatusAsync(_password)).Should().Be(HttpStatusCode.OK);
    }

    // BCrypt ignores everything after 72 bytes; each "é" takes two.
    [Theory]
    [InlineData(11, 'x')]
    [InlineData(73, 'x')]
    [InlineData(37, 'é')]
    public async Task NewPasswordOutsideTheLimits_IsRejectedAndChangesNothing(int length, char character)
    {
        using var client = await SignInAsync();
        var newPassword = new string(character, length);

        var response = await ChangeAsync(client, _password, newPassword);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("NewPassword").And.NotContain(newPassword);
        (await LoginStatusAsync(_password)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AnonymousCall_IsRejectedAndChangesNothing()
    {
        using var client = _host.CreateClient();

        var response = await ChangeAsync(client, _password, NewPassword(37));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await LoginStatusAsync(_password)).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AccountNamedInTheBody_IsIgnored()
    {
        using var client = await SignInAsync();
        var other = new User { Username = "other", Email = "other@example.test", PasswordHash = "unchanged" };
        await UseContextAsync(async context =>
        {
            context.Users.Add(other);
            await context.SaveChangesAsync();
        });
        var newPassword = NewPassword(37);

        var response = await client.PostAsJsonAsync(Route, new
        {
            id = other.Id,
            username = other.Username,
            currentPassword = _password,
            newPassword
        });

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await LoginStatusAsync(newPassword)).Should().Be(HttpStatusCode.OK);
        await UseContextAsync(async context =>
            (await context.Users.SingleAsync(u => u.Id == other.Id)).PasswordHash.Should().Be("unchanged"));
    }

    private static Task<HttpResponseMessage> ChangeAsync(HttpClient client, string currentPassword, string newPassword) =>
        client.PostAsJsonAsync(Route, new { currentPassword, newPassword });

    private Task<HttpResponseMessage> LoginAsync(HttpClient client, string password) =>
        client.PostAsJsonAsync("/api/v1/Auth/login", new { username = "owner", password });

    private async Task<HttpStatusCode> LoginStatusAsync(string password)
    {
        using var client = _host.CreateClient();
        return (await LoginAsync(client, password)).StatusCode;
    }

    private async Task<HttpClient> SignInAsync()
    {
        var client = _host.CreateClient();
        var body = await (await LoginAsync(client, _password)).Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", body.GetProperty("token").GetString());
        return client;
    }

    private Task UpdateOwnerAsync(Action<User> update) => UseContextAsync(async context =>
    {
        update(await context.Users.SingleAsync());
        await context.SaveChangesAsync();
    });

    private async Task UseContextAsync(Func<SmartHomeDbContext, Task> action)
    {
        using var scope = _host.Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>());
    }

    private static string NewPassword(int length) =>
        string.Concat(Enumerable.Range(0, 3).Select(_ => Guid.NewGuid().ToString("N")))[..length];

    public void Dispose()
    {
        _host.Dispose();
        _factory.Dispose();
    }
}
