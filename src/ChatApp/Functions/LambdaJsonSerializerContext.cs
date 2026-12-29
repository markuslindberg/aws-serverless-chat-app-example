using System.Text.Json.Serialization;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.CloudWatchEvents;
using ChatApp.Events;

namespace ChatApp.Functions;

/// <summary>Wire types shared by API Gateway and EventBridge Lambda entry points.</summary>
[JsonSerializable(typeof(APIGatewayProxyRequest))]
[JsonSerializable(typeof(APIGatewayProxyResponse))]
[JsonSerializable(typeof(CloudWatchEvent<MessageEvent>))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
public partial class LambdaJsonSerializerContext : JsonSerializerContext
{
}