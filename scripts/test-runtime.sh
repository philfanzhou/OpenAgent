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
# Runtime.Tests 的真实运行时用例同属禁用并行化的 RealOpenCode 集合，单进程内按集合串行执行；
# 按方法与测试类拆成五个耗时接近的独立进程并行运行。前四片显式列出选择器，第五片用排除式过滤兜底，
# 确保所有已有与新增用例恰好落入一个分片；任一分片失败、缺失或报告为空都会使门禁失败。
runtime_shard_selectors() {
    case "$1" in
        1) printf '%s\n' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.UnusableNativeSession_ReplaysPlatformHistory' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.FullPool_EvictsLeastRecentlyUsedConversationAndReclaimsWorkspace' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.IdleKeptProcess_IsSweptAfterKeepAliveWindow' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.CommittedFollowUp_ResumesNativeHistoryAndUsesCurrentToolClosure' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.FailedPlatformCommit_DiscardsNativeSessionAndProcess' \
            'OpenAgent.Runtime.Tests.OpenCodeSessionStateLifecycleTests.' \
            'OpenAgent.Runtime.Tests.OpenCodeCgroupLinuxTests.' ;;
        2) printf '%s\n' \
            'OpenAgent.Runtime.Tests.OpenCodeTests.' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.CommittedSession_AfterEngineAndProcessRestart_RestoresNativeHistory' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.ChangedPlatformCheckpoint_RebuildsNativeContextWithoutOldConversation' \
            'OpenAgent.Runtime.Tests.RuntimeBoundaryTests.' \
            'OpenAgent.Runtime.Tests.OpenCodeTurnGateTests.' \
            'OpenAgent.Runtime.Tests.OpenCodeCompactionExportTests.' ;;
        3) printf '%s\n' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.KeptAliveProcess_DoesNotRunBackgroundConfigDependencyInstall' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.ChangedSkillContent_RebuildsWorkspaceAndKeepsOriginalCopyIndependent' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.DifferentConversationOwner_DoesNotShareKeptProcess' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.FailedTurn_IsNotKeptForReuse' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.FollowUpTurn_ReusesKeptProcessAcrossIdleWindow' \
            'OpenAgent.Runtime.Tests.PiRuntimeTests.' \
            'OpenAgent.Runtime.Tests.OpenCodeNativeSummaryTests.' ;;
        4) printf '%s\n' \
            'OpenAgent.Runtime.Tests.OpenCodeIsolationTests.' \
            'OpenAgent.Runtime.Tests.OpenCodeAdmissionTests.' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.AutoCompaction_AfterColdRestart_RetainsNativeCompressedContext' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.RunAsync_NativeCheckpointWriteFailsAfterCommit_DiscardsSessionAndReplaysHistory' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.KeepAliveDisabled_DestroysProcessEachTurn' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.SessionLimit_RetiresProcessInsteadOfReusing' \
            'OpenAgent.Runtime.Tests.OpenCodeKeepAliveTests.FollowUpTurn_RotatesToolsThroughReusedProcess' ;;
    esac
}

runtime_filter() {
    filter=""
    if [ "$1" -eq 5 ]; then
        for shard in 1 2 3 4; do
            for selector in $(runtime_shard_selectors "$shard"); do
                if [ -z "$filter" ]; then
                    filter="FullyQualifiedName!~$selector"
                else
                    filter="$filter&FullyQualifiedName!~$selector"
                fi
            done
        done
    else
        for selector in $(runtime_shard_selectors "$1"); do
            if [ -z "$filter" ]; then
                filter="FullyQualifiedName~$selector"
            else
                filter="$filter|FullyQualifiedName~$selector"
            fi
        done
    fi
    echo "$filter"
}

status=0
if [ "$suite" != sse ]; then
    pids=""
    shard=1
    while [ "$shard" -le 5 ]; do
        name=runtime
        if [ "$shard" -gt 1 ]; then
            name="runtime-$shard"
        fi
        filter=$(runtime_filter "$shard")
        dotnet test Backend/tests/OpenAgent.Runtime.Tests --configuration "${CONFIGURATION:-Debug}" --no-build --no-restore --nologo \
            --filter "$filter" \
            --logger "trx;LogFileName=$name.trx" --results-directory "$results" &
        pids="$pids $!"
        shard=$((shard + 1))
    done
    for pid in $pids; do
        wait "$pid" || status=$?
    done
    for name in runtime runtime-2 runtime-3 runtime-4 runtime-5; do
        if [ ! -s "$results/$name.trx" ] || ! grep -q 'UnitTestResult' "$results/$name.trx"; then
            echo "Missing or empty Runtime.Tests shard report: $name.trx" >&2
            status=1
        fi
    done
fi
if [ "$suite" != runtime ]; then
    # 全部 SSE 场景按方法名并行分片；OPENAGENT_SCENARIO_SHARDS=1 可回到单进程串行。
    OPENAGENT_TEST_PYTHON=python3 \
        sh scripts/test-scenarios.sh all --no-build --require --results "$results" \
            --shards "${OPENAGENT_SCENARIO_SHARDS:-7}" || status=$?
fi
exit "$status"
