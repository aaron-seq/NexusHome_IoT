using FluentAssertions;
using Microsoft.AspNetCore.Http;
using NexusHome.IoT.API.Middleware;
using Xunit;

namespace NexusHome.IoT.Tests.Unit.Middleware;

[Trait("Category", "Unit")]
public class SecurityHeadersMiddlewareTests
{
    [Fact]
    public async Task InvokeAsync_OverwritesExistingHeadersAndContinues()
    {
        var context = new DefaultHttpContext();
        context.Response.Headers["X-Frame-Options"] = "SAMEORIGIN";
        var nextCalled = false;
        var middleware = new SecurityHeadersMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context);

        context.Response.Headers["X-Content-Type-Options"].ToString().Should().Be("nosniff");
        context.Response.Headers["X-Frame-Options"].ToString().Should().Be("DENY");
        context.Response.Headers["X-XSS-Protection"].ToString().Should().Be("1; mode=block");
        nextCalled.Should().BeTrue();
    }

    [Theory]
    [InlineData(null, "'self'")]
    [InlineData("", "'self'")]
    [InlineData("https://api.example:8443/nexus", "'self' https://api.example:8443 wss://api.example:8443")]
    [InlineData("http://192.168.1.10:5000", "'self' http://192.168.1.10:5000 ws://192.168.1.10:5000")]
    public void PagePolicy_LetsThePagesConnectOnlyToTheirApi(string? apiAddress, string connectSources)
    {
        SecurityHeadersMiddleware.PagePolicy(apiAddress).Split("; ").Should().Contain($"connect-src {connectSources}");
    }
}
