#!/usr/bin/env sh
# sh scripts/test-scenarios.sh [目标] [--no-build] [--require] [--results DIR] [--shards N]
# 运行条件与覆盖矩阵见 docs/operations/scenario-regression.md。
set -eu

ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
ENGINE_TESTS="$ROOT/Backend/tests/OpenAgent.Engine.Tests/OpenAgent.Engine.Tests.csproj"
TARGET=all
case "${1:-}" in
  ""|--*) ;;
  *) TARGET="$1"; shift ;;
esac

BUILD=1
REQUIRE="${OPENAGENT_REQUIRE_SCENARIOS:-0}"
RESULTS="$ROOT/Backend/tests/OpenAgent.Engine.Tests/bin/scenario-results"
CONFIGURATION="${CONFIGURATION:-Debug}"
SHARDS=1
while [ $# -gt 0 ]; do
    case "$1" in
        --no-build) BUILD=0 ;;
        --require) REQUIRE=1 ;;
        --results)
            case "${2:-}" in ""|--*) echo "--results requires a directory" >&2; exit 2 ;; esac
            RESULTS="$2"; shift ;;
        --shards)
            case "${2:-}" in ""|--*) echo "--shards requires a number" >&2; exit 2 ;; esac
            SHARDS="$2"; shift ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
    shift
done
case "$SHARDS" in
    [1-7]) ;;
    *) echo "--shards 必须是 1..7: $SHARDS" >&2; exit 2 ;;
esac
if [ "$SHARDS" -gt 1 ] && [ "$TARGET" != all ]; then
    echo "--shards 仅支持 all 目标: $TARGET" >&2; exit 2
fi

# 场景只使用本地脚本模型。
unset OPENAGENT_RUN_LIVE_MODEL OPENAGENT_TEST_GLM_KEY
STRICT=""
if [ "$REQUIRE" = 1 ]; then
    STRICT=--require
    export OPENAGENT_REQUIRE_SCENARIOS=1
fi
SUMMARY="$ROOT/scripts/scenario-summary.py"
status=0

build() {
    if [ "$BUILD" = 1 ]; then
        dotnet build "$1" --configuration "$CONFIGURATION" --nologo -v q
    fi
}

# 全量 SSE 场景分片过滤：按方法名划分，各分片独立 dotnet test 进程并行执行；
# 429/500 退避重试与 45 秒轮次超时等待较久的场景各自独占一片（等待期间几乎不占 CPU），其余按业务域
# 分成耗时接近的四片（与 4 核并行度一致，避免过多进程互相争用）。覆盖完整性由 scenario-summary.py --require
# 按覆盖矩阵核对，遗漏场景或失败都会使门禁失败。
shard_filter() {
    case "$1" in
        1) echo "FullyQualifiedName~OpenCodeSseTests.Scenario_Model_ProviderRateLimitIsClassifiedWithoutLeakingRemoteBodies" ;;
        2) echo "FullyQualifiedName~OpenCodeSseTests.Scenario_Model_ProviderServerErrorIsClassifiedWithoutLeakingRemoteBodies" ;;
        3) echo "FullyQualifiedName~OpenCodeSseTests.Scenario_Model_TurnTimeoutStopsTheRunAndRuntimeRecovers" ;;
        4) echo "FullyQualifiedName~OpenCodeSseTests.HttpSse_|FullyQualifiedName~OpenCodeSseTests.Scenario_Model_ProviderAuthFailureIsClassified|(FullyQualifiedName~OpenCodeSseTests.Scenario_Model_&FullyQualifiedName!~OpenCodeSseTests.Scenario_Model_Provider&FullyQualifiedName!~OpenCodeSseTests.Scenario_Model_TurnTimeout)|FullyQualifiedName~OpenCodeSseTests.Scenario_File_|FullyQualifiedName~OpenCodeSseTests.Scenario_Combined_DependencyFailureProducesNoReportAndTheNextTurnRecovers|FullyQualifiedName~OpenCodeSseTests.Scenario_Permission_TenantHeaderConflictingWithTokenIsRejected" ;;
        5) echo "(FullyQualifiedName~OpenCodeSseTests.Scenario_Permission_&FullyQualifiedName!~OpenCodeSseTests.Scenario_Permission_TenantHeaderConflictingWithTokenIsRejected)|FullyQualifiedName~OpenCodeSseTests.Scenario_Mcp_|FullyQualifiedName~OpenCodeSseTests.Scenario_Rag_DisabledAgentDoesNotExposeTheKnowledgeBaseTool" ;;
        6) echo "(FullyQualifiedName~OpenCodeSseTests.Scenario_Rag_&FullyQualifiedName!~OpenCodeSseTests.Scenario_Rag_DisabledAgentDoesNotExposeTheKnowledgeBaseTool)|FullyQualifiedName~OpenCodeSseTests.Scenario_Conversation_" ;;
        7) echo "FullyQualifiedName~OpenCodeSseTests.Scenario_Skill_|(FullyQualifiedName~OpenCodeSseTests.Scenario_Combined_&FullyQualifiedName!~OpenCodeSseTests.Scenario_Combined_DependencyFailureProducesNoReportAndTheNextTurnRecovers)" ;;
    esac
}

case "$TARGET" in
    manifest)
        python3 "$SUMMARY" --layer unit --check-doc "$ROOT/docs/operations/scenario-regression.md"
        ;;
    unit)
        unset OPENAGENT_REQUIRE_SCENARIOS OPENAGENT_TEST_OPENCODE OPENAGENT_TEST_PI_ACP
        mkdir -p "$RESULTS/unit"
        RESULTS=$(CDPATH= cd -- "$RESULTS" && pwd)
        rm -f "$RESULTS/unit/summary.md"
        build "$ROOT/Backend/OpenAgent.sln"
        # 各测试项目互不共享状态（随机端口与 GUID 临时目录），并行启动独立 dotnet test 进程并各自写 TRX。
        pids=""
        for project in "$ROOT"/Backend/tests/*/*.csproj; do
            name=$(basename "$project" .csproj)
            rm -f "$RESULTS/unit/$name.trx"
            dotnet test "$project" --no-build --configuration "$CONFIGURATION" --nologo \
                --logger "trx;LogFileName=$name.trx" --results-directory "$RESULTS/unit" &
            pids="$pids $!"
        done
        for pid in $pids; do
            wait "$pid" || status=$?
        done
        set --
        for project in "$ROOT"/Backend/tests/*/*.csproj; do
            name=$(basename "$project" .csproj)
            set -- "$@" "$RESULTS/unit/$name.trx"
        done
        python3 "$SUMMARY" --layer unit $STRICT --markdown "$RESULTS/unit/summary.md" "$@"
        ;;
    all|permission|model|skill|mcp|rag|file|session|combined)
        mkdir -p "$RESULTS"
        RESULTS=$(CDPATH= cd -- "$RESULTS" && pwd)
        rm -f "$RESULTS"/opencode-sse*.trx "$RESULTS/summary.md" "$RESULTS"/scenario-*.trx "$RESULTS"/summary-*.md
        build "$ENGINE_TESTS"
        if [ "$TARGET" = all ] && [ "$SHARDS" -gt 1 ]; then
            launch_shard() {
                filter=$(shard_filter "$1")
                name=opencode-sse
                if [ "$1" -gt 1 ]; then
                    name="opencode-sse-$1"
                fi
                dotnet test "$ENGINE_TESTS" --no-build --configuration "$CONFIGURATION" --nologo \
                    --filter "$filter" --logger "trx;LogFileName=$name.trx" \
                    --results-directory "$RESULTS" --logger "console;verbosity=normal" &
                pids="$pids $!"
            }
            pids=""
            shard=1
            while [ "$shard" -le 3 ] && [ "$shard" -le "$SHARDS" ]; do
                launch_shard "$shard"
                shard=$((shard + 1))
            done
            if [ "$SHARDS" -gt 3 ]; then
                # 先启动等待型分片（退避重试/轮次超时几乎不占 CPU），错开 OpenCode/MCP 冷启动峰值后再启动 CPU 分片，
                # 避免并行冷启动超过 OpenCode 2 秒的 MCP 启动宽限而使首轮请求丢失平台工具。
                sleep 2
                while [ "$shard" -le "$SHARDS" ]; do
                    launch_shard "$shard"
                    shard=$((shard + 1))
                done
            fi
            for pid in $pids; do
                wait "$pid" || status=$?
            done
            python3 "$SUMMARY" --layer runtime $STRICT --markdown "$RESULTS/summary.md" "$RESULTS"/opencode-sse*.trx
        else
            filter="FullyQualifiedName~OpenCodeSseTests"
            name=opencode-sse
            summary=summary
            set --
            if [ "$TARGET" != all ]; then
                filter="$filter&TestCategory=$TARGET"
                name="scenario-$TARGET"
                summary="summary-$TARGET"
                set -- --category "$TARGET"
            fi
            rm -f "$RESULTS/$name.trx" "$RESULTS/$summary.md"
            dotnet test "$ENGINE_TESTS" --no-build --configuration "$CONFIGURATION" --nologo \
                --filter "$filter" --logger "trx;LogFileName=$name.trx" \
                --results-directory "$RESULTS" --logger "console;verbosity=normal" || status=$?
            python3 "$SUMMARY" --layer runtime $STRICT "$@" --markdown "$RESULTS/$summary.md" "$RESULTS/$name.trx"
        fi
        ;;
    *) echo "unknown target: $TARGET (all|permission|model|skill|mcp|rag|file|session|combined|unit|manifest)" >&2; exit 2 ;;
esac
exit "$status"
