using Fixture.Things.Grpc;
using Grpc.Core;

namespace Things.Server;

public sealed class ThingsService(ThingStore store) : Fixture.Things.Grpc.Things.ThingsBase
{
    public override Task<ThingReply> GetThing(GetThingRequest request, ServerCallContext context)
        => Task.FromResult(store.Load(request.Id));

    public override async Task WatchThings(GetThingRequest request, IServerStreamWriter<ThingReply> responseStream, ServerCallContext context)
        => await responseStream.WriteAsync(store.Load(request.Id));
}

public sealed class ThingStore
{
    public ThingReply Load(string id) => new() { Id = id, Name = "thing " + id };
}
