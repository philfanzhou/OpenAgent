#!/usr/bin/env sh
# 场景回归分类运行器：按领域运行 OpenAgent 的自动化场景，产出 TRX 与汇总表。
#
# 用法:
#   scripts/test-scenarios.sh [目标] [选项]
#
# 目标（默认 all）:
#   all        真实运行时全量（OpenCodeSseTests：原有用例 + 全部新增场景）
#   permission | model | skill | mcp | rag | file | session | combined
#              只运行某一类场景（按 TestCategory 特征过滤）
#   unit       进程内层：整个默认套件（已有用例，不需要 OpenCode）
#   manifest   不运行用例，只校验覆盖矩阵文档与场景清单一致
#
# 运行时层零通过始终返回非零；--require 还会拒绝部分跳过和缺项。
# 选项:
#   --no-build        跳过构建（已构建时使用）
#   --require         必测模式：任何必测场景失败/未执行/零通过即返回非零
#                     （等价于 OPENAGENT_REQUIRE_SCENARIOS=1，CI 门禁使用）
#   --results DIR     TRX 输出目录（默认 Backend/tests/OpenAgent.Engine.Tests/bin/scenario-results）
#
# CONFIGURATION      构建配置（默认 Debug；Release CI 设为 Release）
#
# 环境变量:
#   OPENAGENT_TEST_OPENCODE        OpenCode 可执行文件绝对路径（真实运行时用例必需）
#   OPENAGENT_TEST_PI_ACP          Pi ACP 可执行文件（Pi 切换用例；未设置时跳过，必测模式下失败）
#   OPENAGENT_TEST_PYTHON          Python 3 可执行文件（默认 python3；报表 Skill 真实计算使用）
#   OPENAGENT_REQUIRE_SCENARIOS=1  必测模式：缺少前置条件不再跳过而是失败
#
# 不读取任何模型凭据，也不访问付费模型：所有用例只连接进程内启动的本地脚本模型与测试服务。
set -eu

ROOT=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
ENGINE_TESTS="$ROOT/Backend/tests/OpenAgent.Engine.Tests/OpenAgent.Engine.Tests.csproj"
TARGET="${1:-all}"
[ $# -gt 0 ] && shift

BUILD=1
REQUIRE="${OPENAGENT_REQUIRE_SCENARIOS:-0}"
RESULTS="$ROOT/Backend/tests/OpenAgent.Engine.Tests/bin/scenario-results"
CONFIGURATION="${CONFIGURATION:-Debug}"
while [ $# -gt 0 ]; do
    case "$1" in
        --no-build) BUILD=0 ;;
        --require) REQUIRE=1 ;;
        --results) RESULTS="$2"; shift ;;
        *) echo "unknown option: $1" >&2; exit 2 ;;
    esac
    shift
done

# unit 在没有运行时的环境中也应可重复执行，不继承交互式 smoke 的付费开关。
unset OPENAGENT_RUN_LIVE_MODEL OPENAGENT_TEST_GLM_KEY
if [ "$TARGET" = unit ]; then
    unset OPENAGENT_REQUIRE_SCENARIOS OPENAGENT_TEST_OPENCODE OPENAGENT_TEST_PI_ACP
elif [ "$REQUIRE" = "1" ]; then
    export OPENAGENT_REQUIRE_SCENARIOS=1
fi
STRICT=""
if [ "$REQUIRE" = "1" ]; then STRICT=--require; fi
mkdir -p "$RESULTS"
RESULTS=$(CDPATH= cd -- "$RESULTS" && pwd)
status=0

run_engine() {
    filter="$1"
    name="$2"
    # 先清掉同名 TRX，避免汇总读到上一轮的结果。
    rm -f "$RESULTS/$name.trx" "$RESULTS/$3"
    if [ "$BUILD" = "1" ]; then
        dotnet build "$ENGINE_TESTS" --configuration "$CONFIGURATION" --nologo -v q
    fi
    dotnet test "$ENGINE_TESTS" --no-build --no-restore --configuration "$CONFIGURATION" --nologo \
        --filter "$filter" \
        --logger "trx;LogFileName=$name.trx" --results-directory "$RESULTS" \
        --logger "console;verbosity=normal" || status=$?
}

case "$TARGET" in
    all)
        run_engine "FullyQualifiedName~OpenCodeSseTests" "opencode-sse" "summary.md"
        python3 "$ROOT/scripts/scenario-summary.py" --layer runtime $STRICT --markdown "$RESULTS/summary.md" "$RESULTS/opencode-sse.trx"
        ;;
    permission|model|skill|mcp|rag|file|session|combined)
        run_engine "FullyQualifiedName~OpenCodeSseTests&TestCategory=$TARGET" "scenario-$TARGET" "summary-$TARGET.md"
        python3 "$ROOT/scripts/scenario-summary.py" --layer runtime $STRICT --category "$TARGET" --markdown "$RESULTS/summary-$TARGET.md" "$RESULTS/scenario-$TARGET.trx"
        ;;
    unit)
        mkdir -p "$RESULTS/unit"
        rm -f "$RESULTS/unit/summary.md"
        if [ "$BUILD" = "1" ]; then
            dotnet build "$ROOT/Backend/OpenAgent.sln" --configuration "$CONFIGURATION" --nologo -v q
        fi
        set --
        for project in "$ROOT"/Backend/tests/*/*.csproj; do
            name=$(basename "$project" .csproj)
            rm -f "$RESULTS/unit/$name.trx"
            set -- "$@" "$RESULTS/unit/$name.trx"
            dotnet test "$project" --no-build --no-restore --configuration "$CONFIGURATION" --nologo \
                --logger "trx;LogFileName=$name.trx" --results-directory "$RESULTS/unit" \
                --logger "console;verbosity=minimal" || status=$?
        done
        python3 "$ROOT/scripts/scenario-summary.py" --layer unit $STRICT --markdown "$RESULTS/unit/summary.md" "$@"
        ;;
    manifest)
        python3 "$ROOT/scripts/scenario-summary.py" --layer unit \
            --check-doc "$ROOT/docs/operations/scenario-regression.md"
        ;;
    *)
        echo "unknown target: $TARGET (all|permission|model|skill|mcp|rag|file|session|combined|unit|manifest)" >&2
        exit 2
        ;;
esac
exit "$status"
