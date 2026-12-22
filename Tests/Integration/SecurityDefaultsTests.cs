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
    private readonly WebApplicationFactory<Program> _factory;

    public SecurityDefaultsTests(SmartDeviceWebApplicationFactory factory) =>
        _factory = factory.WithWebHostBuilder(builder => builder.UseSetting("Security:UseHttpsRedirection", "false"));

    [Fact]
    public async Task EveryEndpointExceptLoginAndHealth_RejectsAnonymousRequests()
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

        open.Should().BeEquivalentTo("POST /api/v1/Auth/login", "GET /health/live", "GET /health/ready");
    }

    [Fact]
    public void DevelopmentWithoutSigningKey_GetsADifferentKeyOnEachStart()
    {
        var keys = Enumerable.Range(0, 2).Select(_ =>
        {
            using var host = _factory.WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("JwtAuthentication:SecretKey", string.Empty);
            });
            return host.Services.GetRequiredService<IConfiguration>()["JwtAuthentication:SecretKey"]!;
        }).ToList();

        keys.Should().OnlyHaveUniqueItems().And.OnlyContain(key => key.Length >= 32);
    }
}
