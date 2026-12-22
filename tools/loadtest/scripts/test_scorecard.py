"""Exercise scorecard scheduling without starting Docker or a runtime."""
import argparse
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

import lt


class ScorecardTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name)
        mocks = patch.multiple(lt, STATE=root, SCORECARD=root, run=self.record_start,
                               wait_ready=lambda *_: None, run_scenario=lambda name, *_: name,
                               scenario_metrics=lambda _: {"ok": 8}, container_image=lambda _: "test",
                               newest_sessions=lambda _: [], session_dir_stats=lambda _: ([], 0),
                               sample_opencode_cpu=lambda: (0, 8), print_scorecard=lambda _: None)
        mocks.start()
        self.addCleanup(mocks.stop)
        sleep = patch.object(lt.time, "sleep")
        sleep.start()
        self.addCleanup(sleep.stop)
        self.starts = []
        self.args = argparse.Namespace(label="test", prompt_tokens=0, skip_idle=False)
        self.saved = {"LT_ADM_USER_TURNS": "1", "LT_ADM_USER_QUEUE": "0", "LT_KEEPALIVE": "60"}
        lt.save_env("engine", self.saved)

    def record_start(self, command, env, **kwargs):
        self.assertEqual("engine", command[-1])
        self.assertEqual(self.saved, lt.load_env("engine"))
        self.starts.append(tuple(env[key] for key in self.saved))

    def test_scorecard_with_and_without_idle(self):
        for skip_idle in (False, True):
            with self.subTest(skip_idle=skip_idle):
                self.starts.clear()
                self.args.skip_idle = skip_idle
                lt.cmd_scorecard(self.args)
                self.assertEqual([("8", "16", "0"), ("8", "16", "300"), ("8", "16", "0"),
                                  ("1", "0", "60")], self.starts)

    def test_standalone_idle_restores_overrides_after_incomplete_burst(self):
        with patch.object(lt, "scenario_metrics", return_value={"ok": 6}):
            with self.assertRaisesRegex(SystemExit, "8 successful requests"):
                lt.cmd_idle(self.args)
        self.assertEqual([("8", "16", "300"), ("1", "0", "60")], self.starts)
        self.assertFalse((lt.SCORECARD / "test-idle.json").exists())


if __name__ == "__main__":
    unittest.main()
