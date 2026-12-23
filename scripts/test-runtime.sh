#!/usr/bin/env sh
# The CI container and the local Docker build target run the same checks.
set -eu
results=/tmp/sse-results
mkdir -p "$results"
export OPENAGENT_TEST_OPENCODE=/usr/local/bin/opencode
export OPENAGENT_TEST_PI_ACP=/opt/pi/node_modules/.bin/openma-pi-acp
test -x "$OPENAGENT_TEST_PI_ACP" || { echo "Missing Pi ACP adapter: $OPENAGENT_TEST_PI_ACP" >&2; exit 1; }
status=0
dotnet test Backend/tests/OpenAgent.Runtime.Tests --configuration "${CONFIGURATION:-Debug}" --no-build --no-restore --nologo \
    --logger "trx;LogFileName=runtime.trx" --results-directory "$results" || status=$?

# Keep the SSE report available even when the first suite fails.
OPENAGENT_TEST_PYTHON=python3 \
    sh scripts/test-scenarios.sh all --no-build --require --results "$results" || status=$?
exit "$status"
