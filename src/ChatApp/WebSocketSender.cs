using Amazon.ApiGatewayManagementApi;
using Amazon.ApiGatewayManagementApi.Model;

namespace ChatApp;

public interface IWebSocketSender
{
    Task SendAsync(string id, byte[] data, CancellationToken token);
}

public sealed class WebSocketSender(IAmazonApiGatewayManagementApi client) : IWebSocketSender
{
    public async Task SendAsync(string id, byte[] data, CancellationToken token)
    {
        using var stream = new MemoryStream(data, writable: false);
        await client.PostToConnectionAsync(new PostToConnectionRequest { ConnectionId = id, Data = stream }, token);
    }
}
