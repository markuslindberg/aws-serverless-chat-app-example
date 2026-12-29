using Amazon.CDK;
using Amazon.CDK.AWS.Apigatewayv2;
using Amazon.CDK.AWS.CloudWatch;
using Amazon.CDK.AWS.CloudWatch.Actions;
using Amazon.CDK.AWS.Events;
using Amazon.CDK.AWS.Lambda;
using Amazon.CDK.AWS.Logs;
using Amazon.CDK.AWS.SNS;
using Amazon.CDK.AWS.SQS;

namespace Cdk;

internal sealed class ChatObservability(Stack scope, string topicName)
{
    private const string DeliveryNamespace = "ChatApp/Delivery";
    private const string PermanentFailures = "PermanentFailures";
    private readonly SnsAction action = new(Topic.FromTopicArn(
        scope, "AlarmTopic", $"arn:{scope.Partition}:sns:{scope.Region}:{scope.Account}:{topicName}"));

    internal void AccessLogs(WebSocketStage stage)
    {
        var logs = new LogGroup(scope, "WebSocketAccessLogs", new LogGroupProps
        {
            Retention = RetentionDays.ONE_WEEK,
            RemovalPolicy = RemovalPolicy.DESTROY
        });
        ((CfnStage)stage.Node.DefaultChild!).AccessLogSettings = new CfnStage.AccessLogSettingsProperty
        {
            DestinationArn = logs.LogGroupArn,
            Format = """
                {"requestId":"$context.requestId","route":"$context.routeKey","status":"$context.status","integrationStatus":"$context.integration.status","latencyMs":"$context.integration.latency"}
                """
        };
    }

    internal void Handler(string id, Function handler)
    {
        Alarm($"{id}Errors", handler.MetricErrors(OneMinute()), 1);
        Alarm($"{id}Throttles", handler.MetricThrottles(OneMinute()), 1);
    }

    internal void Delivery(Function handler)
    {
        Alarm("DestinationDeliveryFailures", handler.Metric("DestinationDeliveryFailures", OneMinute()), 1);
        Alarm("AsyncEventsDropped", handler.Metric("AsyncEventsDropped", OneMinute()), 1);
        _ = new MetricFilter(scope, "PermanentCallbackFailures", new MetricFilterProps
        {
            LogGroup = handler.LogGroup,
            FilterPattern = FilterPattern.NumberValue("$.PermanentFailures", ">", 0),
            MetricNamespace = DeliveryNamespace,
            MetricName = PermanentFailures,
            MetricValue = "$.PermanentFailures"
        });
        Alarm("PermanentCallbackFailuresAlarm", new Metric(new MetricProps
        {
            Namespace = DeliveryNamespace,
            MetricName = PermanentFailures,
            Period = Duration.Minutes(1),
            Statistic = "Sum"
        }), 1);
    }

    internal void FailureQueue(string id, Queue queue)
    {
        var options = new MetricOptions { Period = Duration.Minutes(1), Statistic = "Maximum" };
        Alarm($"{id}Backlog", queue.MetricApproximateNumberOfMessagesVisible(options), 1);
        Alarm($"{id}Oldest", queue.MetricApproximateAgeOfOldestMessage(options), 300);
    }

    internal void Rule(string id, EventBus bus, Rule rule)
    {
        AlarmRule("FailedInvocations");
        AlarmRule("InvocationsFailedToBeSentToDlq");

        void AlarmRule(string metric) => Alarm($"{id}{metric}", new Metric(new MetricProps
        {
            Namespace = "AWS/Events",
            MetricName = metric,
            DimensionsMap = new Dictionary<string, string> { ["EventBusName"] = bus.EventBusName, ["RuleName"] = rule.RuleName },
            Period = Duration.Minutes(1),
            Statistic = "Sum"
        }), 1);
    }

    private static MetricOptions OneMinute() => new() { Period = Duration.Minutes(1), Statistic = "Sum" };

    private void Alarm(string id, IMetric metric, double threshold)
    {
        var alarm = new Alarm(scope, id, new AlarmProps
        {
            Metric = metric,
            Threshold = threshold,
            EvaluationPeriods = 1,
            ComparisonOperator = ComparisonOperator.GREATER_THAN_OR_EQUAL_TO_THRESHOLD,
            TreatMissingData = TreatMissingData.NOT_BREACHING
        });
        alarm.AddAlarmAction(action);
    }
}
