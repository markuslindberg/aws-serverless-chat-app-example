using System.Net;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Runtime;
using ChatApp.Events;
using Serilog;

namespace ChatApp.Functions;

public sealed class WebSocketRequestFunction(IEventPublisher publisher, string region, ILogger logger)
{
    public WebSocketRequestFunction() : this(Startup.Publisher(), Startup.Region, Startup.Logger) { }

    public Task<APIGatewayProxyResponse> HandleAsync(APIGatewayProxyRequest request, ILambdaContext context) =>
        Invocation.RunAsync(context, logger, async (log, token) =>
        {
            if (request.IsBase64Encoded || ChatFrame.Encode(request.Body) is null)
                return new APIGatewayProxyResponse { StatusCode = 400, Body = "Invalid text frame" };

            var message = new MessageEvent
            {
                MessageId = Guid.NewGuid().ToString(),
                OriginRegion = region,
                SenderConnectionId = request.RequestContext.ConnectionId,
                ChatId = ChatId.DEFAULT,
                Message = request.Body
            };
            log = log.ForContext("MessageId", message.MessageId);
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                bool transient;
                int? failedEntries = null;
                string failure;
                try
                {
                    var response = await publisher.PublishAsync(message, token);
                    var entry = response.Entries is [var single] ? single : null;
                    if (response.FailedEntryCount == 0 && entry is { ErrorCode: null } && !string.IsNullOrEmpty(entry.EventId))
                    {
                        log.Information("Published on attempt {Attempt}", attempt);
                        return new APIGatewayProxyResponse { StatusCode = 200, Body = "Ok" };
                    }

                    transient = entry?.ErrorCode is "InternalFailure" or "ThrottlingException";
                    failedEntries = response.FailedEntryCount;
                    failure = transient ? "RetryableEntry" : "RejectedOrInvalidEntry";
                }
                catch (AmazonServiceException error)
                {
                    transient = error.StatusCode is HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
                        || error.ErrorCode is "ThrottlingException" or "InternalFailure"
                        || error.InnerException is HttpRequestException;
                    failure = transient ? "RetryableServiceError" : "ServiceError";
                }
                catch (HttpRequestException)
                {
                    transient = true;
                    failure = "TransportError";
                }

                log.Warning("Publish attempt {Attempt} failed: {FailureCategory}; failed entries: {FailedEntries}", attempt, failure, failedEntries);
                if (!transient || attempt >= 3)
                    break;

                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), token);
            }

            throw new InvalidOperationException("Event rejected");
        });
}
