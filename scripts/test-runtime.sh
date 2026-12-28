#!/usr/bin/env sh
# CI selects one suite per isolated BuildKit stage. Local runs default to both.
set -eu
suite=${1:-all}
case "$suite" in all|runtime|sse) ;; *) echo "Unknown suite: $suite" >&2; exit 2 ;; esac
results=/tmp/sse-results
mkdir -p "$results"
# BuildKit can inject its own Unix socket. The test host only accepts HTTP(S) collectors.
unset OTEL_EXPORTER_OTLP_ENDPOINT OTEL_EXPORTER_OTLP_TRACES_ENDPOINT \
    OTEL_EXPORTER_OTLP_LOGS_ENDPOINT OTEL_EXPORTER_OTLP_METRICS_ENDPOINT
export OPENAGENT_TEST_OPENCODE=/usr/local/bin/opencode
export OPENAGENT_TEST_PI_ACP=/opt/pi/node_modules/.bin/openma-pi-acp
test -x "$OPENAGENT_TEST_PI_ACP" || { echo "Missing Pi ACP adapter: $OPENAGENT_TEST_PI_ACP" >&2; exit 1; }
status=0
if [ "$suite" != sse ]; then
    # 真实 OpenCode 测试在同一进程内按集合串行；拆成 KeepAlive 与其余两片并行执行，各自写 TRX。
    pids=""
    dotnet test Backend/tests/OpenAgent.Runtime.Tests --configuration "${CONFIGURATION:-Debug}" --no-build --no-restore --nologo \
        --filter "FullyQualifiedName~OpenCodeKeepAliveTests" \
        --logger "trx;LogFileName=runtime.trx" --results-directory "$results" &
    pids="$pids $!"
    dotnet test Backend/tests/OpenAgent.Runtime.Tests --configuration "${CONFIGURATION:-Debug}" --no-build --no-restore --nologo \
        --filter "FullyQualifiedName!~OpenCodeKeepAliveTests" \
        --logger "trx;LogFileName=runtime-2.trx" --results-directory "$results" &
    pids="$pids $!"
    for pid in $pids; do
        wait "$pid" || status=$?
    done
fi
if [ "$suite" != runtime ]; then
    # 全部 SSE 场景按方法名并行分片；OPENAGENT_SCENARIO_SHARDS=1 可回到单进程串行。
    OPENAGENT_TEST_PYTHON=python3 \
        sh scripts/test-scenarios.sh all --no-build --require --results "$results" \
            --shards "${OPENAGENT_SCENARIO_SHARDS:-5}" || status=$?
fi
exit "$status"
