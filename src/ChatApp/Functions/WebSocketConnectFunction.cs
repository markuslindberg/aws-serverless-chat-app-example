using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Serilog;

namespace ChatApp.Functions;

public sealed class WebSocketConnectFunction(IConnectionStore store, TimeProvider clock, ILogger logger)
{
    public WebSocketConnectFunction() : this(Startup.Store(), TimeProvider.System, Startup.Logger) { }

    public Task<APIGatewayProxyResponse> HandleAsync(APIGatewayProxyRequest request, ILambdaContext context) =>
        Invocation.RunAsync(context, logger, async (_, token) =>
        {
            var registeredAt = clock.GetUtcNow();
            var lease = registeredAt.AddHours(2).ToUnixTimeSeconds();
            await store.PutAsync(new Connection(request.RequestContext.ConnectionId, lease, registeredAt.ToUnixTimeSeconds()), token);
            return new APIGatewayProxyResponse { StatusCode = 200, Body = "Connected" };
        });
}
