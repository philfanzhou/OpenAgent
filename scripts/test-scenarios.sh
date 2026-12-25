#!/usr/bin/env sh
# sh scripts/test-scenarios.sh [目标] [--no-build] [--require] [--results DIR]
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
while [ $# -gt 0 ]; do
    case "$1" in
        --no-build) BUILD=0 ;;
        --require) REQUIRE=1 ;;
        --results)
            case "${2:-}" in ""|--*) echo "--results requires a directory" >&2; exit 2 ;; esac
            RESULTS="$2"; shift ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
    shift
done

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
        set --
        for project in "$ROOT"/Backend/tests/*/*.csproj; do
            name=$(basename "$project" .csproj)
            rm -f "$RESULTS/unit/$name.trx"
            set -- "$@" "$RESULTS/unit/$name.trx"
            dotnet test "$project" --no-build --configuration "$CONFIGURATION" --nologo \
                --logger "trx;LogFileName=$name.trx" --results-directory "$RESULTS/unit" || status=$?
        done
        python3 "$SUMMARY" --layer unit $STRICT --markdown "$RESULTS/unit/summary.md" "$@"
        ;;
    all|permission|model|skill|mcp|rag|file|session|combined)
        mkdir -p "$RESULTS"
        RESULTS=$(CDPATH= cd -- "$RESULTS" && pwd)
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
        build "$ENGINE_TESTS"
        dotnet test "$ENGINE_TESTS" --no-build --configuration "$CONFIGURATION" --nologo \
            --filter "$filter" --logger "trx;LogFileName=$name.trx" \
            --results-directory "$RESULTS" --logger "console;verbosity=normal" || status=$?
        python3 "$SUMMARY" --layer runtime $STRICT "$@" --markdown "$RESULTS/$summary.md" "$RESULTS/$name.trx"
        ;;
    *) echo "unknown target: $TARGET (all|permission|model|skill|mcp|rag|file|session|combined|unit|manifest)" >&2; exit 2 ;;
esac
exit "$status"
