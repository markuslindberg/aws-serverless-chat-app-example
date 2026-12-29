# Chat delivery and operations

[Regional routing](README.md#regional-routing) is symmetric. C# CDK v2 keeps the original stack and resource identities, stage `chat` and `websocket-api-REGION` exports. One framework-dependent Linux x64 archive supplies four `dotnet10` functions per stack. The pinned CDK CLI ignores `--all` on `synth`, so verification names both stacks explicitly and disables lookups.

## Connection lease

```mermaid
sequenceDiagram
    participant Client
    participant API as API Gateway
    participant Connect as Connect Lambda
    participant Table as Regional DynamoDB
    participant Disconnect as Disconnect Lambda
    Client->>API: SigV4 WebSocket upgrade
    alt IAM denies $connect
        API-->>Client: Reject before Lambda
    else Authorized
        API->>Connect: Gateway connection ID
        Connect->>Table: PutItem with two-hour lease
        Connect-->>API: Connected
        API-->>Client: Upgrade
        API->>Disconnect: $disconnect (best effort)
        Disconnect->>Table: DeleteItem by both keys
    end
```

**Authorization decision:** IAM avoids a new identity service for a CLI demo. Every authorized caller shares `DEFAULT`. The publisher treats the entire body as text, never as room or identity metadata. The stage throttles at 10 requests/s with burst 20. API Gateway rejects binary frames; the handler also rejects base64 input. No route response is configured.

`ChatConnectionsTable` has string partition key `chatId`, string sort key `connectionId`, and numeric `ttl` (Unix seconds). No discovery or scan is needed. DynamoDB TTL removal is asynchronous; delivery checks expiry independently. API Gateway's two-hour session ceiling bounds the lease. The demo destroys the table; explicitly decide retention, backup, access and deletion policy before non-demo use.

## Publish and fan-out

```mermaid
sequenceDiagram
    participant Request as Request Lambda
    participant Bus as ChatEventBus
    participant Peer as Peer bus
    participant Response as Regional response Lambda
    participant Table as Regional DynamoDB
    participant API as Callback API
    Request->>Bus: PutEvents (one validated entry)
    alt Entry rejected
        Bus-->>Request: Retry transient errors only, otherwise fail
    else Accepted
        opt Event region equals local region
            Bus->>Peer: Forward once; peer runs its delivery rule
        end
        Bus->>Response: Local or replicated event
        loop Query through LastEvaluatedKey
            Response->>Table: Query DEFAULT
            Response->>API: POST active recipients, excluding local sender
            alt HTTP 410
                Response->>Table: Delete stale key
            else Other failure
                Response->>Response: Finish healthy sends, then fail invocation
            end
        end
    end
```

Both rules match `source: WebSocketRequestFunction` and `detail-type: ChatMessageReceived`. Forwarding also matches the envelope `region` and can write only to the other region's bus. Example `detail`:

```json
{
  "ChatId": "DEFAULT",
  "SenderConnectionId": "alice",
  "Message": "hello Bob",
  "MessageId": "f77638d7-09e1-4b78-b557-cf20bff41148",
  "OriginRegion": "eu-north-1"
}
```

The publisher generates the ID once per invocation and preserves it across up to three publish attempts. Acceptance requires zero failed entries and one successful event ID. Old events use envelope `region` and `id`. The same connection ID in the peer region is not the sender. Clients receive only `{"data":"hello Bob"}`.

**Delivery decision:** bounded retries favor reaching healthy clients over exactly-once delivery. The callback SDK allows two retries. Each EventBridge target has two retries and a five-minute age limit for handoff failures, with a regional target failure queue. After Lambda accepts delivery, asynchronous function errors have their own two retries, five-minute age limit and separate execution failure queue. Throttling and service errors can retry within the age window. Queues enforce TLS and use SQS-managed encryption and one-day retention. They can contain message bodies: restrict readers and replay only after inspecting the failure. Replaying a whole event can repeat successful sends. There is no ordering, replay history or deduplication guarantee.

**Capacity:** a single hot partition and one callback per recipient per message limit room size. Queries are eventually consistent and page at 100 items. A local run with 200 active connections, DynamoDB Local and simulated 25 ms callbacks took about 0.75 s with eight concurrent posts against a 30 s timeout. This is not an AWS throughput guarantee. All handlers reserve 250 ms for cancellation; connect, disconnect and publish have five-second timeouts. Measure under real quotas before increasing traffic or sharding the room.

**Observability:** Lambda active tracing remains on. Structured logs retain request and Activity trace IDs, durations, publish attempts and failed counts, message IDs, stale recipients and delivery failures for seven days. SDK exception messages, payloads and headers are excluded. The legacy X-Ray SDK's automatic downstream subsegments are not emitted; assess OpenTelemetry export separately. Monitor errors, throttles, duration, both queue depths, failed target deliveries and Lambda destination delivery failures.
