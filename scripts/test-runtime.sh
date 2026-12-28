#!/usr/bin/env sh
# CI selects one suite per isolated BuildKit stage. Local runs default to both.
set -eu
suite=${1:-all}
case "$suite" in all|runtime|runtime-keepalive|runtime-rest|sse|sse-model|sse-rest) ;; *) echo "Unknown suite: $suite" >&2; exit 2 ;; esac
results=/tmp/sse-results
mkdir -p "$results"
# BuildKit can inject its own Unix socket. The test host only accepts HTTP(S) collectors.
unset OTEL_EXPORTER_OTLP_ENDPOINT OTEL_EXPORTER_OTLP_TRACES_ENDPOINT \
    OTEL_EXPORTER_OTLP_LOGS_ENDPOINT OTEL_EXPORTER_OTLP_METRICS_ENDPOINT
export OPENAGENT_TEST_OPENCODE=/usr/local/bin/opencode
export OPENAGENT_TEST_PI_ACP=/opt/pi/node_modules/.bin/openma-pi-acp
test -x "$OPENAGENT_TEST_PI_ACP" || { echo "Missing Pi ACP adapter: $OPENAGENT_TEST_PI_ACP" >&2; exit 1; }
status=0
if [ "$suite" = all ] || [ "$suite" = runtime ]; then
    dotnet test Backend/tests/OpenAgent.Runtime.Tests --configuration "${CONFIGURATION:-Debug}" --no-build --no-restore --nologo \
        --logger "trx;LogFileName=runtime.trx" --results-directory "$results" || status=$?
fi
# Split across processes to avoid RealOpenCodeCollection's in-process serialization.
if [ "$suite" = runtime-keepalive ]; then
    dotnet test Backend/tests/OpenAgent.Runtime.Tests --configuration "${CONFIGURATION:-Debug}" --no-build --no-restore --nologo \
        --filter "FullyQualifiedName~OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests" \
        --logger "trx;LogFileName=runtime-keepalive.trx" --results-directory "$results" || status=$?
fi
if [ "$suite" = runtime-rest ]; then
    dotnet test Backend/tests/OpenAgent.Runtime.Tests --configuration "${CONFIGURATION:-Debug}" --no-build --no-restore --nologo \
        --filter "FullyQualifiedName!~OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests" \
        --logger "trx;LogFileName=runtime-rest.trx" --results-directory "$results" || status=$?
fi
if [ "$suite" = all ] || [ "$suite" = sse ]; then
    # 全部 SSE 场景按方法名并行分片；OPENAGENT_SCENARIO_SHARDS=1 可回到单进程串行。
    OPENAGENT_TEST_PYTHON=python3 \
        sh scripts/test-scenarios.sh all --no-build --require --results "$results" \
            --shards "${OPENAGENT_SCENARIO_SHARDS:-4}" || status=$?
fi
if [ "$suite" = sse-model ]; then
    OPENAGENT_TEST_PYTHON=python3 \
        sh scripts/test-scenarios.sh model --no-build --require --results "$results" || status=$?
fi
if [ "$suite" = sse-rest ]; then
    OPENAGENT_REQUIRE_SCENARIOS=1 \
        dotnet test Backend/tests/OpenAgent.Engine.Tests --configuration "${CONFIGURATION:-Debug}" --no-build --no-restore --nologo \
            --filter "FullyQualifiedName~OpenCodeSseTests&TestCategory!=model" \
            --logger "trx;LogFileName=opencode-sse-rest.trx" --results-directory "$results" \
            --logger "console;verbosity=normal" || status=$?
fi
exit "$status"
