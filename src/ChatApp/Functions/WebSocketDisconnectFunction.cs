using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Serilog;

namespace ChatApp.Functions;

public sealed class WebSocketDisconnectFunction(IConnectionStore store, ILogger logger)
{
    public WebSocketDisconnectFunction() : this(Startup.Store(), Startup.Logger) { }

    public Task<APIGatewayProxyResponse> HandleAsync(APIGatewayProxyRequest request, ILambdaContext context) =>
        Invocation.RunAsync(context, logger, async (_, token) =>
        {
            await store.DeleteAsync(request.RequestContext.ConnectionId, token);
            return new APIGatewayProxyResponse { StatusCode = 200, Body = "Disconnected" };
        });
}
