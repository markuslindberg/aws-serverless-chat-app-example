using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    private readonly TestClock clock = new();
    private readonly TaskCompletionSource sendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource sendCanceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int running;
    private int peak;
    private int delayMs;
    private bool pendingSocketReady;

    private ILogger Logger => new LoggerConfiguration().WriteTo.Sink(this).CreateLogger();
    private WebSocketRequestFunction Request => new(this, Region, Logger);
    private WebSocketResponseFunction Delivery => new(this, this, Region, clock, Logger);

    private static T Fixture<T>(string name)
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".json"));
        return new SourceGeneratorLambdaJsonSerializer<LambdaJsonSerializerContext>().Deserialize<T>(stream);
    }

    [Fact]
    public async Task TwoClientsExchangeTextWithoutEcho()
    {
        var request = Fixture<APIGatewayProxyRequest>("request");
        var connect = new WebSocketConnectFunction(this, clock, Logger);
        var now = clock.GetUtcNow();
        foreach (var id in new[] { "bob", "alice" })
        {
            request.RequestContext.ConnectionId = id;
            Assert.Equal(200, (await connect.HandleAsync(request, context)).StatusCode);
        }
        Assert.All(connections, connection =>
        {
            Assert.Equal(now.AddHours(2).ToUnixTimeSeconds(), connection.ExpiresAt);
            Assert.Equal(now.ToUnixTimeSeconds(), connection.RegisteredAt);
        });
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
        var detail = JsonNode.Parse(entry.Detail)!;
        var messageId = detail["MessageId"]!.GetValue<string>();
        Assert.True(Guid.TryParse(messageId, out _));
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(new
        {
            ChatId = "DEFAULT",
            SenderConnectionId = "alice",
            Message = "hello Bob",
            MessageId = messageId,
            OriginRegion = Region
        }), detail));
        using var evt = new MemoryStream(Encoding.UTF8.GetBytes($"{{\"region\":\"{Region}\",\"detail\":{entry.Detail}}}"));
        var message = new SourceGeneratorLambdaJsonSerializer<LambdaJsonSerializerContext>().Deserialize<CloudWatchEvent<MessageEvent>>(evt);
        connections.Add(new Connection("bob", long.MaxValue));
        await Delivery.HandleAsync(message, context);
        Assert.Equal("{\"data\":\"hello Bob\"}", sent["bob"]);
        Assert.Contains(logs, entry => JsonNode.Parse(entry) is { } log
            && log["FailureCategory"]?.GetValue<string>() == "RetryableServiceError"
            && log.AsObject().ContainsKey("FailedEntries")
            && log["FailedEntries"] is null);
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
        Assert.Contains(logs, entry => JsonNode.Parse(entry)?["FailedEntries"]?.GetValue<int>() == count);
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
        connections.Add(new Connection("expired", clock.GetUtcNow().ToUnixTimeSeconds()));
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
    public async Task GoneDuringHandshakeKeepsLeaseForLaterDelivery()
    {
        var request = Fixture<APIGatewayProxyRequest>("request");
        request.RequestContext.ConnectionId = "pending";
        await new WebSocketConnectFunction(this, clock, Logger).HandleAsync(request, context);
        var message = Fixture<CloudWatchEvent<MessageEvent>>("legacy");
        clock.Advance(TimeSpan.FromSeconds(9));
        await Delivery.HandleAsync(message, context);
        Assert.Empty(removed);
        Assert.Empty(sent);

        pendingSocketReady = true;
        clock.Advance(TimeSpan.FromSeconds(1));
        await Delivery.HandleAsync(message, context);
        Assert.Equal("{\"data\":\"hello Bob\"}", sent["pending"]);

        pendingSocketReady = false;
        await Delivery.HandleAsync(message, context);
        Assert.Equal("pending", Assert.Single(removed));
    }

    [Fact]
    public async Task PermanentCallbackFailureDoesNotRetryHealthyPosts()
    {
        connections.AddRange([new("denied", long.MaxValue), new("bob", long.MaxValue)]);
        await Delivery.HandleAsync(Fixture<CloudWatchEvent<MessageEvent>>("legacy"), context);
        Assert.Equal("bob", Assert.Single(sent).Key);
        Assert.Contains(logs, entry => JsonNode.Parse(entry)?["PermanentFailures"]?.GetValue<int>() == 1);
        AssertRedaction();
    }

    [Fact]
    public async Task DeadlineCancelsOutstandingSend()
    {
        context.RemainingTime = TimeSpan.FromMilliseconds(350);
        connections.Add(new Connection("bob", long.MaxValue));
        delayMs = Timeout.Infinite;
        var delivery = Delivery.HandleAsync(Fixture<CloudWatchEvent<MessageEvent>>("legacy"), context);
        await sendStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(delivery.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAsync<InvalidOperationException>(() => delivery.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(sendCanceled.Task.IsCompletedSuccessfully);
        Assert.Empty(sent);
    }

    [Fact]
    public async Task InvalidLeasesDoNotBlockRecipientsOnLaterPages()
    {
        using var client = new FakeTable();
        var store = new ConnectionStore(client, "ChatConnectionsTable", Logger);
        await new WebSocketResponseFunction(store, this, Region, clock, Logger)
            .HandleAsync(Fixture<CloudWatchEvent<MessageEvent>>("legacy"), context);
        Assert.Equal("bob", Assert.Single(sent).Key);
        Assert.Contains(logs, entry => JsonNode.Parse(entry)?["Reason"]?.GetValue<string>() == "InvalidKeyOrExpiry");
        Assert.Contains(logs, entry => JsonNode.Parse(entry)?["Reason"]?.GetValue<string>() == "InvalidRegistration");
    }

    [Fact]
    public async Task QueryFailureStillFailsDelivery()
    {
        using var client = new FakeTable(failRead: true);
        var store = new ConnectionStore(client, "ChatConnectionsTable", Logger);
        await Assert.ThrowsAsync<InvalidOperationException>(() => new WebSocketResponseFunction(store, this, Region, clock, Logger)
            .HandleAsync(Fixture<CloudWatchEvent<MessageEvent>>("legacy"), context));
        Assert.Empty(sent);
        AssertRedaction();
    }

    private sealed class FakeTable(bool failRead = false) : AmazonDynamoDBClient("local", "local", Amazon.RegionEndpoint.EUNorth1)
    {
        public override Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
        {
            if (failRead)
                throw new AmazonDynamoDBException("private-token");

            if (request.ExclusiveStartKey is { Count: > 0 })
                return Task.FromResult(new QueryResponse
                {
                    Items = [new() { ["connectionId"] = new("bob"), ["ttl"] = new() { N = "4102444800" } }]
                });

            var startKey = new Dictionary<string, AttributeValue>
            {
                ["chatId"] = new("DEFAULT"),
                ["connectionId"] = new("malformed")
            };
            return Task.FromResult(new QueryResponse
            {
                Items =
                [
                    new() { ["connectionId"] = new("missing-expiry") },
                    new() { ["connectionId"] = new("malformed"), ["ttl"] = new() { N = "4102444800" }, ["registeredAt"] = new("not-a-number") }
                ],
                LastEvaluatedKey = startKey
            });
        }
    }

    [Fact]
    [Trait("Scope", "Integration")]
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
        var store = new ConnectionStore(client, table, Logger);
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
            case "pending" when !pendingSocketReady: throw new GoneException("private-token");
            case "denied": throw new ForbiddenException("private-token") { StatusCode = System.Net.HttpStatusCode.Forbidden };
            case "throttled": throw new Amazon.ApiGatewayManagementApi.Model.LimitExceededException("private-header");
            case "throw": throw new IOException("private-token");
        }
        var count = Interlocked.Increment(ref running);
        lock (sent)
            peak = Math.Max(peak, count);
        sendStarted.TrySetResult();
        try
        {
            await Task.Delay(delayMs, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            sendCanceled.TrySetResult();
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref running);
        }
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

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 12, 29, 0, 0, 0, TimeSpan.Zero);
        private DeadlineTimer? timer;

        public override DateTimeOffset GetUtcNow() => now;

        internal void Advance(TimeSpan by)
        {
            now += by;
            timer?.Fire(now);
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            timer = new DeadlineTimer(callback, state, now + dueTime);

        private sealed class DeadlineTimer(TimerCallback callback, object? state, DateTimeOffset dueAt) : ITimer
        {
            private TimerCallback? action = callback;

            internal void Fire(DateTimeOffset now)
            {
                if (now >= dueAt)
                    Interlocked.Exchange(ref action, null)?.Invoke(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

            public void Dispose() => Interlocked.Exchange(ref action, null);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
