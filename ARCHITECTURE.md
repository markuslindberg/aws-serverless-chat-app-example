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
        Connect->>Table: PutItem with registration time and two-hour lease
        Connect-->>API: Connected
        API-->>Client: Upgrade
        API->>Disconnect: $disconnect (best effort)
        Disconnect->>Table: DeleteItem by both keys
    end
```

**Authorization decision:** IAM avoids a new identity service for a CLI demo. Every authorized caller shares `DEFAULT`; there is no tenant isolation or per-message authorization. Default route settings throttle at 10 requests/s with burst 20; this is not a per-user quota or a way to revoke live sockets. The publisher treats the entire body as text, never as room or identity metadata. The handler rejects binary/base64 input. No route response is configured.

`ChatConnectionsTable` has string partition key `chatId`, string sort key `connectionId`, numeric `ttl`, and optional numeric `registeredAt` (Unix seconds). Legacy rows without `registeredAt` are treated as established. Delivery checks expiry regardless of DynamoDB's asynchronous TTL deletion and skips malformed leases without stopping the query. API Gateway's two-hour session ceiling bounds the lease.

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
            alt HTTP 410 within 10 seconds of registration
                Response->>Response: Keep pending lease for subsequent messages
            else HTTP 410 on established lease
                Response->>Table: Delete stale key
            else Permanent callback rejection
                Response->>Response: Record failure without retrying the whole event for it
            else Retryable failure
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

**Delivery decision:** bounded retries favor reaching healthy clients over exactly-once delivery. The callback SDK allows two retries. A callback can return `410` before a handshake completes; the grace period preserves the lease, not the missed frame. Permanent rejections such as `403` or `413` are counted and logged without failing the whole invocation for that recipient alone. A retryable recipient failure fails the invocation after healthy attempts finish and can duplicate those deliveries. There is no ordering, replay history or deduplication guarantee.

## Failure handling and monitoring

```mermaid
flowchart LR
  E[EventBridge rule] -->|Target handoff fails after retry policy| B[EventBridgeFailures queue]
  E -->|Lambda accepts the event| L[Lambda async delivery]
  L -->|Delivery succeeds| W[WebSocket recipients]
  L -->|Function fails after retry policy| Q[ExecutionFailures queue]
  L -->|Permanent callback rejection| M[Structured failure count]
  B --> A[Optional regional CloudWatch alarms]
  Q --> A
  M --> A
  A --> S[Regional SNS topic and operator]
```

Each EventBridge target allows two retries and a five-minute age limit for handoff failure. Lambda has a separate two-retry, five-minute policy for function errors after acceptance. Both queues enforce TLS and use SQS-managed encryption and one-day retention. They can contain chat text. Restrict queue readers; investigate by region and message ID where available without copying raw records into tickets. Fix the cause before replay. A whole-event replay can send duplicates to clients that already received it.

Lambda logs retain sanitized request and Activity IDs, durations, outcome counts, and message IDs for seven days. They exclude payloads, headers and SDK exception messages. Lambda tracing is active but the legacy SDK's automatic downstream subsegments are not emitted.

Pass `-c alarmTopicName=ChatAppDemoAlarms` to CDK diff and deploy to enable metadata-only API Gateway access logs plus regional alarms for Lambda errors and throttles, EventBridge target and DLQ failures, Lambda destination failures and dropped events, permanent callback failures, and both queue depths and oldest-message ages. Supply a standard SNS topic with that name **in each region**, an operator subscription, and a topic policy allowing CloudWatch alarm notifications. Configure API Gateway's regional CloudWatch logging role before enabling access logging. The stack does not own those account-level settings or automatically subscribe anyone.

For an alarm, check the regional rule or Lambda status, then the correct failure queue. A queue age alarm at five minutes gives time to act before the one-day expiry; it does not extend retention. For a notification drill in an isolated account, send a labeled synthetic record to each failure queue, verify the corresponding backlog alarm and SNS notification, then remove only the test records. This verifies alert wiring, not EventBridge or Lambda failure routing.

## Deployment and rollback

1. Use an explicitly approved, isolated account bootstrapped in both regions. Confirm account identity, AWS quotas, spending limits, and cleanup ownership. The fixed resource names support one pair of demo stacks per account. The table and demo logs are destructive on stack removal; decide retention, backup and deletion policy before using them for shared workloads.
2. Run offline verification. From `cdk/`, use the pinned CLI to review the deployed-template diff, IAM changes, and resource replacements before applying it:

   ```sh
   ./node_modules/.bin/cdk diff ChatAppStack-eu-north-1 ChatAppStack-eu-central-1 --method=template
   ./node_modules/.bin/cdk deploy ChatAppStack-eu-north-1 ChatAppStack-eu-central-1
   ```

3. If upgrading a pre-IAM deployment, schedule a drain or disconnect of legacy sessions before reopening the room. `$connect` authorization does not revoke already-open sockets. Verify unsigned rejection and signed reconnect after the cutover. Roll back by redeploying the previous verified revision in both regions; do not restore an unsigned stage to shared use.
4. After the demo, destroy the two named stacks with `./node_modules/.bin/cdk destroy ChatAppStack-eu-north-1 ChatAppStack-eu-central-1` from `cdk/`. This deletes the demo connection table and its data. Release separately created SNS subscriptions and topics only if they belong to the demo.

## AWS smoke test

After both stacks deploy, use the [client setup](README.md#optional-signed-clients-on-aws-billable) and a room with no other traffic. From the repository root, substitute the two exported endpoint URLs:

```sh
AWS_PROFILE=chat-demo .venv/bin/python scripts/smoke.py \
  wss://NORTH_API_ID.execute-api.eu-north-1.amazonaws.com/chat \
  wss://CENTRAL_API_ID.execute-api.eu-central-1.amazonaws.com/chat
```

Expected: both unsigned handshakes are rejected, each signed sender reaches local and peer recipients, and neither sender gets an echo in the two-second observation window. This script sends synthetic messages only. The offline checks do not run it against AWS.

**Capacity:** use a 200-recipient fixture as the starting measurement, not an AWS limit. The local fixture uses DynamoDB Local and simulated 25 ms callbacks; neither their timing nor local success proves production capacity. The query pages at 100, deliveries run up to eight concurrently, and delivery has a 30-second timeout with 250 ms reserved for cancellation. Before raising the target, measure end-to-end latency, missed and duplicate frames, throttling, and queue age under representative AWS quotas. Failover requires reconnecting to the surviving endpoint; leases and history do not move.
