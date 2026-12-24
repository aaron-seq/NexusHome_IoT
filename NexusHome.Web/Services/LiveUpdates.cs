using Microsoft.AspNetCore.SignalR.Client;

namespace NexusHome.Web.Services;

/// <summary>
/// Tells the pages when to load their values again: when the API reports something, after a lost
/// connection, and every 30 seconds in any case, because the API does not report every change (#60).
/// It closes a connection when the access token expires, and reconnecting asks for a new one.
/// </summary>
public sealed class LiveUpdates(Session session, HttpClient http, ILogger<LiveUpdates> logger)
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AtMostEvery = TimeSpan.FromSeconds(2);
    private bool _willTell;

    public event Action? Changed;

    public event Action<Alert>? AlertRaised;

    /// <summary>For a page that changed something which is also shown elsewhere.</summary>
    public void TellChanged() => Changed?.Invoke();

    /// <summary>Runs until the user is <paramref name="gone"/>.</summary>
    public async Task RunAsync(CancellationToken gone)
    {
        await using var devices = Create("hubs/deviceStatus");
        devices.On<string, string>("ReceiveStatusUpdate", (_, _) => { _ = TellSoonAsync(); });
        await using var notifications = Create("hubs/notifications");
        notifications.On<Alert>("ReceiveDeviceAlert", alert =>
        {
            AlertRaised?.Invoke(alert);
            TellChanged();
        });

        using var timer = new PeriodicTimer(RefreshEvery);
        try
        {
            do
            {
                // The automatic reconnect gives up after a while, and does not cover the first attempt.
                await Task.WhenAll(ConnectAsync(devices, gone), ConnectAsync(notifications, gone));
                await timer.WaitForNextTickAsync(gone);
                TellChanged();
            }
            while (true);
        }
        catch (OperationCanceledException)
        {
            // The user signed out.
        }
    }

    // Every report of every device sends an update, and each load covers all that came before it.
    private async Task TellSoonAsync()
    {
        if (_willTell)
        {
            return;
        }

        _willTell = true;
        await Task.Delay(AtMostEvery);
        _willTell = false;
        TellChanged();
    }

    private HubConnection Create(string path)
    {
        var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(http.BaseAddress!, path), options => options.AccessTokenProvider = session.GetTokenAsync)
            .WithAutomaticReconnect()
            .Build();
        hub.Reconnected += _ =>
        {
            TellChanged();
            return Task.CompletedTask;
        };
        return hub;
    }

    private async Task ConnectAsync(HubConnection hub, CancellationToken gone)
    {
        if (hub.State != HubConnectionState.Disconnected)
        {
            return;
        }

        try
        {
            await hub.StartAsync(gone);
        }
        catch (Exception exception) when (!gone.IsCancellationRequested)
        {
            logger.LogInformation(exception, "No live updates. Pages keep asking for new values");
        }
    }
}
