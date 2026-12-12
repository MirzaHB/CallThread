namespace Radar.Core;

public sealed record RadarFrame(int Id, byte[] Data);

public sealed record RadarImage(int FrameId, string Path);

public sealed record Observation(int FrameId, double Range);

/// <summary>Reads frames from the antenna and raises them as events.</summary>
public sealed class RadialRadarFrameSource
{
    public event Func<RadarFrame, Task>? NewFrame;

    public event EventHandler<string>? StatusChanged;

    public async Task PumpAsync(int id)
    {
        StatusChanged?.Invoke(this, "pumping");
        var frame = new RadarFrame(id, new byte[16]);
        if (NewFrame is not null)
            await NewFrame.Invoke(frame);
    }
}

/// <summary>Turns frames into images and observations.</summary>
public sealed class RadarImageProcessor
{
    public event Func<RadarImage, Task>? ProcessedImage;

    public event Action<Observation>? NewObservation;

    public RadarImageProcessor(RadialRadarFrameSource source)
    {
        source.NewFrame += OnNewFrameAsync;
        source.StatusChanged += (_, status) => LogStatus(status);
    }

    private async Task OnNewFrameAsync(RadarFrame frame)
    {
        var image = Render(frame);
        var handler = NewObservation;
        if (handler != null) handler(new Observation(frame.Id, 1.5));
        await (ProcessedImage?.Invoke(image) ?? Task.CompletedTask);
    }

    private static RadarImage Render(RadarFrame frame) => new(frame.Id, $"/tmp/{frame.Id}.png");

    private static void LogStatus(string status) => Console.WriteLine(status);
}

/// <summary>Keeps the latest observations.</summary>
public sealed class ObservationStore
{
    private readonly List<Observation> _items = [];

    public ObservationStore(RadarImageProcessor processor)
    {
        processor.NewObservation += Add;
        processor.NewObservation -= Add;
        processor.NewObservation += Add;
        processor.ProcessedImage += async image =>
        {
            Console.WriteLine(image.Path);
            await SaveAsync(image);
        };
    }

    private static Task SaveAsync(RadarImage image) => File.WriteAllTextAsync(image.Path + ".txt", "saved");

    public void Add(Observation observation) => _items.Add(observation);
}
