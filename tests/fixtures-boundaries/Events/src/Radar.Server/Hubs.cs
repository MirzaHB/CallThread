using Microsoft.AspNetCore.SignalR;
using Radar.Core;

namespace Radar.Server;

public interface IRadarClient
{
    Task FrameReady(int frameId);
}

public sealed class RadarHub : Hub<IRadarClient>
{
    public Task Subscribe(string area) => Groups.AddToGroupAsync(Context.ConnectionId, area);

    public Task<int> GetFrameCount() => Task.FromResult(42);

    public Task Ping() => Task.CompletedTask;
}

public sealed class AmsHub : Hub
{
    public async Task HandleFlyerState(string state)
    {
        await Clients.All.SendAsync("FlyerUpdated", state);
    }

    public Task Ping() => Task.CompletedTask;
}

/// <summary>Pushes processed images to connected viewers.</summary>
public sealed class RadarService
{
    private readonly IHubContext<RadarHub, IRadarClient> _hub;

    public RadarService(RadarImageProcessor processor, IHubContext<RadarHub, IRadarClient> hub)
    {
        _hub = hub;
        processor.ProcessedImage += image => BroadcastAsync(image);
    }

    public Task BroadcastAsync(RadarImage image) => _hub.Clients.All.FrameReady(image.FrameId);
}
