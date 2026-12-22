"""Test the same strict TRX gate used by CI, including failure cases."""
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET


class SummaryTests(unittest.TestCase):
    def gate(self, results, layer="unit", category="combined", missing_report=False, require=True):
        with tempfile.TemporaryDirectory() as folder:
            report = Path(folder) / "cases.trx"
            root = ET.Element("TestRun", xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010")
            rows = ET.SubElement(root, "Results")
            for name, outcome in results:
                ET.SubElement(rows, "UnitTestResult", testName="Tests." + name, outcome=outcome)
            ET.ElementTree(root).write(report)
            command = [sys.executable, str(Path(__file__).with_name("scenario-summary.py")),
                       "--layer", layer, "--category", category, str(report)]
            if require:
                command.append("--require")
            if missing_report:
                command.append(str(report.with_name("absent.trx")))
            return subprocess.run(command, capture_output=True, text=True, check=False)

    def test_invalid_matrix_cannot_silently_drop_a_case(self):
        script = Path(__file__).with_name("scenario-summary.py")
        matrix = (script.parent.parent / "docs/operations/scenario-regression.md").read_text(encoding="utf-8")
        row = next(line for line in matrix.splitlines() if line.startswith("| PERM-01 |"))
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder) / "matrix.md"
            for invalid in ["", row + "\n" + row, row.replace("| runtime |", "| unknown |"), row.replace("| 3 |", "| 0 |")]:
                path.write_text(matrix.replace(row, invalid), encoding="utf-8")
                result = subprocess.run([sys.executable, str(script), "--layer", "unit", "--check-doc", str(path)],
                                        capture_output=True, text=True)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("PERM-01", result.stderr)

    def test_missing_skip_duplicate_and_near_match_cannot_satisfy_a_mapping(self):
        cases = [(name + ".Example", "Passed") for name in (
            "ToolFailureIsolationTests", "ToolConcurrencyTests", "AuditAttachmentTests",
            "AgentFeatureCompositionTests", "TurnAuditExportTests", "ToolApprovalExecutionTests",
            "ApprovalEndpointsTests")]
        passed = self.gate(cases)
        self.assertEqual(passed.returncode, 0, passed.stderr)
        for invalid in [cases[:-1], cases + [(cases[-1][0], "NotExecuted")],
                        cases[:-1] + [("OtherApprovalEndpointsTests.Example", "Passed")]]:
            with self.subTest(invalid=invalid):
                self.assertIn("COMBO-16", self.gate(invalid).stderr)
        self.assertNotEqual(self.gate([]).returncode, 0)
        self.assertNotEqual(self.gate(cases, missing_report=True).returncode, 0)

    def test_runtime_cannot_pass_without_any_executed_case_even_in_local_mode(self):
        skipped = [("OpenCodeSseTests.Scenario_File_UploadRequiresExactlyOneFile", "NotExecuted")]
        for rows in [[], skipped]:
            with self.subTest(rows=rows):
                result = self.gate(rows, "runtime", "file", require=False)
                self.assertNotEqual(result.returncode, 0)
                self.assertIn("未执行任何通过的测试", result.stderr)

    def test_missing_parameter_and_unregistered_method(self):
        method = "OpenCodeSseTests.Scenario_File_UploadRequiresExactlyOneFile"
        results = [(f"{method}(input: {i})", "Passed") for i in range(4)]
        self.assertIn("FILE-08", self.gate(results, "runtime", "file").stderr)
        results.append((method + "Other", "Passed"))
        failed = self.gate(results, "runtime", "file")
        self.assertIn("FILE-08", failed.stderr)
        self.assertIn(method + "Other", failed.stderr)


if __name__ == "__main__":
    unittest.main()
