using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NexusHome.IoT.Tests.Integration.Controllers;
using Xunit;

namespace NexusHome.IoT.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class SecurityDefaultsTests : IClassFixture<SmartDeviceWebApplicationFactory>
{
    private const string PublishedKey = "CHANGE_ME_AT_LEAST_32_CHARACTERS";
    private readonly WebApplicationFactory<Program> _factory;

    public SecurityDefaultsTests(SmartDeviceWebApplicationFactory factory) =>
        _factory = factory.WithWebHostBuilder(builder => builder.UseSetting("Security:UseHttpsRedirection", "false"));

    [Fact]
    public async Task EveryEndpointExceptSignInSignOutAndHealth_RejectsAnonymousRequests()
    {
        using var client = _factory.CreateClient();
        var open = new List<string>();

        foreach (var endpoint in _factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            var method = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.FirstOrDefault() ?? "GET";
            var path = "/" + Regex.Replace(endpoint.RoutePattern.RawText!.TrimStart('/'), @"\{[^}]*\}", "1");

            using var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path));
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                open.Add($"{method} {path}");
            }
        }

        // Refreshing answers a missing cookie with 401 as well.
        open.Should().BeEquivalentTo("POST /api/v1/Auth/login", "POST /api/v1/Auth/logout", "GET /health/live", "GET /health/ready");
    }

    [Fact]
    public async Task EndpointWithoutItsOwnPolicy_IsClosedByTheFallback()
    {
        using var client = _factory.CreateClient();

        // Only the fallback policy covers a request that matches no endpoint.
        var response = await client.GetAsync("/no-such-route");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public void ProductionWithAPublishedSigningKey_RefusesToStart()
    {
        using var host = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("JwtAuthentication:SecretKey", PublishedKey);
        });

        var start = () => host.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage("*must not be an example*");
    }

    [Theory]
    [InlineData("")]
    [InlineData(PublishedKey)]
    public void DevelopmentWithoutAPrivateSigningKey_GetsADifferentKeyOnEachStart(string configured)
    {
        var keys = Enumerable.Range(0, 2).Select(_ =>
        {
            using var host = _factory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("JwtAuthentication:SecretKey", configured);
            });
            return host.Services.GetRequiredService<IConfiguration>()["JwtAuthentication:SecretKey"]!;
        }).ToList();

        keys.Should().OnlyHaveUniqueItems().And.OnlyContain(key => key.Length >= 32);
    }

    [Theory]
    [InlineData("ExpirationMinutes", "0")]
    [InlineData("ExpirationMinutes", "-5")]
    [InlineData("RefreshTokenExpirationDays", "0")]
    [InlineData("RefreshTokenExpirationDays", "366")]
    public void TokenLifetimesOutsideTheLimits_StopTheStart(string setting, string value)
    {
        using var host = _factory.WithWebHostBuilder(builder => builder.UseSetting($"JwtAuthentication:{setting}", value));

        var start = () => host.CreateClient();

        start.Should().Throw<InvalidOperationException>().WithMessage($"*JwtAuthentication:{setting}*");
    }

    [Theory]
    [InlineData("Production", "https://home.example, https://other.example", "https://home.example", true)]
    [InlineData("Production", "https://home.example, https://other.example", "http://localhost:5000", false)]
    [InlineData("Production", null, "http://localhost:5000", false)]
    [InlineData("Development", null, "http://localhost:5179", true)]
    public async Task OtherOrigins_AreAllowedOnlyIfConfiguredOrInDevelopment(
        string environment, string? configured, string origin, bool allowed)
    {
        using var host = _factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment(environment);
            if (configured != null)
            {
                builder.UseSetting("Cors:AllowedOrigins", configured);
            }
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("Origin", origin);

        using var response = await client.GetAsync("/health/live");

        response.Headers.Contains("Access-Control-Allow-Origin").Should().Be(allowed);
    }

    [Theory]
    [InlineData("https", true)]
    [InlineData("http", false)]
    public async Task HttpsAtTheProxy_TellsBrowsersToStayOnHttps(string scheme, bool expected)
    {
        // Not localhost, which never gets the header.
        using var client = _factory.CreateClient(new() { BaseAddress = new Uri("http://home.example") });
        client.DefaultRequestHeaders.Add("X-Forwarded-Proto", scheme);

        using var response = await client.GetAsync("/health/live");

        response.Headers.Contains("Strict-Transport-Security").Should().Be(expected);
    }
}
