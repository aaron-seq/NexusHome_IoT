using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace NexusHome.IoT.Tests.Integration;

internal static class ServiceCollectionExtensions
{
    /// <summary>Adds an interceptor to the application's own database, whichever context type its provider has.</summary>
    public static void AddInterceptor(this IServiceCollection services, IInterceptor interceptor)
    {
        var options = services.Single(service => service.ServiceType.IsGenericType
            && service.ServiceType.GetGenericTypeDefinition() == typeof(DbContextOptions<>));
        services.Replace(new ServiceDescriptor(options.ServiceType,
            provider => new DbContextOptionsBuilder((DbContextOptions)options.ImplementationFactory!(provider))
                .AddInterceptors(interceptor).Options,
            options.Lifetime));
    }
}
