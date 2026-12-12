using Fixture.Things.Grpc;

namespace Things.Client;

public sealed class ThingClient(Fixture.Things.Grpc.Things.ThingsClient client)
{
    public async Task<string> GetNameAsync(string id)
    {
        var reply = await client.GetThingAsync(new GetThingRequest { Id = id });
        return reply.Name;
    }

    public string GetNameSync(string id) => client.GetThing(new GetThingRequest { Id = id }).Name;

    public void Watch(string id) => client.WatchThings(new GetThingRequest { Id = id });

    public Task<ThingReply> PingAsync(string id) => client.PingAsync(new GetThingRequest { Id = id }).ResponseAsync;
}
