"""Read-only storage report for an environment administrator (psql and MinIO mc)."""

import argparse
import csv
import io
import json
import os
import re
import subprocess
from datetime import datetime, timezone
from decimal import Decimal, InvalidOperation
from pathlib import Path

UNKNOWN = "无法获取"
NO_QUOTA = "未设配额"


def read_mc(*args):
    try:
        return subprocess.run(["mc", *args], check=True, capture_output=True,
                              encoding="utf-8").stdout
    except (OSError, subprocess.CalledProcessError):
        return ""


def mc_number(args, field, *, missing=None):
    try:
        result = json.loads(read_mc(*args))
        if isinstance(result, dict) and result.get("status") == "success":
            value = result.get(field, missing)
            if type(value) is int and value >= 0:
                return value
    except ValueError:
        pass
    return UNKNOWN


def cluster_metric(metrics, name):
    matches = re.findall(r"^" + name + r"(?:\{[^\n]*\})?\s+(\S+)", metrics, re.MULTILINE)
    if len(matches) == 1:
        try:
            value = Decimal(matches[0])
            if value.is_finite() and value >= 0:
                return int(value)
        except InvalidOperation:
            pass
    return UNKNOWN


def capacity(alias, bucket, prefix):
    target = f"{alias}/{bucket}"
    scope = target + "/" + (prefix.strip("/") + "/" if prefix else "")
    used = mc_number(["du", "--json", "--versions", scope], "size")
    quota = mc_number(["quota", "info", "--json", target], "quota", missing=0)
    bucket_used = used
    if prefix and isinstance(quota, int) and quota > 0:
        bucket_used = mc_number(["du", "--json", "--versions", target + "/"], "size")
    remaining = UNKNOWN
    if isinstance(quota, int) and quota > 0 and isinstance(bucket_used, int):
        remaining = max(0, quota - bucket_used)
    result = {"environment_storage_scope": scope, "environment_used_bytes": used}
    quota_scope = "shared_bucket" if prefix else "environment"
    result[quota_scope + "_quota_bytes"] = NO_QUOTA if quota == 0 else quota
    result[quota_scope + "_quota_remaining_bytes"] = NO_QUOTA if quota == 0 else remaining
    metrics = read_mc("admin", "prometheus", "metrics", alias, "cluster")
    for field in ("total", "free"):
        result["shared_pool_" + field + "_bytes"] = cluster_metric(
            metrics, "minio_cluster_capacity_usable_" + field + "_bytes")
    return result


def ranking():
    sql = Path(__file__).with_name("session-file-ranking.sql")
    env = {**os.environ, "PGCLIENTENCODING": "UTF8"}
    env["PGOPTIONS"] = env.get("PGOPTIONS", "") + " -c default_transaction_read_only=on"
    completed = subprocess.run(["psql", "-X", "-w", "--csv", "-v", "ON_ERROR_STOP=1",
                                "-f", str(sql)], check=True, stdout=subprocess.PIPE,
                               encoding="utf-8", env=env)
    rows = list(csv.DictReader(io.StringIO(completed.stdout)))
    for row in rows:
        row["file_count"] = int(row["file_count"])
        row["file_bytes"] = int(row["file_bytes"])
    return rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--environment", required=True)
    parser.add_argument("--alias", required=True, help="MinIO mc alias for this environment")
    parser.add_argument("--bucket", required=True, help="Session file bucket")
    group = parser.add_mutually_exclusive_group(required=True)
    group.add_argument("--dedicated-bucket", action="store_true", help="Entire bucket holds this environment's session files")
    group.add_argument("--prefix", help="Environment's session-file prefix within a shared bucket")
    args = parser.parse_args()
    if args.prefix is not None and not args.prefix.strip("/"):
        parser.error("a shared bucket requires a nonempty environment prefix")
    report = {"environment": args.environment, **capacity(args.alias, args.bucket, args.prefix)}
    try:
        report["conversations"] = ranking()
    except (OSError, subprocess.CalledProcessError):
        report["conversations"] = UNKNOWN
    report["updated_utc"] = datetime.now(timezone.utc).isoformat()
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
