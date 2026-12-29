# Contributing to Chat App

## Local checks

Run the handler tests without Docker, deployment artifacts, or AWS credentials:

```sh
dotnet test tests/ChatApp.Tests -c Release -p:RestoreLockedMode=true --filter 'Scope!=Integration'
```

Follow the [local setup](README.md#try-it-locally) and run `./verify.sh` before opening a PR to `main`. This runs locked restores, format verification, Release build, packaging, offline synth (with and without monitoring), .NET tests, merge-policy and link fixtures, credential-free client tests, actionlint and local Markdown link and heading checks. Use `dotnet format ChatApp.slnx --no-restore` for formatting. Do not upload binlogs: they can include environment data.

Edit NuGet versions in `Directory.Packages.props` and refresh locks with `dotnet restore ChatApp.slnx --force-evaluate`. For CDK CLI updates, use `npm install --prefix cdk --save-dev --save-exact aws-cdk@VERSION`. For Python client updates, edit `scripts/requirements.in` and run `uv pip compile --python-version 3.12 --no-header scripts/requirements.in -o scripts/requirements.txt`. Commit affected locks alongside manifests. Dependabot groups compatible NuGet, npm and Actions version bumps and checks the client dependencies separately. CI runs dependency review on PRs, CodeQL for C# and Actions, and push/weekly NuGet and npm transitive audits. Investigate feed failures and lower-severity findings; high and critical advisories block audits.

The [historical review](https://github.com/markuslindberg/aws-serverless-chat-app-example/blob/dd32a5286eb1e1cce3d2269ed774010335cadf78/docs/architecture-review.md) records the modernization baseline. The SDK floor is 10.0.403, rolling to the latest 10.0.4xx patch. Legacy tracing differences are documented under [monitoring](ARCHITECTURE.md#failure-handling-and-monitoring).

## Manual merge gate

Keep merges manual. `scripts/merge-policy.mjs` is a fixture-tested decision model, not a merge workflow. Once the workflows are on `main`, check the first new Dependabot diff for updated locks. Before enabling enforcement, verify only the sole maintainer has admin bypass, including any automation. If this cannot be established, preserve direct pushes and leave auto-merge off.

For a verified exclusive bypass, require PRs on `main` with zero approvals, always-bypass only for the maintainer admin role, and successful `Verify`, `Dependency review`, `CodeQL (csharp)`, `CodeQL (actions)` and `Publish CodeQL` checks. Demonstrate maintainer pushes and bot restrictions separately. Only then consider repository auto-merge. A future trusted default-branch job must never execute PR code; collect authenticated GitHub advisory, identity, diff and current-head check evidence again on every revision. Require a real single security patch PR to prove the gates before activating any merge job. Disable that job first on rollback, leaving scanning and dependency PRs enabled.