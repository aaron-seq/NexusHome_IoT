using Microsoft.AspNetCore.SignalR.Client;

namespace NexusHome.Web.Services;

/// <summary>
/// Listens for device changes while someone is signed in. The API sends none yet (#60), so pages
/// also ask for new values themselves. It closes a connection when its access token expires, and
/// the automatic reconnect then asks for a new token.
/// </summary>
public sealed class LiveUpdates(Session session, HttpClient http, ILogger<LiveUpdates> logger) : IAsyncDisposable
{
    private HubConnection? _hub;

    public event Action? DevicesChanged;

    public async Task StartAsync()
    {
        _hub = new HubConnectionBuilder()
            .WithUrl(new Uri(http.BaseAddress!, "hubs/deviceStatus"), options => options.AccessTokenProvider = session.GetTokenAsync)
            .WithAutomaticReconnect()
            .Build();
        _hub.On<string, string>("ReceiveStatusUpdate", (_, _) => DevicesChanged?.Invoke());

        try
        {
            await _hub.StartAsync();
        }
        catch (Exception exception)
        {
            logger.LogInformation(exception, "No live updates. Pages keep asking for new values");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_hub is not null)
        {
            await _hub.DisposeAsync();
            _hub = null;
        }
    }
}
