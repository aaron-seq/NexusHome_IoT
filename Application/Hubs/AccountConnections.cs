using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using NexusHome.IoT.API.Controllers;
using NexusHome.IoT.Infrastructure.Data;

namespace NexusHome.IoT.Application.Hubs;

/// <summary>
/// Knows the open hub connections of this API instance, because SignalR itself cannot
/// close the connections of a user.
/// </summary>
// ponytail: one instance. With several behind Redis, the others close when the access token expires.
public sealed class AccountConnections : IHubFilter
{
    private readonly ConcurrentDictionary<string, HubCallerContext> _open = new();

    public async Task OnConnectedAsync(HubLifetimeContext context, Func<HubLifetimeContext, Task> next)
    {
        await next(context);
        _open[context.Context.ConnectionId] = context.Context;

        // The client decides when it finishes opening the connection, so the sign-in may have ended since it
        // was checked. Asking after the line above leaves no gap in which Close misses the connection.
        var sessionId = Guid.Parse(context.Context.User!.FindFirst(AuthController.SessionClaim)!.Value);
        var session = await context.ServiceProvider.GetRequiredService<SmartHomeDbContext>()
            .UserSessions.AsNoTracking().Include(s => s.User).SingleOrDefaultAsync(s => s.Id == sessionId);
        if (session is not { User.IsActive: true } || session.PasswordStamp != session.User.PasswordStamp)
        {
            context.Context.Abort();
        }
    }

    public Task OnDisconnectedAsync(
        HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        _open.TryRemove(context.Context.ConnectionId, out _);
        return next(context, exception);
    }

    /// <param name="userId">Whose connections to close</param>
    /// <param name="exceptSession">A sign-in of this user that goes on, so its connections stay open</param>
    public void Close(int userId, Guid? exceptSession = null)
    {
        foreach (var connection in _open.Values.Where(c => c.User?.FindFirst("id")?.Value == userId.ToString()
            && c.User.FindFirst(AuthController.SessionClaim)?.Value != exceptSession.ToString()))
        {
            connection.Abort();
        }
    }
}
