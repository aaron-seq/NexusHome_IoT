using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace NexusHome.IoT.Application.Hubs
{
    [Authorize(Policy = "UserAccess")]
    public class EnergyMonitoringHub : Hub { }

    [Authorize(Policy = "UserAccess")]
    public class SystemNotificationHub : Hub { }

    [Authorize(Policy = "UserAccess")]
    public class MaintenanceAlertHub : Hub { }
}
