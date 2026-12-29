using System.Diagnostics;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Serilog;

[assembly: LambdaSerializer(typeof(SourceGeneratorLambdaJsonSerializer<ChatApp.Functions.LambdaJsonSerializerContext>))]

namespace ChatApp.Functions;

internal static class Invocation
{
    internal static async Task<T> RunAsync<T>(
        ILambdaContext context, ILogger logger, Func<ILogger, CancellationToken, Task<T>> action, TimeProvider? clock = null)
    {
        using var activity = new Activity(context.FunctionName).SetIdFormat(ActivityIdFormat.W3C).Start();
        var log = logger.ForContext("RequestId", context.AwsRequestId)
            .ForContext("TraceId", activity.TraceId.ToString())
            .ForContext("Function", context.FunctionName);
        var start = Stopwatch.GetTimestamp();
        var budget = context.RemainingTime - TimeSpan.FromMilliseconds(250);
        using var deadline = new CancellationTokenSource(budget > TimeSpan.Zero ? budget : Timeout.InfiniteTimeSpan, clock ?? TimeProvider.System);
        if (budget <= TimeSpan.Zero)
            await deadline.CancelAsync();

        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            var result = await action(log, deadline.Token);
            log.Information(
                "Completed in {DurationMs} ms, status {StatusCode}",
                Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                (result as APIGatewayProxyResponse)?.StatusCode ?? 200);
            return result;
        }
        catch (Exception error)
        {
            log.Error("Failed in {DurationMs} ms: {ErrorType}", Stopwatch.GetElapsedTime(start).TotalMilliseconds, error.GetType().Name);

            // Lambda also logs unhandled exceptions. Never pass SDK messages or inputs to the runtime.
            throw new InvalidOperationException("Chat invocation failed");
        }
    }
}
