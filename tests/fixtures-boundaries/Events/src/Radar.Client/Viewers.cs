using Microsoft.AspNetCore.SignalR.Client;

namespace Radar.Client;

public sealed class RadarViewer
{
    private readonly HubConnection _connection;

    public RadarViewer()
    {
        _connection = new HubConnectionBuilder().WithUrl("http://localhost:5000/hubs/radar").Build();
        _connection.On<int>("FrameReady", OnFrameReady);
    }

    public async Task StartAsync()
    {
        await _connection.StartAsync();
        await _connection.InvokeAsync("Subscribe", "north");
        var count = await _connection.InvokeAsync<int>("GetFrameCount");
        Console.WriteLine(count);
        await _connection.InvokeAsync("Ping");
    }

    private void OnFrameReady(int frameId) => Console.WriteLine(frameId);
}

public sealed class FlyerClient
{
    private const string Url = "http://localhost:5000/hubs/ams";
    private readonly HubConnection _connection = new HubConnectionBuilder().WithUrl(Url).Build();

    public FlyerClient()
    {
        _connection.On<string>("FlyerUpdated", state => Show(state));
    }

    public Task SendStateAsync(string state) => _connection.SendAsync("HandleFlyerState", state);

    private static void Show(string state) => Console.WriteLine(state);
}
