#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")"
mkdir -p artifacts/results
export AWS_EC2_METADATA_DISABLED=true
unset AWS_ACCESS_KEY_ID AWS_SECRET_ACCESS_KEY AWS_SESSION_TOKEN AWS_PROFILE AWS_DEFAULT_PROFILE \
    AWS_WEB_IDENTITY_TOKEN_FILE AWS_CONTAINER_CREDENTIALS_RELATIVE_URI AWS_CONTAINER_CREDENTIALS_FULL_URI
export AWS_CONFIG_FILE=/dev/null AWS_SHARED_CREDENTIALS_FILE=/dev/null
dotnet restore ChatApp.slnx --locked-mode -bl:artifacts/restore-{}.binlog
npm ci --prefix cdk --ignore-scripts
dotnet format ChatApp.slnx --verify-no-changes --no-restore
dotnet build ChatApp.slnx --no-restore -c Release -bl:artifacts/build-{}.binlog

publish=$(mktemp -d "$PWD/artifacts/publish.XXXXXX")
cleanup() {
    if [[ -n "${db:-}" ]]; then docker stop -t 1 "$db" >/dev/null; fi
    find "$publish" \( -type f -o -type l \) -delete
    find "$publish" -depth -type d -empty -delete
}
trap cleanup EXIT
dotnet publish src/ChatApp -c Release --no-restore -r linux-x64 --self-contained false \
    -o "$publish" -bl:artifacts/publish-{}.binlog
rm -f artifacts/ChatApp.zip
(cd "$publish" && zip -qr ../ChatApp.zip .)
# The pinned CLI ignores --all for synth; explicitly select both stacks instead.
(cd cdk && ./node_modules/.bin/cdk synth ChatAppStack-eu-north-1 ChatAppStack-eu-central-1 --no-lookups --no-notices)
(cd cdk && ./node_modules/.bin/cdk synth ChatAppStack-eu-north-1 ChatAppStack-eu-central-1 \
    --no-lookups --no-notices --output ../artifacts/cdk-observed -c alarmTopicName=ChatAppDemoAlarms)

db=$(docker run --rm -d -p 127.0.0.1::8000 \
    amazon/dynamodb-local@sha256:6ada631ec7aa5fc83446855eb17233e3dad184fec47477e8140c6c569cfe0c86 \
    -jar DynamoDBLocal.jar -inMemory -sharedDb)
export DYNAMODB_LOCAL_URL="http://$(docker port "$db" 8000/tcp)"
curl -s --retry 15 --retry-delay 1 --retry-all-errors --max-time 3 "$DYNAMODB_LOCAL_URL" -o /dev/null || {
    docker logs "$db" >&2
    exit 1
}
dotnet test ChatApp.slnx --no-build -c Release --logger trx --logger 'console;verbosity=detailed' \
    --results-directory "$PWD/artifacts/results" -bl:artifacts/test-{}.binlog
node --test scripts/*.test.mjs
python3 -m venv "$publish/client-venv"
"$publish/client-venv/bin/python" -m pip install --only-binary=:all: -r scripts/requirements.txt
"$publish/client-venv/bin/python" -B -m unittest discover -s scripts -p '*_test.py'
docker run --rm -v "$PWD:/repo:ro" -w /repo \
    rhysd/actionlint@sha256:b1934ee5f1c509618f2508e6eb47ee0d3520686341fec936f3b79331f9315667 .github/workflows/*.yml
node scripts/check-links.mjs
