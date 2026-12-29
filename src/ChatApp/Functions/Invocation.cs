using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Serilog;

[assembly: LambdaSerializer(typeof(SourceGeneratorLambdaJsonSerializer<ChatApp.Functions.LambdaJsonSerializerContext>))]

namespace ChatApp.Functions;

internal static class Invocation
{
    internal static byte[]? Frame(string? message)
    {
        const int limit = 32 * 1024;
        if (string.IsNullOrWhiteSpace(message) || Encoding.UTF8.GetByteCount(message) > limit)
            return null;

        var frame = JsonSerializer.SerializeToUtf8Bytes(new { data = message });
        return frame.Length <= limit ? frame : null;
    }

    internal static async Task<T> RunAsync<T>(
        ILambdaContext context, ILogger logger, Func<ILogger, CancellationToken, Task<T>> action)
    {
        using var activity = new Activity(context.FunctionName).SetIdFormat(ActivityIdFormat.W3C).Start();
        var log = logger.ForContext("RequestId", context.AwsRequestId)
            .ForContext("TraceId", activity.TraceId.ToString())
            .ForContext("Function", context.FunctionName);
        var start = Stopwatch.GetTimestamp();
        using var deadline = new CancellationTokenSource();
        var budget = context.RemainingTime - TimeSpan.FromMilliseconds(250);
        if (budget > TimeSpan.Zero)
            deadline.CancelAfter(budget);
        else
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
