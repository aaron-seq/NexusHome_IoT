using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;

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
    }

    public Task OnDisconnectedAsync(
        HubLifetimeContext context, Exception? exception, Func<HubLifetimeContext, Exception?, Task> next)
    {
        _open.TryRemove(context.Context.ConnectionId, out _);
        return next(context, exception);
    }

    public void Close(int userId)
    {
        foreach (var connection in _open.Values.Where(c => c.User?.FindFirst("id")?.Value == userId.ToString()))
        {
            connection.Abort();
        }
    }
}
