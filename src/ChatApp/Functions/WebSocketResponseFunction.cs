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
    public WebSocketResponseFunction() : this(Startup.Store(), Startup.Sender(), Startup.Region, TimeProvider.System, Startup.Logger) { }

    public Task HandleAsync(CloudWatchEvent<MessageEvent> input, ILambdaContext context) =>
        Invocation.RunAsync(context, logger, async (log, token) =>
        {
            var message = input.Detail;
            var origin = message.OriginRegion ?? input.Region;
            if (message.ChatId != ChatId.DEFAULT || string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(message.SenderConnectionId))
                throw new InvalidOperationException("Invalid event");

            var data = Invocation.Frame(message.Message) ?? throw new InvalidOperationException("Invalid frame");
            var stale = 0;
            var failed = 0;
            var options = new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = token };
            try
            {
                await Parallel.ForEachAsync(store.ReadAsync(token), options, async (connection, cancellation) =>
                {
                    if (connection.ExpiresAt <= clock.GetUtcNow().ToUnixTimeSeconds()
                        || (origin == region && connection.Id == message.SenderConnectionId))
                        return;

                    try
                    {
                        await SendOrRemoveAsync(connection.Id, cancellation);
                    }
                    catch (Exception error) when (!cancellation.IsCancellationRequested)
                    {
                        Interlocked.Increment(ref failed);
                        log.Warning("Recipient failed: {ErrorType}", error.GetType().Name);
                    }
                });
            }
            finally
            {
                log.Information(
                    "Delivery {MessageId}: {StaleRecipients} stale, {DeliveryFailures} failed",
                    Guid.TryParse(message.MessageId ?? input.Id, out var id) ? id : null,
                    stale,
                    failed);
            }

            if (failed > 0)
                throw new InvalidOperationException("Partial delivery");

            return true;

            async Task SendOrRemoveAsync(string id, CancellationToken cancellation)
            {
                try
                {
                    await sender.SendAsync(id, data, cancellation);
                }
                catch (AmazonServiceException error) when (error is GoneException || error.StatusCode == HttpStatusCode.Gone)
                {
                    Interlocked.Increment(ref stale);
                    await store.DeleteAsync(id, cancellation);
                }
            }
        });
}
