namespace Web;

public sealed class OrdersClient(HttpClient http)
{
    private const string Items = "api/items";
    private readonly string baseUrl = "/api/orders/";

    public Task<HttpResponseMessage> CreateAsync()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, baseUrl);
        return http.SendAsync(request);
    }

    public Task<string?> GetItemAsync(int id) => http.GetFromJsonAsync<string>($"{Items}/{id}");

    public Task<string> GetByAsync() => http.GetStringAsync(Items + "/by?x=1");

    public Task<HttpResponseMessage> DeleteUnknownAsync() => http.DeleteAsync("api/nothing");
}
