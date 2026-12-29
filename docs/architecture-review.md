# Chat app architecture review and modernization plan

Baseline: `6c25d10` on `main`, 2026-12-29. This is a design and implementation backlog, not a record of deployed changes. No step requires AWS credentials, bootstrap, deployment, or live AWS tests.

**Decision:** keep the four Lambda handlers, C# CDK v2, regional connection tables and EventBridge. Target .NET 10 LTS for both projects and the managed `dotnet10` Lambda runtime. Preserve the example's two-region behavior. Fix delivery and privacy before adding features. Do not introduce a database for message history, a new service per abstraction, or a deployment pipeline.

Adopt the [movie API's](https://github.com/markuslindberg/aws-serverless-movie-api-example) central package management, locked builds, local integration tests, pinned Actions and documentation structure. Use CDK assertions instead of SAM validation. Do not copy its promotion workflows, AWS roles or bootstrap templates.

## What needs attention

| Priority | Evidence in this checkout | Consequence and acceptance criterion |
|---|---|---|
| P0 | Both projects target `net6.0`. `cdk/ChatAppStack.cs` also hardcodes `DOTNET_6` and a ZIP under `bin/Release/net6.0`. The editor publish task does not create that ZIP. | A framework-only change leaves packaging broken. A clean checkout must build one Linux Lambda ZIP and synthesize both stacks from it. |
| P0 | `WebSocketRequestFunction` logs success and returns 200 after `PutEventsAsync` without checking individual results. `CloudWatchEventFunctionBase.InvokeWrapper` catches and suppresses failures. | A rejected publish can appear successful and a failed invocation can bypass Lambda retries. Simulate both; neither may be reported as successful. |
| P0 | Both function base classes serialize complete inputs to logs; the publisher logs the event again. `ChatAppStack` grants full table access to three handlers, including the publisher, which never uses it. | Logs should contain operational metadata only. Assert the absence of message text, headers and credentials on success and failure. Assert exact per-role permissions in synthesized templates. |
| P0 before public use | The WebSocket connect route has no authorizer. Every connection joins `DEFAULT`; the request body goes directly to EventBridge. | Define who may join and what may be sent. Keep one room, reject unauthorized connections and invalid frames, and document the client changes. |
| P1 | `WebSocketResponseFunction.GetConnections` reads one page, ignores expiry and uses the constant room. Posts are sequential, with no per-recipient error handling and a five-second Lambda timeout. | A stale recipient or another page must not prevent delivery to healthy recipients. Test pagination, stale entries, throttling, deadlines and partial failure. |
| P1 | `WebSocketConnectFunction` sets a one-hour TTL. DynamoDB expiry is asynchronous and the connection can outlive that lease. `cdk/Program.cs` creates two stacks; the same event rule delivers locally and targets the peer. | Align the lease with the intended session lifetime. Make forwarding origin-specific and verify the two regional templates independently. |
| P1 | No tracked tests, solution, lockfiles or GitHub workflows. README has a diagram but no runnable instructions. `SECURITY.md` requests a private conversation without a reporting link. | One documented local verification command, equivalent CI, an explicit support policy and a working private reporting route. |

## Implementation sequence

### 1. Establish the build and freeze the wire contract

Add a root solution, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, test projects and per-project NuGet lockfiles. Capture representative API Gateway and EventBridge JSON fixtures before changing serializers. Exercise the public Lambda entry points, not just helper methods. Preserve `$connect`, `$disconnect`, `$default`, stage `chat`, text input, the `{"data":"..."}` output, no sender echo and existing event source/detail type. Treat authorization as an explicit subsequent client change.

Update both projects, editor tasks, Lambda runtime, publish RID and asset path together. Use a single script to publish `linux-x64`, zip the **contents** of the publish directory into `artifacts/ChatApp.zip`, and run the locally locked CDK CLI with `synth --all --no-lookups` from `cdk/`. Verify all four handler names, assembly, runtime config and dependencies inside the ZIP. Fail on missing assets. Compare logical IDs, table keys, stage and exports against the old stack before accepting any replacements. Do not use `cdk diff` against an AWS account.

**Dependency inventory.** Stable registry versions observed during review, not a tested compatibility matrix. Re-resolve before implementation, check advisories and release notes, then lock the newest compatible stable set. Record any exception, reason and revisit date. Do not select previews or force incompatible major versions.

| Component | Current | Proposed |
|---|---|---|
| SDK / framework | unpinned / .NET 6 | SDK 10.0.405, latest patch roll-forward / .NET 10 LTS |
| `Amazon.CDK.Lib` / `Constructs` | 2.91.0 / 10.2.69 | 2.280.0 / 10.8.1 |
| API Gateway v2 and integrations alpha packages | both 2.91.0-alpha.0 | Remove both; use stable namespaces in CDK Lib. |
| `aws-cdk` CLI | unpinned | 2.1152.0 as a local npm dev dependency; lock with `package-lock.json`, use supported Node LTS. CLI and library version numbers differ. |
| Lambda APIGatewayEvents / CloudWatchEvents / Core / Serialization.SystemTextJson | 2.6.0 / 4.3.0 / 2.1.0 / 2.3.1 | 3.0.1 / 5.1.0 / 3.4.0 / 3.0.1 |
| AWSSDK.ApiGatewayManagementApi / DynamoDBv2 / EventBridge | 3.7.200.16 / 3.7.200.17 / 3.7.200.16 | 4.1.100.1 each; handle nullable results and collections explicitly. |
| AWSXRayRecorder.Core / Handlers.AwsSdk / Handlers.System.Net | 2.14.0 / 2.12.0 / 2.11.0 | Remove legacy instrumentation; preserve correlation with `Activity` and structured logs. Evaluate OpenTelemetry separately; do not silently drop trace coverage. |
| Microsoft.Extensions.DependencyInjection | 7.0.0 | 11.0.1 if compatible; simplify `Startup` and remove unused configuration rather than relying on transitive references. |
| Serilog / Formatting.Compact / Sinks.Console | 3.0.1 / 1.1.0 / 4.1.0 | 4.4.2 / 3.1.0 / 6.1.2 |
| SecurityCodeScan.VS2019 / SonarAnalyzer.CSharp / StyleCop.Analyzers | 5.6.7 / 9.7.0.75501 / 1.1.118 | Replace VS2019 package with SDK analyzers and CodeQL; 10.38.0.16364 / 1.3.180 for remaining private analyzers. |

### 2. Correct the delivery path and reduce permissions

Keep one application assembly. Move AWS calls behind narrow connection-store, event-publisher and WebSocket-sender interfaces. Inject reusable clients and `TimeProvider`; validate settings once per handler. Replace `Table.LoadTable` with explicit key-based SDK operations so IAM does not require table discovery.

```mermaid
flowchart LR
  C[Authenticated client] --> G[Regional WebSocket API]
  G --> L[Connect / disconnect]
  L --> T[(Regional connections)]
  G --> P[Validate and publish]
  P --> B[Regional event bus]
  B --> D[Local delivery]
  T --> D
  D --> G
  B -->|Only locally originated events| R[Peer event bus]
  R --> F[Peer delivery]
```

1. Validate text and serialized UTF-8 output size before publishing; reject empty, binary and oversized input. Check the failed count and entry result, retry only transient failures within the deadline, and propagate failure. Do not promise a client-visible acknowledgement from a Lambda status code: WebSocket route responses require explicit configuration.
2. Add a stable message ID and origin region to the event, with a transition reader for old events. Separate local delivery from peer forwarding. Filter forwarding by local event region, source and detail type; allow local delivery for both origins. Exclude the sender only in its originating region. Assert exactly one peer target per source region and no forwarding of replicated events.
3. Iterate `LastEvaluatedKey` until exhausted, skip expired connections, and post with bounded concurrency and cancellation. Delete stale connections on HTTP 410 and continue. Finish healthy sends before surfacing transient failures. Distinguish EventBridge target delivery failures from Lambda asynchronous execution failures; plan bounded retries and separate failure destinations with restricted access and retention. Document possible duplicates and out-of-order delivery, not exactly-once semantics.
4. Limit connect to `PutItem`, disconnect to `DeleteItem`, publisher to `events:PutEvents` on its bus, delivery to `Query` and stale `DeleteItem` plus `ManageConnections` on the stage's `POST/@connections/*` path. Scope peer forwarding to its destination bus. Keep logging and tracing permissions separate.

**Exit gate:** deterministic tests for failed entries, thrown delivery errors, multiple pages, sender exclusion, expiry, stale recipients and retry behavior. Use disposable DynamoDB Local for real key and pagination behavior; fake the bus and callback endpoint. Measure a documented room-size fixture against the timeout before choosing concurrency. Keep the single partition for this example; document its capacity limit.

### 3. Make the security boundary explicit

Use IAM authorization on `$connect` for the default signed CLI example and document reconnect/expiry. If browser support is required, record a separate decision on a short-lived ticket authorizer; never put long-lived credentials in URLs. Do not allow client-supplied room or sender identity. Configure stage throttling, bounded log retention and metadata-only logs. Record correlation IDs, durations, failed publish counts, stale recipients and delivery failures. Test redaction including exception paths. Document the disposable table's `DESTROY` policy and require an explicit retention decision before non-demo use.

### 4. Add CI and dependency maintenance without deployment

Introduce the basic build job with step 1; expand it with each change. Use pinned action commit SHAs, `permissions: {}` by default, read-only checkout without persisted credentials, job timeouts and no AWS secrets, OIDC, deployment jobs or privileged PR code execution.

| Trigger | Required work |
|---|---|
| PR to `main` and push to `main` | Locked restore, `npm ci`, format verification, Release build, tests, ZIP inspection, both offline synths, CDK policy assertions, actionlint and documentation links. Publish test results. |
| PR | Dependency review for introduced advisories and CodeQL for C# and Actions. Give only scanning jobs the permissions needed to upload results. |
| Push and weekly schedule | CodeQL, transitive NuGet audit and npm audit including development dependencies. Fail on high/critical advisories and unavailable audit feeds; surface lower severities for triage. |

Configure `.github/dependabot.yml` weekly for root NuGet solution, `npm` in `/cdk` and `github-actions` at `/`. Group routine compatible updates by ecosystem; keep major upgrades and security fixes separate. In GitHub settings verify the dependency graph, Dependabot alerts and **security updates** (distinct from scheduled version PRs), secret scanning, push protection and private vulnerability reporting. Confirm the first generated PR refreshes the relevant locks.

**Preserve maintainer pushes.** At review time GitHub reported `main` unprotected and auto-merge disabled. The integration returned HTTP 403 for alerts and automated security fixes; their state is unknown. Do not rely on native auto-merge on an unprotected branch.

1. Start with automated PRs and manual merges. Create a `main` ruleset requiring PRs and named checks with zero approvals and an always-bypass actor limited to the sole maintainer's admin role. Confirm no other admins or automation inherit bypass. Verify that the maintainer can push directly and a bot cannot bypass checks. If that distinction is unavailable, leave direct pushes alone and keep merges manual.
2. Only after verifying those gates, enable repository auto-merge. Use a trusted default-branch workflow with no PR checkout or execution. Verify the GitHub Dependabot identity, same-repo head, base `main`, current head SHA, approved dependency-only paths and security advisory metadata from GitHub. Require a single patch-level NuGet or npm security fix, not a title or label match. Exclude workflow edits, mixed updates, majors and ambiguous metadata. Require current checks and re-evaluate on every new head; fail closed on missing evidence or permissions.
3. Test policy decisions with fixtures for a valid fix, routine bump, spoofed author, changed head, failed check and mixed file change. Keep the merge job disabled until a real Dependabot PR proves the gates work. Disable it first if rollback is needed; scanning and PR creation remain enabled.

### 5. Publish documentation and handoff

Rewrite `README.md` around prerequisites, one local command, a two-client example, expected output, the regional diagram and limitations. Separate local simulation from any optional, billable deployment instructions. Add `ARCHITECTURE.md` with sequence diagrams, table keys, event schema, retry boundaries and operational signals. Keep short decisions for CDK, authorization and delivery guarantees. Update `CONTRIBUTING.md` with checks and `SECURITY.md` with a verified private report link and supported versions. Keep one authoritative diagram source.

**Done when:** a fresh checkout with no AWS credentials can reproduce the documented example using local fixtures, pass all checks and synthesize both regions; the dependency inventory has no unexplained stale pins; the maintainer push path and bot restrictions have been demonstrated. Live cross-region behavior remains unverified without a separately authorized deployment.
