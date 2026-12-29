using Amazon.ApiGatewayManagementApi;
using Amazon.DynamoDBv2;
using Amazon.EventBridge;
using Serilog;
using Serilog.Formatting.Compact;

namespace ChatApp;

internal static class Startup
{
    internal static ILogger Logger { get; } = new LoggerConfiguration()
        .WriteTo.Console(new RenderedCompactJsonFormatter())
        .CreateLogger();

    internal static string Region => Required("AWS_REGION");

    internal static ConnectionStore Store() => new(new AmazonDynamoDBClient(), Required("TABLE_NAME"), Logger);

    internal static EventPublisher Publisher() => new(
        new AmazonEventBridgeClient(new AmazonEventBridgeConfig { MaxErrorRetry = 0 }),
        Required("BUS_NAME"));

    internal static WebSocketSender Sender()
    {
        var url = Required("WEBSOCKET_URL");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Invalid WEBSOCKET_URL");

        return new WebSocketSender(new AmazonApiGatewayManagementApiClient(
            new AmazonApiGatewayManagementApiConfig { ServiceURL = url, MaxErrorRetry = 2 }));
    }

    private static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"Missing {name}");
}
