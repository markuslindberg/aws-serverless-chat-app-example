using System.Text.Json;
using Amazon.EventBridge;
using Amazon.EventBridge.Model;
using ChatApp.Events;

namespace ChatApp;

public interface IEventPublisher
{
    Task<PutEventsResponse> PublishAsync(MessageEvent message, CancellationToken token);
}

public sealed class EventPublisher(IAmazonEventBridge client, string bus) : IEventPublisher
{
    public Task<PutEventsResponse> PublishAsync(MessageEvent message, CancellationToken token)
    {
        var entry = new PutEventsRequestEntry
        {
            EventBusName = bus,
            Source = "WebSocketRequestFunction",
            DetailType = "ChatMessageReceived",
            Detail = JsonSerializer.Serialize(message)
        };
        return client.PutEventsAsync(new PutEventsRequest { Entries = [entry] }, token);
    }
}
