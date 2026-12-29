# Two-region WebSocket chat

Four .NET 10 Lambda handlers serve one shared room in `eu-north-1` and `eu-central-1`. Each region stores only its own connections. EventBridge carries messages between them. There is no message history.

## Try it locally

Use Bash, .NET SDK 10.0.403 or a later 10.0.4xx patch, Node.js 24 LTS with npm, Python 3.12, Docker with Linux containers, curl 7.71+ and zip. Registry access is needed; AWS credentials, bootstrap and deployment are not.

```sh
./verify.sh
```

The two-client fixture connects Bob and Alice, sends `hello Bob` from Alice, and checks that only Bob receives:

```text
alice -> bob: {"data":"hello Bob"}
```

This invokes the real handlers with a simulated bus and callback, not live WebSockets. A separate test pages through a disposable DynamoDB Local table. Verification inspects `artifacts/ChatApp.zip`, synthesizes both regions with and without optional monitoring, and saves test results in `artifacts/results/`. For a quicker Docker-free loop, see [contributor checks](CONTRIBUTING.md#local-checks).

## Regional routing

```mermaid
flowchart LR
  A[Stockholm clients] <-->|Signed connection and callbacks| NAPI
  F[Frankfurt clients] <-->|Signed connection and callbacks| CAPI
  subgraph North[eu-north-1]
    NAPI[WebSocket API and request handlers] -->|Validate and publish| NB[EventBridge bus]
    NAPI -->|Connect and disconnect| NT[(Connection leases)]
    NB --> ND[Delivery Lambda]
    NT -->|Query regional leases| ND
    ND -->|Other active connections| NAPI
  end
  subgraph Central[eu-central-1]
    CAPI[WebSocket API and request handlers] -->|Validate and publish| CB[EventBridge bus]
    CAPI -->|Connect and disconnect| CT[(Connection leases)]
    CB --> CD[Delivery Lambda]
    CT -->|Query regional leases| CD
    CD -->|Other active connections| CAPI
  end
  NB -->|Stockholm-origin events only| CB
  CB -->|Frankfurt-origin events only| NB
```

An unsigned handshake is rejected before the connection handler. Both regions run this same stack but do not replicate sockets, provide automatic failover, or retain history. Clients must reconnect to the surviving endpoint. Messages may be duplicated, delayed, missed or delivered out of order. See [architecture and operational limits](ARCHITECTURE.md).

## Optional: signed clients on AWS (billable)

Local verification **does not deploy**. See the [deployment and rollback checklist](ARCHITECTURE.md#deployment-and-rollback) before deploying to an explicitly approved disposable AWS account. Both peer buses must be deployed before testing.

Grant the client role `execute-api:Invoke` on `arn:aws:execute-api:REGION:ACCOUNT:API_ID/chat/$connect` for each allowed endpoint. Use temporary credentials from a local AWS profile. From the repository root, install the locked client dependencies:

```sh
python3 -m venv .venv
.venv/bin/python -m pip install -r scripts/requirements.txt
```

Substitute the exported `websocket-api-REGION` URLs. Start **Bob (Frankfurt)** before **Alice (Stockholm)** in separate terminals:

```sh
# Terminal 1: Bob (receives one frame)
AWS_PROFILE=chat-demo .venv/bin/python scripts/client.py wss://BOB_API_ID.execute-api.eu-central-1.amazonaws.com/chat

# Terminal 2: Alice (sends one frame)
AWS_PROFILE=chat-demo .venv/bin/python scripts/client.py wss://ALICE_API_ID.execute-api.eu-north-1.amazonaws.com/chat 'hello Bob'
```

Bob prints `{"data":"hello Bob"}`. Alice gets no acknowledgement. Send nonblank text only; both input and escaped JSON output must fit 32 KiB. Reconnect with a fresh signature after disconnect, ten minutes idle or two hours total. IAM is checked on connection, not per message. Never place credentials in URLs. For both delivery directions and unsigned-handshake checks, use the [isolated AWS smoke test](ARCHITECTURE.md#aws-smoke-test).

[Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Original AWS design](https://aws.amazon.com/blogs/compute/building-serverless-multi-region-websocket-apis/)