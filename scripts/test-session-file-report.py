import importlib.util
import json
import sqlite3
import unittest
from pathlib import Path
from unittest.mock import patch

root = Path(__file__).parent
spec = importlib.util.spec_from_file_location("report", root / "session-file-report.py")
report = importlib.util.module_from_spec(spec)
spec.loader.exec_module(report)
GIB = 1024 ** 3


class StorageReportTests(unittest.TestCase):
    def test_dedicated_bucket(self):
        responses = [json.dumps({"status": "success", "size": 40 * GIB}),
                     json.dumps({"status": "success", "quota": 100 * GIB}), ""]
        with patch.object(report, "read_mc", side_effect=responses):
            row = report.capacity("a", "b", None)
        self.assertEqual(60 * GIB, row["environment_quota_remaining_bytes"])
        self.assertEqual(report.UNKNOWN, row["shared_pool_free_bytes"])

    def test_shared_pool(self):
        responses = [json.dumps({"status": "success", "size": 10 * GIB}), '{"status":"success"}',
                     f'minio_cluster_capacity_usable_free_bytes{{server="minio"}} {60 * GIB}\n']
        with patch.object(report, "read_mc", side_effect=responses):
            row = report.capacity("a", "b", "env/files")
        self.assertEqual(10 * GIB, row["environment_used_bytes"])
        self.assertEqual(60 * GIB, row["shared_pool_free_bytes"])
        self.assertEqual(report.NO_QUOTA, row["shared_bucket_quota_bytes"])
        self.assertNotIn("environment_quota_remaining_bytes", row)

    def test_missing_usage_is_unknown_even_when_quota_is_known(self):
        with patch.object(report, "read_mc", side_effect=["", '{"status":"success","quota":100}', ""]):
            row = report.capacity("a", "b", None)
        self.assertEqual(report.UNKNOWN, row["environment_used_bytes"])
        self.assertEqual(report.UNKNOWN, row["environment_quota_remaining_bytes"])
        self.assertEqual(100, row["environment_quota_bytes"])

    def test_shared_file_counts_once_per_conversation(self):
        with sqlite3.connect(":memory:") as db:
            db.executescript("""
                ATTACH ':memory:' AS openagent;
                CREATE TABLE openagent.conversations (TenantId, ConversationId, UpdatedAt, LastMessageAt, IsDeletedByUser);
                CREATE TABLE openagent.conversation_messages (ConversationId, MessageId);
                CREATE TABLE openagent.message_file_references (MessageId, FileId);
                CREATE TABLE openagent.conversation_file_references (ConversationId, FileId);
                CREATE TABLE openagent.file_assets (TenantId, FileId, Length);
                INSERT INTO openagent.conversations VALUES ('t','A',1,2,0),('t','B',2,1,0),('t','C',1,1,1);
                INSERT INTO openagent.file_assets VALUES ('t','X',10485760),('t','Y',5242880),('other','Z',99);
                INSERT INTO openagent.conversation_messages VALUES ('A','m1'),('A','m2');
                INSERT INTO openagent.message_file_references VALUES ('m1','X'),('m2','X');
                INSERT INTO openagent.conversation_file_references VALUES ('A','X'),('A','Y'),('B','X'),('B','Z');
            """)
            sql = (root / "session-file-ranking.sql").read_text(encoding="utf-8")
            self.assertEqual([("t", "A", 2, 2, 15728640), ("t", "B", 2, 1, 10485760)],
                             db.execute(sql).fetchall())


if __name__ == "__main__":
    unittest.main()
