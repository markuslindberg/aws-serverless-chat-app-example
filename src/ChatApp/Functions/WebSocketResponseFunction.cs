using System.Net;
using Amazon.ApiGatewayManagementApi.Model;
using Amazon.Lambda.CloudWatchEvents;
using Amazon.Lambda.Core;
using Amazon.Runtime;
using ChatApp.Events;
using Serilog;

namespace ChatApp.Functions;

public sealed class WebSocketResponseFunction(
    IConnectionStore store, IWebSocketSender sender, string region, TimeProvider clock, ILogger logger)
{
    private const long HandshakeGraceSeconds = 10;

    public WebSocketResponseFunction() : this(Startup.Store(), Startup.Sender(), Startup.Region, TimeProvider.System, Startup.Logger) { }

    public Task HandleAsync(CloudWatchEvent<MessageEvent> input, ILambdaContext context) =>
        Invocation.RunAsync(
            context,
            logger,
            async (log, token) =>
            {
                var message = input.Detail ?? throw new InvalidOperationException("Missing event detail");
                var origin = message.OriginRegion ?? input.Region;
                if (message.ChatId != ChatId.DEFAULT || string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(message.SenderConnectionId))
                    throw new InvalidOperationException("Invalid event");

                var data = ChatFrame.Encode(message.Message) ?? throw new InvalidOperationException("Invalid frame");
                var stale = 0;
                var pending = 0;
                var retryable = 0;
                var permanent = 0;
                var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token };
                try
                {
                    await Parallel.ForEachAsync(store.ReadAsync(token), options, async (connection, cancellation) =>
                    {
                        var now = clock.GetUtcNow().ToUnixTimeSeconds();
                        if (connection.ExpiresAt <= now
                            || (origin == region && connection.Id == message.SenderConnectionId))
                            return;

                        try
                        {
                            await SendOrRemoveAsync(connection, now, cancellation);
                        }
                        catch (Exception error) when (!cancellation.IsCancellationRequested
                            && error is AmazonServiceException or HttpRequestException or IOException)
                        {
                            Interlocked.Increment(ref retryable);
                            log.Warning("Recipient may be retried: {ErrorType}", error.GetType().Name);
                        }
                    });
                }
                finally
                {
                    log.Information(
                        "Delivery {MessageId}: {StaleRecipients} removed, {PendingRecipients} pending, {RetryableFailures} retryable, {PermanentFailures} permanent",
                        Guid.TryParse(message.MessageId ?? input.Id, out var id) ? id : null,
                        stale,
                        pending,
                        retryable,
                        permanent);
                }

                if (retryable > 0)
                    throw new InvalidOperationException("Partial delivery");

                return true;

                async Task SendOrRemoveAsync(Connection connection, long attemptStartedAt, CancellationToken cancellation)
                {
                    try
                    {
                        await sender.SendAsync(connection.Id, data, cancellation);
                    }
                    catch (AmazonServiceException error) when (error is GoneException || error.StatusCode == HttpStatusCode.Gone)
                    {
                        // A callback can return 410 before the WebSocket handshake has completed.
                        if (connection.RegisteredAt is { } registered && attemptStartedAt - registered < HandshakeGraceSeconds)
                        {
                            Interlocked.Increment(ref pending);
                            return;
                        }

                        await store.DeleteAsync(connection.Id, cancellation);
                        Interlocked.Increment(ref stale);
                    }
                    catch (AmazonServiceException error) when (error.StatusCode is HttpStatusCode.Forbidden
                        or HttpStatusCode.Unauthorized or HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
                    {
                        Interlocked.Increment(ref permanent);
                        log.Warning("Recipient was not delivered and will not be retried for this failure: {StatusCode}", (int)error.StatusCode);
                    }
                }
            },
            clock);
}
