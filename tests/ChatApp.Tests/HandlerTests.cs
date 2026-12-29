using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Amazon.ApiGatewayManagementApi.Model;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.EventBridge;
using Amazon.EventBridge.Model;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.CloudWatchEvents;
using Amazon.Lambda.Serialization.SystemTextJson;
using Amazon.Lambda.TestUtilities;
using ChatApp.Events;
using ChatApp.Functions;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;
using Xunit;
using Xunit.Abstractions;

namespace ChatApp.Tests;

public sealed class HandlerTests(ITestOutputHelper output) : IEventPublisher, IWebSocketSender, IConnectionStore, ILogEventSink
{
    private const string Region = "eu-north-1";
    private readonly TestLambdaContext context = new() { RemainingTime = TimeSpan.FromSeconds(30), FunctionName = "test" };
    private readonly ConcurrentDictionary<string, string> sent = new();
    private readonly ConcurrentBag<string> removed = [];
    private readonly List<MessageEvent> published = [];
    private readonly ConcurrentBag<string> logs = [];
    private readonly Queue<PutEventsResponse> results = new();
    private readonly List<Connection> connections = [];
    private int running;
    private int peak;
    private int delayMs;

    private ILogger Logger => new LoggerConfiguration().WriteTo.Sink(this).CreateLogger();
    private WebSocketRequestFunction Request => new(this, Region, Logger);
    private WebSocketResponseFunction Delivery => new(this, this, Region, TimeProvider.System, Logger);

    private static T Fixture<T>(string name)
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".json"));
        return new SourceGeneratorLambdaJsonSerializer<LambdaJsonSerializerContext>().Deserialize<T>(stream);
    }

    [Fact]
    public async Task TwoClientsExchangeTextWithoutEcho()
    {
        var request = Fixture<APIGatewayProxyRequest>("request");
        var connect = new WebSocketConnectFunction(this, TimeProvider.System, Logger);
        var now = DateTimeOffset.UtcNow;
        foreach (var id in new[] { "bob", "alice" })
        {
            request.RequestContext.ConnectionId = id;
            Assert.Equal(200, (await connect.HandleAsync(request, context)).StatusCode);
        }
        Assert.InRange(connections[0].ExpiresAt, now.AddHours(2).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds());
        results.Enqueue(Failure("ThrottlingException"));
        Assert.Equal(200, (await Request.HandleAsync(request, context)).StatusCode);
        Assert.Equal(2, published.Count);
        Assert.NotEmpty(published[0].MessageId!);
        Assert.Equal(published[0].MessageId, published[1].MessageId);
        Assert.Equal(Region, published[0].OriginRegion);
        Assert.Equal("DEFAULT", published[0].ChatId);
        await Delivery.HandleAsync(new() { Detail = published[0] }, context);
        Assert.Equal("{\"data\":\"hello Bob\"}", Assert.Single(sent).Value);
        output.WriteLine($"alice -> bob: {sent["bob"]}");
        await new WebSocketDisconnectFunction(this, Logger).HandleAsync(request, context);
        Assert.Equal("alice", Assert.Single(removed));
        AssertRedaction();
    }

    [Fact]
    public async Task PublisherRetainsWireContractAndRetriesServiceThrottling()
    {
        using var client = new FakeBus();
        var handler = new WebSocketRequestFunction(new EventPublisher(client, "ChatEventBus"), Region, Logger);
        await handler.HandleAsync(Fixture<APIGatewayProxyRequest>("request"), context);
        Assert.Equal(2, client.Attempts.Count);
        var entry = client.Attempts[0];
        Assert.Equal(entry.Detail, client.Attempts[1].Detail);
        Assert.Equal("ChatEventBus", entry.EventBusName);
        Assert.Equal("WebSocketRequestFunction", entry.Source);
        Assert.Equal("ChatMessageReceived", entry.DetailType);
        using var detail = JsonDocument.Parse(entry.Detail);
        Assert.Equal("alice", detail.RootElement.GetProperty("SenderConnectionId").GetString());
        Assert.Equal("hello Bob", detail.RootElement.GetProperty("Message").GetString());
        Assert.Equal(Region, detail.RootElement.GetProperty("OriginRegion").GetString());
        AssertRedaction();
    }

    private sealed class FakeBus() : AmazonEventBridgeClient("local", "local", Amazon.RegionEndpoint.EUNorth1)
    {
        public List<PutEventsRequestEntry> Attempts { get; } = [];

        public override Task<PutEventsResponse> PutEventsAsync(PutEventsRequest request, CancellationToken cancellationToken = default)
        {
            Attempts.Add(Assert.Single(request.Entries));
            if (Attempts.Count == 1)
                throw new AmazonEventBridgeException("private-token") { StatusCode = System.Net.HttpStatusCode.TooManyRequests };
            return Task.FromResult(new PutEventsResponse { FailedEntryCount = 0, Entries = [new() { EventId = "success" }] });
        }
    }

    [Fact]
    public async Task InvalidFramesNeverReachTheBus()
    {
        var request = Fixture<APIGatewayProxyRequest>("request");
        foreach (var body in new[] { null, " ", new string('x', 32769), new string('"', 6000), new string('a', 32758) })
        {
            request.Body = body;
            Assert.Equal(400, (await Request.HandleAsync(request, context)).StatusCode);
        }
        request.Body = "aGVsbG8=";
        request.IsBase64Encoded = true;
        Assert.Equal(400, (await Request.HandleAsync(request, context)).StatusCode);
        Assert.Empty(published);
        request.IsBase64Encoded = false;
        request.Body = new string('a', 32757);
        Assert.Equal(200, (await Request.HandleAsync(request, context)).StatusCode);
    }

    [Theory]
    [InlineData(0, "AccessDeniedException", null)]
    [InlineData(1, null, "unexpected-success")]
    [InlineData(0, null, null)]
    public async Task BothCountAndEntryMustConfirmPublication(int count, string? error, string? eventId)
    {
        results.Enqueue(new PutEventsResponse
        {
            FailedEntryCount = count,
            Entries = [new() { ErrorCode = error, EventId = eventId }]
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => Request.HandleAsync(Fixture<APIGatewayProxyRequest>("request"), context));
        Assert.Single(published);
    }

    [Theory]
    [InlineData("InternalFailure", 3)]
    [InlineData("AccessDeniedException", 1)]
    [InlineData(null, 1)]
    public async Task FailedEntriesCannotSucceed(string? code, int attempts)
    {
        for (var i = 0; i < attempts; i++)
            results.Enqueue(code is null ? new PutEventsResponse() : Failure(code));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Request.HandleAsync(Fixture<APIGatewayProxyRequest>("request"), context));
        Assert.Equal(attempts, published.Count);
        AssertRedaction();
    }

    [Fact]
    public async Task LegacyEventSkipsExpiredAndSenderAndFinishesHealthyPostsBeforeFailure()
    {
        var message = Fixture<CloudWatchEvent<MessageEvent>>("legacy");
        connections.AddRange(new[] { "alice", "gone", "throttled", "throw", "bob" }.Select(id => new Connection(id, long.MaxValue)));
        connections.Add(new Connection("expired", DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Delivery.HandleAsync(message, context));
        Assert.DoesNotContain("private-token", error.ToString());
        Assert.Equal("gone", Assert.Single(removed));
        Assert.Equal("bob", Assert.Single(sent).Key);
        AssertRedaction();
        connections.Clear();
        connections.Add(new Connection("alice", long.MaxValue));
        message.Region = "eu-central-1";
        await Delivery.HandleAsync(message, context);
        Assert.Equal("{\"data\":\"hello Bob\"}", sent["alice"]);
    }

    [Fact]
    public async Task DeadlineCancelsOutstandingSend()
    {
        context.RemainingTime = TimeSpan.FromMilliseconds(350);
        connections.Add(new Connection("bob", long.MaxValue));
        delayMs = Timeout.Infinite;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Delivery.HandleAsync(Fixture<CloudWatchEvent<MessageEvent>>("legacy"), context).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task LocalTablePaginatesAndDeletesRealKeys()
    {
        var endpoint = Environment.GetEnvironmentVariable("DYNAMODB_LOCAL_URL");
        Assert.True(Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.IsLoopback, "Run ./verify.sh with Docker.");
        using var client = new AmazonDynamoDBClient("local", "local", new AmazonDynamoDBConfig { ServiceURL = endpoint, AuthenticationRegion = Region });
        var table = $"chat{Guid.NewGuid():N}";
        await client.CreateTableAsync(new CreateTableRequest
        {
            TableName = table,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions = [new("chatId", ScalarAttributeType.S), new("connectionId", ScalarAttributeType.S)],
            KeySchema = [new("chatId", KeyType.HASH), new("connectionId", KeyType.RANGE)]
        });
        var store = new ConnectionStore(client, table);
        for (var i = 0; i < 201; i++)
            await store.PutAsync(new Connection($"id{i}", 4102444800), default);
        await store.DeleteAsync("id0", default);
        delayMs = 25;
        var delivery = new WebSocketResponseFunction(store, this, Region, TimeProvider.System, Logger);
        var watch = Stopwatch.StartNew();
        await delivery.HandleAsync(Fixture<CloudWatchEvent<MessageEvent>>("legacy"), context);
        output.WriteLine($"200 recipients, 25ms callback, peak {peak}, elapsed {watch.ElapsedMilliseconds} ms");
        Assert.InRange(peak, 2, 8);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
        Assert.Equal(200, sent.Count);
        Assert.DoesNotContain("id0", sent.Keys);
    }

    private static PutEventsResponse Failure(string code) => new()
    {
        FailedEntryCount = 1,
        Entries = [new() { ErrorCode = code, ErrorMessage = "private-header" }]
    };

    Task<PutEventsResponse> IEventPublisher.PublishAsync(MessageEvent message, CancellationToken token)
    {
        published.Add(message);
        return Task.FromResult(results.TryDequeue(out var result) ? result : new PutEventsResponse
        {
            FailedEntryCount = 0,
            Entries = [new() { EventId = "success" }]
        });
    }

    async Task IWebSocketSender.SendAsync(string id, byte[] data, CancellationToken token)
    {
        switch (id)
        {
            case "gone": throw new GoneException("private-token");
            case "throttled": throw new Amazon.ApiGatewayManagementApi.Model.LimitExceededException("private-header");
            case "throw": throw new IOException("private-token");
        }
        var count = Interlocked.Increment(ref running);
        lock (sent)
            peak = Math.Max(peak, count);
        await Task.Delay(delayMs, token);
        Interlocked.Decrement(ref running);
        sent[id] = Encoding.UTF8.GetString(data);
    }

    Task IConnectionStore.PutAsync(Connection connection, CancellationToken token)
    {
        connections.Add(connection);
        return Task.CompletedTask;
    }

    Task IConnectionStore.DeleteAsync(string id, CancellationToken token)
    {
        removed.Add(id);
        return Task.CompletedTask;
    }

    IAsyncEnumerable<Connection> IConnectionStore.ReadAsync(CancellationToken token) => connections.ToAsyncEnumerable();

    void ILogEventSink.Emit(LogEvent logEvent)
    {
        using var writer = new StringWriter();
        new CompactJsonFormatter().Format(logEvent, writer);
        logs.Add(writer.ToString());
    }

    private void AssertRedaction()
    {
        var text = string.Join("\n", logs);
        Assert.Contains("TraceId", text);
        foreach (var secret in new[] { "private-header", "private-token", "hello Bob", "Authorization", "X-Amz-Security-Token" })
            Assert.DoesNotContain(secret, text);
    }
}
