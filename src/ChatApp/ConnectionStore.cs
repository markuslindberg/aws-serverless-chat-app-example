using System.Globalization;
using System.Runtime.CompilerServices;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Serilog;

namespace ChatApp;

public sealed record Connection(string Id, long ExpiresAt, long? RegisteredAt = null);

public interface IConnectionStore
{
    Task PutAsync(Connection connection, CancellationToken token);
    Task DeleteAsync(string id, CancellationToken token);
    IAsyncEnumerable<Connection> ReadAsync(CancellationToken token);
}

public sealed class ConnectionStore(IAmazonDynamoDB client, string table, ILogger logger) : IConnectionStore
{
    public Task PutAsync(Connection connection, CancellationToken token)
    {
        var item = Key(connection.Id);
        item["ttl"] = new AttributeValue { N = connection.ExpiresAt.ToString(CultureInfo.InvariantCulture) };
        if (connection.RegisteredAt is { } registered)
            item["registeredAt"] = new AttributeValue { N = registered.ToString(CultureInfo.InvariantCulture) };

        return client.PutItemAsync(table, item, token);
    }

    public Task DeleteAsync(string id, CancellationToken token) => client.DeleteItemAsync(table, Key(id), token);

    public async IAsyncEnumerable<Connection> ReadAsync([EnumeratorCancellation] CancellationToken token)
    {
        var query = new QueryRequest
        {
            TableName = table,
            KeyConditionExpression = "chatId = :room",
            ExpressionAttributeValues = new() { [":room"] = new(ChatId.DEFAULT) },
            ProjectionExpression = "connectionId, #expiry, registeredAt",
            ExpressionAttributeNames = new() { ["#expiry"] = "ttl" },
            Limit = 100
        };

        do
        {
            var page = await client.QueryAsync(query, token);
            foreach (var item in page.Items ?? [])
            {
                if (!item.TryGetValue("connectionId", out var id) || string.IsNullOrEmpty(id.S)
                    || !item.TryGetValue("ttl", out var ttl) || !TryReadTimestamp(ttl, out var expiresAt))
                {
                    logger.Warning("Skipped invalid connection: {Reason}", "InvalidKeyOrExpiry");
                    continue;
                }

                if (!item.TryGetValue("registeredAt", out var registered))
                {
                    yield return new Connection(id.S, expiresAt);
                }
                else if (TryReadTimestamp(registered, out var registeredAt) && registeredAt < expiresAt)
                {
                    yield return new Connection(id.S, expiresAt, registeredAt);
                }
                else
                {
                    logger.Warning("Skipped invalid connection: {Reason}", "InvalidRegistration");
                }
            }

            query.ExclusiveStartKey = page.LastEvaluatedKey;
        }
        while (query.ExclusiveStartKey is { Count: > 0 });
    }

    private static bool TryReadTimestamp(AttributeValue value, out long timestamp) =>
        long.TryParse(value.N, NumberStyles.None, CultureInfo.InvariantCulture, out timestamp) && timestamp > 0;

    private static Dictionary<string, AttributeValue> Key(string id) => new()
    {
        ["chatId"] = new(ChatId.DEFAULT),
        ["connectionId"] = new(id)
    };
}
