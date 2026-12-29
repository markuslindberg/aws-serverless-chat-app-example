using System.Globalization;
using System.Runtime.CompilerServices;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace ChatApp;

public sealed record Connection(string Id, long ExpiresAt);

public interface IConnectionStore
{
    Task PutAsync(Connection connection, CancellationToken token);
    Task DeleteAsync(string id, CancellationToken token);
    IAsyncEnumerable<Connection> ReadAsync(CancellationToken token);
}

public sealed class ConnectionStore(IAmazonDynamoDB client, string table) : IConnectionStore
{
    public Task PutAsync(Connection connection, CancellationToken token)
    {
        var item = Key(connection.Id);
        item["ttl"] = new AttributeValue { N = connection.ExpiresAt.ToString(CultureInfo.InvariantCulture) };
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
            ProjectionExpression = "connectionId, #expiry",
            ExpressionAttributeNames = new() { ["#expiry"] = "ttl" },
            Limit = 100
        };

        do
        {
            var page = await client.QueryAsync(query, token);
            foreach (var item in page.Items ?? [])
            {
                yield return new Connection(item["connectionId"].S, long.Parse(item["ttl"].N, CultureInfo.InvariantCulture));
            }

            query.ExclusiveStartKey = page.LastEvaluatedKey;
        }
        while (query.ExclusiveStartKey is { Count: > 0 });
    }

    private static Dictionary<string, AttributeValue> Key(string id) => new()
    {
        ["chatId"] = new(ChatId.DEFAULT),
        ["connectionId"] = new(id)
    };
}
