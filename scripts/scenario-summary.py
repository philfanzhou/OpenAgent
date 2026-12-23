#!/usr/bin/env python3
"""场景回归汇总：读取 dotnet test 的 TRX，按场景清单核对覆盖与结果。

用法:
  scripts/scenario-summary.py --layer unit|runtime [--require] [--markdown FILE]
      [--check-doc docs/operations/scenario-regression.md] TRX_FILE_OR_DIR ...

TRX 不包含自定义特征。运行时按方法名、进程内测试按类名或类名加方法名核对。
退出码非零表示：本层必测场景失败、未执行或零通过，或 TRX 里出现了清单之外的场景用例。
"""

import argparse
import glob
import os
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
RUNTIME_PREFIX = "OpenCodeSseTests.Scenario_"

MATRIX = Path(__file__).resolve().parents[1] / "docs/operations/scenario-regression.md"
# 独立检查编号范围，删除或重复一行都不能静默缩小门禁。原编号中没有 MODEL-05/06。
CATEGORIES = {
    "PERM": ("permission", "权限", 20), "MODEL": ("model", "模型", 18),
    "SKILL": ("skill", "Skill", 15), "MCP": ("mcp", "MCP", 20),
    "RAG": ("rag", "RAG", 15), "FILE": ("file", "文件", 10),
    "CONV": ("session", "会话", 15), "COMBO": ("combined", "组合", 20),
}


def read_matrix(path):
    pending = {f"{prefix}-{i:02}" for prefix, (_, _, last) in CATEGORIES.items()
               for i in range(1, last + 1)} - {"MODEL-05", "MODEL-06"}
    manifest = {key: [] for key, _, _ in CATEGORIES.values()}
    for line in path.read_text(encoding="utf-8").splitlines():
        if not re.match(r"^\|\s*[A-Z]+-\d+", line):
            continue
        scenario, title, layer, count, methods = (c.strip() for c in line.strip("|").split("|"))
        if scenario not in pending:
            raise ValueError(f"重复或未知场景编号 {scenario}")
        pending.remove(scenario)
        if not title or layer not in ("unit", "runtime", "gated", "gap"):
            raise ValueError(f"{scenario} 场景标题或分层无效")
        tests = [] if methods == "—" else [name.strip().strip("`") for name in methods.split(",")]
        if layer == "gap":
            if tests or count != "0":
                raise ValueError(f"{scenario} 缺口不能有测试映射")
        elif not tests or not all(t and (layer != "runtime" or t.startswith("Scenario_")) for t in tests) or int(count) < 1:
            raise ValueError(f"{scenario} 无效的测试映射或最少用例数")
        category = CATEGORIES[scenario.split("-")[0]][0]
        manifest[category].append((scenario, layer, int(count), tests))
    if pending:
        raise ValueError("缺少场景编号 " + ", ".join(sorted(pending)))
    return manifest


def test_keys(name):
    # 先剥掉 Theory 参数，防止参数里的测试名或同前缀的方法冒充目标。
    parts = name.partition("(")[0].split(".")
    if len(parts) < 2:
        return ()
    if parts[-2] == "OpenCodeSseTests":
        return (parts[-1],)
    return (parts[-2], ".".join(parts[-2:]))


def read_trx(paths):
    """返回 ({测试名: outcome}, 文件列表)。重复记录保留非通过状态。"""
    files = []
    for path in paths:
        if os.path.isdir(path):
            files.extend(sorted(glob.glob(os.path.join(path, "**", "*.trx"), recursive=True)))
        else:
            files.append(path)
    outcomes = {}
    for file in files:
        root = ET.parse(file).getroot()
        for result in root.iterfind(".//t:UnitTestResult", NS):
            name = result.get("testName")
            outcome = result.get("outcome")
            if name not in outcomes or outcome != "Passed":
                outcomes[name] = outcome
    return outcomes, files


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("paths", nargs="*", help="TRX 文件或包含 TRX 的目录")
    parser.add_argument("--layer", choices=["unit", "runtime"], required=True, help="本次核对哪一层：unit 或 runtime")
    parser.add_argument("--require", action="store_true", help="必测场景出现失败/未执行/零通过时返回非零")
    parser.add_argument("--category", choices=sorted(key for key, _, _ in CATEGORIES.values()))
    parser.add_argument("--markdown", help="把汇总表写入该 Markdown 文件")
    parser.add_argument("--check-doc", type=Path, help="校验指定的覆盖矩阵")
    args = parser.parse_args()
    try:
        manifest = read_matrix(args.check_doc or MATRIX)
    except (OSError, ValueError) as error:
        parser.error(str(error))

    missing_paths = [path for path in args.paths if not os.path.exists(path)]
    outcomes, files = read_trx([path for path in args.paths if path not in missing_paths])
    passed = sorted(name for name, outcome in outcomes.items() if outcome == "Passed")
    problems = [f"没有生成结果文件: {path}" for path in missing_paths]
    empty_runtime = args.layer == "runtime" and not passed
    if (args.require and not passed) or empty_runtime:
        problems.append("未执行任何通过的测试")
    if args.layer == "runtime":
        problems.extend(f"{name}: {state}" for name, state in outcomes.items() if state != "Passed")
    rows = []
    mapped = {method for items in manifest.values() for _, layer, _, names in items
              if layer == "runtime" for method in names}
    by_test = {}
    for name, state in outcomes.items():
        keys = test_keys(name)
        for key in keys:
            by_test.setdefault(key, []).append(state)
        if RUNTIME_PREFIX in name.partition("(")[0] and not mapped.intersection(keys):
            problems.append("TRX 用例未登记到场景清单: " + name)

    for category, label, _ in CATEGORIES.values():
        scenarios = manifest[category]
        if args.category and category != args.category:
            continue
        stat = {"runtime": 0, "unit": 0, "gated": 0, "gap": 0}
        missing = []
        for scenario, layer, minimum, tests in scenarios:
            stat[layer] += 1
            if layer == "gap":
                continue
            # 只核对本层的场景；没有任何 TRX（例如只校验文档）时不做覆盖判定。
            required = layer == args.layer and (args.require or bool(files))
            if not required:
                continue
            for test in tests:
                seen = by_test.get(test, [])
                if len(seen) < minimum or any(state != "Passed" for state in seen):
                    if scenario not in missing:
                        missing.append(scenario)
                    problems.append(f"{scenario} {test}: 至少需要 {minimum} 例全部通过，实际 {seen}")
        rows.append((label, len(scenarios), stat["runtime"], stat["unit"], stat["gated"], stat["gap"], missing))

    header = "| 分类 | 场景数 | 新增（运行时） | 已有（进程内） | 已有（环境门控） | 缺口 | 本层未通过 |"
    lines = [header, "|---|---|---|---|---|---|---|"]
    for name, total, runtime, unit, gated, gap, missing in rows:
        lines.append("| %s | %d | %d | %d | %d | %d | %s |" % (name, total, runtime, unit, gated, gap, ", ".join(missing) or "—"))
    totals = [sum(row[index] for row in rows) for index in range(1, 6)]
    lines.append("| **合计** | **%d** | **%d** | **%d** | **%d** | **%d** | |" % tuple(totals))
    summary = "\n".join(lines)
    print(summary)
    print("")
    print("TRX 文件 %d 个，用例 %d 个（通过 %d）。layer=%s require=%s" % (len(files), len(outcomes), len(passed), args.layer, args.require))

    if args.markdown:
        directory = os.path.dirname(os.path.abspath(args.markdown))
        os.makedirs(directory, exist_ok=True)
        with open(args.markdown, "w", encoding="utf-8") as handle:
            handle.write("### 场景回归汇总\n\n" + summary + "\n")
            if problems:
                handle.write("\n**未通过项**\n\n" + "\n".join("- " + item for item in problems) + "\n")

    if problems and (args.require or args.check_doc or empty_runtime):
        print("未通过项:", file=sys.stderr)
        for item in problems:
            print(" - " + item, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
