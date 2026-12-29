using Amazon.CDK;
using Amazon.CDK.AWS.Apigatewayv2;
using Amazon.CDK.AWS.DynamoDB;
using Amazon.CDK.AWS.Events;
using Amazon.CDK.AWS.IAM;
using Amazon.CDK.AWS.Lambda;
using Amazon.CDK.AWS.Logs;
using Amazon.CDK.AWS.SQS;
using Amazon.CDK.AwsApigatewayv2Authorizers;
using Amazon.CDK.AwsApigatewayv2Integrations;
using Constructs;
using Attribute = Amazon.CDK.AWS.DynamoDB.Attribute;
using CfnRule = Amazon.CDK.AWS.Events.CfnRule;
using Targets = Amazon.CDK.AWS.Events.Targets;

namespace Cdk;

internal sealed class ChatAppStack : Stack
{
    internal ChatAppStack(Construct scope, string region, string peerRegion, string? alarmTopicName)
        : base(scope, $"ChatAppStack-{region}", new StackProps { Env = new Amazon.CDK.Environment { Region = region } })
    {
        var monitoring = alarmTopicName is null ? null : new ChatObservability(this, alarmTopicName);
        var table = new Table(this, "ChatConnectionsTable", new TableProps
        {
            TableName = "ChatConnectionsTable",
            PartitionKey = new Attribute { Name = "chatId", Type = AttributeType.STRING },
            SortKey = new Attribute { Name = "connectionId", Type = AttributeType.STRING },
            TimeToLiveAttribute = "ttl",
            RemovalPolicy = RemovalPolicy.DESTROY,
            BillingMode = BillingMode.PAY_PER_REQUEST
        });
        var bus = new EventBus(this, "ChatEventBus", new EventBusProps { EventBusName = "ChatEventBus" });
        var connect = Handler("Connect", new() { ["TABLE_NAME"] = table.TableName });
        var disconnect = Handler("Disconnect", new() { ["TABLE_NAME"] = table.TableName });
        var publish = Handler("Request", new() { ["BUS_NAME"] = bus.EventBusName });
        table.Grant(connect, "dynamodb:PutItem");
        table.Grant(disconnect, "dynamodb:DeleteItem");
        bus.GrantPutEventsTo(publish);

        var api = new WebSocketApi(this, "WebSocketApi", new WebSocketApiProps
        {
            ApiName = "WebSocketApi",
            Description = "A regional WebSocket API for the multi-region chat application",
            ConnectRouteOptions = new WebSocketRouteOptions
            {
                Authorizer = new WebSocketIamAuthorizer(),
                Integration = new WebSocketLambdaIntegration("ConnectIntegration", connect)
            },
            DisconnectRouteOptions = new WebSocketRouteOptions
            {
                Integration = new WebSocketLambdaIntegration("DisconnectIntegration", disconnect)
            },
            DefaultRouteOptions = new WebSocketRouteOptions
            {
                Integration = new WebSocketLambdaIntegration("DefaultRouteIntegration", publish)
            }
        });
        var stage = new WebSocketStage(this, "WebSocketStage", new WebSocketStageProps
        {
            WebSocketApi = api,
            StageName = "chat",
            AutoDeploy = true,
            Throttle = new ThrottleSettings { RateLimit = 10, BurstLimit = 20 }
        });
        monitoring?.AccessLogs(stage);
        var deliver = Handler("Response", new()
        {
            ["TABLE_NAME"] = table.TableName,
            ["WEBSOCKET_URL"] = stage.CallbackUrl
        }, timeoutSeconds: 30);
        table.Grant(deliver, "dynamodb:Query", "dynamodb:DeleteItem");
        deliver.AddToRolePolicy(new PolicyStatement(new PolicyStatementProps
        {
            Actions = ["execute-api:ManageConnections"],
            Resources = [$"arn:{Partition}:execute-api:{Region}:{Account}:{api.ApiId}/{stage.StageName}/POST/@connections/*"]
        }));
        ConfigureDelivery(bus, deliver, peerRegion, monitoring);
        monitoring?.Handler("Connect", connect);
        monitoring?.Handler("Disconnect", disconnect);
        monitoring?.Handler("Request", publish);
        monitoring?.Handler("Response", deliver);
        monitoring?.Delivery(deliver);

        _ = new CfnOutput(this, "bucketName", new CfnOutputProps
        {
            Value = stage.Url,
            Description = "WebSocket API Url",
            ExportName = $"websocket-api-{Region}"
        });
    }

    private void ConfigureDelivery(EventBus bus, Function deliver, string peerRegion, ChatObservability? monitoring)
    {
        var targetFailures = FailureQueue("EventBridgeFailures");
        var executionFailures = FailureQueue("ExecutionFailures");
        // The L2 SqsDestination also grants queue discovery; Lambda only needs SendMessage.
        executionFailures.Grant(deliver, "sqs:SendMessage");
        _ = new CfnEventInvokeConfig(this, "DeliveryRetries", new CfnEventInvokeConfigProps
        {
            FunctionName = deliver.FunctionName,
            Qualifier = "$LATEST",
            MaximumEventAgeInSeconds = 300,
            MaximumRetryAttempts = 2,
            DestinationConfig = new CfnEventInvokeConfig.DestinationConfigProperty
            {
                OnFailure = new CfnEventInvokeConfig.OnFailureProperty { Destination = executionFailures.QueueArn }
            }
        });
        var process = new Rule(this, "ProcessRequestRole", new RuleProps
        {
            EventBus = bus,
            RuleName = "ProcessChatMessage",
            EventPattern = ChatMessages(),
            Targets = [new Targets.LambdaFunction(deliver, new Targets.LambdaFunctionProps
            {
                MaxEventAge = Duration.Minutes(5),
                RetryAttempts = 2,
                DeadLetterQueue = targetFailures
            })]
        });

        var peer = EventBus.FromEventBusArn(this, $"WebSocketBus-{peerRegion}",
            $"arn:{Partition}:events:{peerRegion}:{Account}:event-bus/{bus.EventBusName}");
        var role = new Role(this, "CrossRegionRole", new RoleProps
        {
            AssumedBy = new ServicePrincipal("events.amazonaws.com")
        });
        var forward = new Rule(this, "ForwardChatMessage", new RuleProps
        {
            EventBus = bus,
            RuleName = "ForwardChatMessage",
            EventPattern = ChatMessages(Region),
            Targets = [new Targets.EventBus(peer, new Targets.EventBusProps
            {
                Role = role,
                DeadLetterQueue = targetFailures
            })]
        });
        // The EventBus target does not expose retry options.
        ((CfnRule)forward.Node.DefaultChild!).AddPropertyOverride("Targets.0.RetryPolicy",
            new Dictionary<string, object> { ["MaximumEventAgeInSeconds"] = 300, ["MaximumRetryAttempts"] = 2 });
        monitoring?.FailureQueue("EventBridgeFailures", targetFailures);
        monitoring?.FailureQueue("ExecutionFailures", executionFailures);
        monitoring?.Rule("Process", bus, process);
        monitoring?.Rule("Forward", bus, forward);
    }

    private static EventPattern ChatMessages(string? origin = null) => new()
    {
        DetailType = ["ChatMessageReceived"],
        Source = ["WebSocketRequestFunction"],
        Region = origin is null ? null : [origin]
    };

    private Queue FailureQueue(string id) => new(this, id, new QueueProps
    {
        Encryption = QueueEncryption.SQS_MANAGED,
        EnforceSSL = true,
        RetentionPeriod = Duration.Days(1)
    });

    private Function Handler(string operation, Dictionary<string, string> environment, int timeoutSeconds = 5)
    {
        var name = $"WebSocket{operation}Function";
        var id = $"WebSocket{operation}Lambda";
        // Keep the original nested construct path and therefore the deployed logical IDs.
        var scope = new Construct(this, id);
        return new Function(scope, id, new FunctionProps
        {
            FunctionName = name,
            Handler = $"ChatApp::ChatApp.Functions.{name}::HandleAsync",
            Environment = environment,
            Code = Code.FromAsset("../artifacts/ChatApp.zip"),
            Runtime = Runtime.DOTNET_10,
            Architecture = Architecture.X86_64,
            Timeout = Duration.Seconds(timeoutSeconds),
            MemorySize = 256,
            Tracing = Tracing.ACTIVE,
            LogGroup = new LogGroup(scope, "Logs", new LogGroupProps
            {
                Retention = RetentionDays.ONE_WEEK,
                RemovalPolicy = RemovalPolicy.DESTROY
            })
        });
    }
}
