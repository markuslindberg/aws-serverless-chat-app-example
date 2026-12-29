# Two-region WebSocket chat

Four .NET 10 Lambda handlers serve one shared room in `eu-north-1` and `eu-central-1`. Each region stores only its own connections. EventBridge carries messages between them. There is no message history.

## Try it locally

Use Bash, .NET SDK 10.0.403 or a later 10.0.4xx patch, Node.js 24 LTS with npm, Docker with Linux containers, curl 7.71+ and zip. Registry access is needed; AWS credentials, bootstrap and deployment are not.

```sh
./verify.sh
```

The two-client fixture connects Bob and Alice, sends `hello Bob` from Alice, and checks that only Bob receives:

```text
alice -> bob: {"data":"hello Bob"}
```

This invokes the real handlers with a simulated bus and callback, not live WebSockets. A separate test pages through a disposable DynamoDB Local table. The script also builds and inspects `artifacts/ChatApp.zip`, writes both templates to `cdk/cdk.out/`, and saves test results in `artifacts/results/`.

## Regional routing

```mermaid
flowchart LR
  C[CLI client] -->|Signed connect| G[Regional WebSocket API]
  G -->|IAM denied| X[Reject handshake]
  G -->|Authorized connect or disconnect| L[Connection handlers]
  L --> T[(Regional connections)]
  G -->|Text| P[Validate and publish]
  P --> B[Regional event bus]
  B --> D[Local delivery]
  T --> D
  D -->|Other active clients| G
  B -->|Only locally originated events| R[Peer event bus]
  R --> F[Peer delivery]
```

Both regions run this same stack. Messages may be duplicated, delayed, missed or delivered out of order. Lambda status codes are not chat acknowledgements. See [architecture and operational limits](ARCHITECTURE.md).

## Optional: signed clients on AWS (billable)

Local verification **does not deploy**. For a separately authorized demo use an isolated, CDK-bootstrapped account in both regions. Review both templates, IAM, quotas, failure destinations and the table's **DESTROY** policy before deploying. From `cdk/` after verification, the optional deployment command is `./node_modules/.bin/cdk deploy ChatAppStack-eu-north-1 ChatAppStack-eu-central-1`. Both peer buses must exist before testing. For cleanup, `./node_modules/.bin/cdk destroy --all` deletes the demo stacks and connection data.

Unsigned clients no longer work. Grant the client role `execute-api:Invoke` on `arn:aws:execute-api:REGION:ACCOUNT:API_ID/chat/$connect` for each allowed endpoint. Use temporary credentials from a local AWS profile. In a Python virtual environment with `botocore` and `websockets` 15+, substitute the exported `websocket-api-REGION` URLs, then run Bob first and Alice second in separate terminals:

```sh
python scripts/client.py wss://BOB_API_ID.execute-api.eu-central-1.amazonaws.com/chat
python scripts/client.py wss://ALICE_API_ID.execute-api.eu-north-1.amazonaws.com/chat 'hello Bob'
```

Bob prints `{"data":"hello Bob"}`. The one-shot sender does not wait for an acknowledgement. Send nonblank text only; both input and escaped JSON output must fit 32 KiB. Reconnect with a fresh signature after disconnect, ten minutes idle or two hours total. IAM is checked on connection, not per message. Never place credentials in URLs. Browser authorization would require a separate short-lived ticket design.

[Contributing](CONTRIBUTING.md) · [Security](SECURITY.md) · [Original AWS design](https://aws.amazon.com/blogs/compute/building-serverless-multi-region-websocket-apis/)