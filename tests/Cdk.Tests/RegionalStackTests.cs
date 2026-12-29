using System.Text.Json;
using System.Text.Json.Nodes;
using Amazon.CDK.Assertions;
using Xunit;

namespace Cdk.Tests;

public sealed class RegionalStackTests
{
    private const string Api = "WebSocketApi34BCF99B";
    private const string Table = "ChatConnectionsTable4CFD974F";
    private const string Bus = "ChatEventBus23227876";
    private const string Delivery = "WebSocketResponseLambda09FAE0C1";
    private const string ForwardRole = "CrossRegionRoleED05CEF4";
    private const string TargetFailures = "EventBridgeFailures2B596AE0";
    private const string ExecutionFailures = "ExecutionFailures8AB799BA";

    [Theory]
    [InlineData("eu-north-1", "eu-central-1")]
    [InlineData("eu-central-1", "eu-north-1")]
    public void RegionalStackPreservesResourcesAndRestrictsDelivery(string region, string peer)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "../../../../../cdk/cdk.out", $"ChatAppStack-{region}.template.json");
        var json = File.ReadAllText(path);
        var template = Template.FromString(json);
        var stack = JsonNode.Parse(json)!;
        var resources = stack["Resources"]!.AsObject();
        var peerBus = Join($"arn:aws:events:{peer}:", Ref("AWS::AccountId"), ":event-bus/", Ref(Bus));

        template.ResourceCountIs("AWS::DynamoDB::Table", 1);
        template.ResourceCountIs("AWS::Events::EventBus", 1);
        Exact("Delete", resources[Table]!["DeletionPolicy"]);
        Exact(new
        {
            AttributeDefinitions = new[] { new { AttributeName = "chatId", AttributeType = "S" }, new { AttributeName = "connectionId", AttributeType = "S" } },
            BillingMode = "PAY_PER_REQUEST",
            KeySchema = new[] { new { AttributeName = "chatId", KeyType = "HASH" }, new { AttributeName = "connectionId", KeyType = "RANGE" } },
            TableName = "ChatConnectionsTable",
            TimeToLiveSpecification = new { AttributeName = "ttl", Enabled = true }
        }, Props(resources, Table));
        Exact("ChatEventBus", Props(resources, Bus)["Name"]);
        Exact(new { Name = $"websocket-api-{region}" }, stack["Outputs"]!["bucketName"]!["Export"]);
        Exact(Url("wss", region), stack["Outputs"]!["bucketName"]!["Value"]);

        CheckApi(template, resources);
        CheckFunctionsAndRoles(template, resources, region, peerBus);
        CheckRouting(template, resources, region, peerBus);
        CheckFailureDestinations(template, resources);
        template.ResourceCountIs("AWS::CloudWatch::Alarm", 0);
        Assert.Null(Props(resources, "WebSocketStageC46B7E43")["AccessLogSettings"]);
    }

    [Theory]
    [InlineData("eu-north-1")]
    [InlineData("eu-central-1")]
    public void OptInMonitoringUsesRegionalNotificationsAndMetadataOnlyAccessLogs(string region)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "../../../../../artifacts/cdk-observed", $"ChatAppStack-{region}.template.json");
        var resources = JsonNode.Parse(File.ReadAllText(path))!["Resources"]!.AsObject();
        var settings = Props(resources, "WebSocketStageC46B7E43")["AccessLogSettings"]!;
        var logGroup = (string)settings["DestinationArn"]!["Fn::GetAtt"]![0]!;
        Exact(7, Props(resources, logGroup)["RetentionInDays"]);
        Exact(new Dictionary<string, string>
        {
            ["requestId"] = "$context.requestId",
            ["route"] = "$context.routeKey",
            ["status"] = "$context.status",
            ["integrationStatus"] = "$context.integration.status",
            ["latencyMs"] = "$context.integration.latency"
        }, JsonNode.Parse((string)settings["Format"]!));

        var alarms = OfType(resources, "AWS::CloudWatch::Alarm").ToArray();
        foreach (var alarm in alarms)
        {
            Exact(new[] { Join($"arn:aws:sns:{region}:", Ref("AWS::AccountId"), ":ChatAppDemoAlarms") }, alarm["AlarmActions"]);
            Exact("notBreaching", alarm["TreatMissingData"]);
            Exact((string?)alarm["MetricName"] == "ApproximateAgeOfOldestMessage" ? 300 : 1, alarm["Threshold"]);
        }

        Assert.Equal(new[]
        {
            "ApproximateAgeOfOldestMessage", "ApproximateAgeOfOldestMessage",
            "ApproximateNumberOfMessagesVisible", "ApproximateNumberOfMessagesVisible",
            "AsyncEventsDropped", "DestinationDeliveryFailures",
            "Errors", "Errors", "Errors", "Errors",
            "FailedInvocations", "FailedInvocations",
            "InvocationsFailedToBeSentToDlq", "InvocationsFailedToBeSentToDlq",
            "PermanentFailures", "Throttles", "Throttles", "Throttles", "Throttles"
        }, alarms.Select(a => (string)a["MetricName"]!).Order(StringComparer.Ordinal));

        foreach (var metric in new[] { "FailedInvocations", "InvocationsFailedToBeSentToDlq" })
        {
            var targets = alarms.Where(a => (string?)a["MetricName"] == metric)
                .Select(alarm =>
                {
                    Exact("AWS/Events", alarm["Namespace"]);
                    var dimensions = alarm["Dimensions"]!.AsArray();
                    var bus = dimensions.Single(d => (string?)d!["Name"] == "EventBusName");
                    Exact(Ref(Bus), bus!["Value"]);
                    return (string)dimensions.Single(d => (string?)d!["Name"] == "RuleName")!["Value"]!["Ref"]!;
                });
            Assert.Equal(["ForwardChatMessageB897F6AC", "ProcessRequestRole0110B383"], targets.Order(StringComparer.Ordinal));
        }

        var filter = Assert.Single(OfType(resources, "AWS::Logs::MetricFilter"));
        Exact(new[]
        {
            new { MetricNamespace = "ChatApp/Delivery", MetricName = "PermanentFailures", MetricValue = "$.PermanentFailures" }
        }, filter["MetricTransformations"]);
    }

    private static void CheckApi(Template template, JsonObject resources)
    {
        template.ResourceCountIs("AWS::ApiGatewayV2::Route", 3);
        Exact("WEBSOCKET", Props(resources, Api)["ProtocolType"]);
        Exact(new
        {
            ApiId = Ref(Api),
            AutoDeploy = true,
            StageName = "chat",
            DefaultRouteSettings = new { ThrottlingBurstLimit = 20, ThrottlingRateLimit = 10 }
        }, Props(resources, "WebSocketStageC46B7E43"));

        foreach (var (route, handler) in new[] { ("$connect", "WebSocketConnectLambdaE7B5592F"), ("$disconnect", "WebSocketDisconnectLambdaDF2CC90E"), ("$default", "WebSocketRequestLambdaA440FB60") })
        {
            var props = OfType(resources, "AWS::ApiGatewayV2::Route").Single(p => (string?)p["RouteKey"] == route);
            Exact(Ref(Api), props["ApiId"]);
            Exact(route == "$connect" ? "AWS_IAM" : "NONE", props["AuthorizationType"]);
            var integrationId = (string)props["Target"]!["Fn::Join"]![1]![1]!["Ref"]!;
            var integration = Props(resources, integrationId);
            Exact("AWS_PROXY", integration["IntegrationType"]);
            Exact(Arn(handler), integration["IntegrationUri"]!["Fn::Join"]![1]![1]);
        }
    }

    private static void CheckFunctionsAndRoles(Template template, JsonObject resources, string region, object peerBus)
    {
        template.ResourceCountIs("AWS::Lambda::Function", 4);
        template.ResourceCountIs("AWS::Logs::LogGroup", 4);
        template.ResourceCountIs("AWS::IAM::Role", 5);
        template.ResourceCountIs("AWS::IAM::Policy", 5);
        template.ResourceCountIs("AWS::IAM::ManagedPolicy", 0);
        var table = new { TABLE_NAME = Ref(Table) };
        var asset = (string)Props(resources, Delivery)["Code"]!["S3Key"]!;
        Assert.EndsWith(".zip", asset);
        CheckHandler("WebSocketConnectLambdaE7B5592F", "Connect", table, Allow("dynamodb:PutItem", Arn(Table)));
        CheckHandler("WebSocketDisconnectLambdaDF2CC90E", "Disconnect", table, Allow("dynamodb:DeleteItem", Arn(Table)));
        CheckHandler("WebSocketRequestLambdaA440FB60", "Request", new { BUS_NAME = Ref(Bus) }, Allow("events:PutEvents", Arn(Bus)));
        CheckHandler(Delivery, "Response", new { TABLE_NAME = Ref(Table), WEBSOCKET_URL = Url("https", region) },
            Allow(new[] { "dynamodb:DeleteItem", "dynamodb:Query" }, Arn(Table)),
            Allow("execute-api:ManageConnections", Join($"arn:aws:execute-api:{region}:", Ref("AWS::AccountId"), ":", Ref(Api), "/chat/POST/@connections/*")),
            Allow("sqs:SendMessage", Arn(ExecutionFailures)));
        CheckRole(ForwardRole, "events.amazonaws.com", Allow("events:PutEvents", peerBus));

        void CheckHandler(string id, string operation, object settings, params object[] grants)
        {
            var function = Props(resources, id);
            var name = $"WebSocket{operation}Function";
            Exact(name, function["FunctionName"]);
            Exact($"ChatApp::ChatApp.Functions.{name}::HandleAsync", function["Handler"]);
            Exact("dotnet10", function["Runtime"]);
            Exact(new[] { "x86_64" }, function["Architectures"]);
            Exact(asset, function["Code"]!["S3Key"]);
            Exact(settings, function["Environment"]!["Variables"]);
            Exact(id == Delivery ? 30 : 5, function["Timeout"]);
            Exact("Active", function["TracingConfig"]!["Mode"]);
            var group = (string)function["LoggingConfig"]!["LogGroup"]!["Ref"]!;
            Exact(7, Props(resources, group)["RetentionInDays"]);
            var role = (string)function["Role"]!["Fn::GetAtt"]![0]!;
            CheckRole(role, "lambda.amazonaws.com", [Allow(new[] { "xray:PutTelemetryRecords", "xray:PutTraceSegments" }, "*"), .. grants]);
        }

        void CheckRole(string id, string principal, params object[] grants)
        {
            var role = Props(resources, id);
            Assert.Null(role["Policies"]);
            Exact(new[] { new { Action = "sts:AssumeRole", Effect = "Allow", Principal = new { Service = principal } } }, role["AssumeRolePolicyDocument"]!["Statement"]);
            if (id == ForwardRole)
            {
                Assert.Null(role["ManagedPolicyArns"]);
            }
            else
            {
                Exact(new[] { Join("arn:", Ref("AWS::Partition"), ":iam::aws:policy/service-role/AWSLambdaBasicExecutionRole") }, role["ManagedPolicyArns"]);
            }

            var policy = OfType(resources, "AWS::IAM::Policy").Single(p => (string?)p["Roles"]![0]!["Ref"] == id);
            Exact(new[] { Ref(id) }, policy["Roles"]);
            Exact(grants, policy["PolicyDocument"]!["Statement"]);
        }
    }

    private static void CheckRouting(Template template, JsonObject resources, string region, object peerBus)
    {
        template.ResourceCountIs("AWS::Events::Rule", 2);
        foreach (var forward in new[] { false, true })
        {
            var rule = Props(resources, forward ? "ForwardChatMessageB897F6AC" : "ProcessRequestRole0110B383");
            Exact(Ref(Bus), rule["EventBusName"]);
            Exact("ENABLED", rule["State"]);
            var pattern = new Dictionary<string, string[]> { ["source"] = ["WebSocketRequestFunction"], ["detail-type"] = ["ChatMessageReceived"] };
            if (forward)
            {
                pattern["region"] = [region];
            }

            Exact(pattern, rule["EventPattern"]);
            var target = Assert.Single(rule["Targets"]!.AsArray())!;
            Exact(forward ? peerBus : Arn(Delivery), target["Arn"]);
            Exact(forward ? Arn(ForwardRole) : null, target["RoleArn"]);
            Exact(new { MaximumEventAgeInSeconds = 300, MaximumRetryAttempts = 2 }, target["RetryPolicy"]);
            Exact(Arn(TargetFailures), target["DeadLetterConfig"]!["Arn"]);
        }
    }

    private static void CheckFailureDestinations(Template template, JsonObject resources)
    {
        template.ResourceCountIs("AWS::SQS::Queue", 2);
        template.ResourceCountIs("AWS::SQS::QueuePolicy", 2);
        var config = Assert.Single(OfType(resources, "AWS::Lambda::EventInvokeConfig"));
        Exact(Ref(Delivery), config["FunctionName"]);
        Exact("$LATEST", config["Qualifier"]);
        Exact(300, config["MaximumEventAgeInSeconds"]);
        Exact(2, config["MaximumRetryAttempts"]);
        Exact(Arn(ExecutionFailures), config["DestinationConfig"]!["OnFailure"]!["Destination"]);
        foreach (var queue in new[] { TargetFailures, ExecutionFailures })
        {
            Exact(86400, Props(resources, queue)["MessageRetentionPeriod"]);
            Exact(true, Props(resources, queue)["SqsManagedSseEnabled"]);
            var policy = OfType(resources, "AWS::SQS::QueuePolicy").Single(p => (string?)p["Queues"]![0]!["Ref"] == queue);
            Exact(new[] { Ref(queue) }, policy["Queues"]);
            var statements = policy["PolicyDocument"]!["Statement"]!.AsArray();
            Assert.Equal(queue == TargetFailures ? 3 : 1, statements.Count);
            Exact("Deny", statements[0]!["Effect"]);
            Exact("false", statements[0]!["Condition"]!["Bool"]!["aws:SecureTransport"]);
            var sources = new List<string>();
            foreach (var grant in statements.Skip(1))
            {
                Exact("Allow", grant!["Effect"]);
                Exact("sqs:SendMessage", grant["Action"]);
                Exact(Arn(queue), grant["Resource"]);
                Exact(new { Service = "events.amazonaws.com" }, grant["Principal"]);
                sources.Add((string)grant["Condition"]!["ArnEquals"]!["aws:SourceArn"]!["Fn::GetAtt"]![0]!);
            }
            Assert.Equal(queue == TargetFailures ? ["ForwardChatMessageB897F6AC", "ProcessRequestRole0110B383"] : [], sources.Order());
        }
    }

    private static IEnumerable<JsonNode> OfType(JsonObject resources, string type) =>
        resources.Where(r => (string?)r.Value!["Type"] == type).Select(r => r.Value!["Properties"]!);

    private static JsonNode Props(JsonObject resources, string id) => resources[id]!["Properties"]!;
    private static object Allow(object action, object resource) => new { Action = action, Effect = "Allow", Resource = resource };
    private static object Url(string scheme, string region) => Join($"{scheme}://", Ref(Api), $".execute-api.{region}.", Ref("AWS::URLSuffix"), "/chat");
    private static object Ref(string id) => new { Ref = id };
    private static object Arn(string id) => new Dictionary<string, string[]> { ["Fn::GetAtt"] = [id, "Arn"] };
    private static object Join(params object[] parts) => new Dictionary<string, object[]> { ["Fn::Join"] = ["", parts] };

    private static void Exact(object? expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonSerializer.SerializeToNode(expected), actual), $"Expected {JsonSerializer.Serialize(expected)}, got {actual}");
}
