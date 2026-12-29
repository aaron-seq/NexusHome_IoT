using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using NexusHome.IoT.Tests.Integration.Controllers;
using Xunit;

namespace NexusHome.IoT.Tests.Integration;

[Trait("Category", "Integration")]
[Trait("Component", "Swagger")]
public sealed class SwaggerTests : IClassFixture<SmartDeviceWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _factory;

    public SwaggerTests(SmartDeviceWebApplicationFactory factory) =>
        _factory = factory.WithWebHostBuilder(builder => builder.UseEnvironment("Development"));

    [Fact]
    public async Task ApiDescription_UsesAVersionThatTheSwaggerPageCanShow()
    {
        using var client = _factory.CreateClient();

        var description = await client.GetFromJsonAsync<JsonElement>("/swagger/v1/swagger.json");

        // Swashbuckle 6.9.0 bundles Swagger UI 5.17.14, which shows only an error for
        // 3.0.4 and later 3.0 versions. Check /swagger in a browser before changing this.
        description.GetProperty("openapi").GetString().Should().MatchRegex(@"^3\.0\.[0-3]$");
        description.GetProperty("paths").EnumerateObject().Select(path => path.Name)
            .Should().Contain("/api/v1/Auth/login");
    }
}
