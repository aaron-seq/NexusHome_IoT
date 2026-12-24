using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace NexusHome.IoT.Application.Hubs;

[Authorize(Policy = "UserAccess")]
public class SmartDeviceStatusHub : Hub
{
    private readonly ILogger<SmartDeviceStatusHub> _logger;

    public SmartDeviceStatusHub(ILogger<SmartDeviceStatusHub> logger)
    {
        _logger = logger;
    }

    public override async Task OnConnectedAsync()
    {
        _logger.LogInformation("Client {ConnectionId} connected to device status hub", Context.ConnectionId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        _logger.LogInformation("Client {ConnectionId} disconnected from device status hub", Context.ConnectionId);
        await base.OnDisconnectedAsync(exception);
    }
}
