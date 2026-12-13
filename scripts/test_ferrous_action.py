#!/usr/bin/env python3
"""Unit tests for scripts/ferrous-action.py."""

from __future__ import annotations

import importlib.util
import json
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

SCRIPT_PATH = Path(__file__).resolve().parent / "ferrous-action.py"
SPEC = importlib.util.spec_from_file_location("ferrous_action", SCRIPT_PATH)
assert SPEC is not None and SPEC.loader is not None
ferrous_action = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(ferrous_action)


class FerrousActionTests(unittest.TestCase):
    def test_build_install_command_with_version_and_source(self) -> None:
        cmd = ferrous_action.build_install_command(
            Path("/tmp/tool"),
            tool_version="3.8.5",
            tool_source="./artifacts",
        )
        self.assertEqual(
            cmd,
            [
                "dotnet",
                "tool",
                "install",
                "Ferrous.Tool",
                "--tool-path",
                "/tmp/tool",
                "--version",
                "3.8.5",
                "--add-source",
                "./artifacts",
            ],
        )

    def test_build_check_command_defaults_and_options(self) -> None:
        env = {
            "INPUT_PATH": "MyApp.sln",
            "INPUT_PEDANTIC": "true",
            "INPUT_WARN_ONLY": "false",
            "INPUT_SARIF_FILE": "out/ferrous.sarif",
            "INPUT_BASELINE": "baseline.sarif",
            "INPUT_RULES": "FE05,FE0407",
            "INPUT_CONFIGURATION": "Release",
            "INPUT_NO_RESTORE": "true",
            "INPUT_NO_RELAX_TESTS": "true",
            "INPUT_EMBED_ATTRIBUTES": "true",
        }
        cmd, sarif = ferrous_action.build_check_command("/usr/bin/dotnet-fe", env)
        self.assertEqual(sarif, "out/ferrous.sarif")
        self.assertEqual(
            cmd,
            [
                "/usr/bin/dotnet-fe",
                "check",
                "MyApp.sln",
                "--format",
                "json",
                "--sarif",
                "out/ferrous.sarif",
                "--pedantic",
                "--no-restore",
                "--no-relax-tests",
                "--embed-attributes",
                "--baseline",
                "baseline.sarif",
                "--rules",
                "FE05,FE0407",
                "-c",
                "Release",
            ],
        )

    def test_render_markdown_summary_with_baseline(self) -> None:
        report = {
            "passed": False,
            "buildSucceeded": True,
            "rulesFilter": ["FE05"],
            "summary": {
                "total": 5,
                "errors": 2,
                "warnings": 3,
                "notes": 0,
                "runs": 2,
                "byRule": [{"ruleId": "FE0502", "count": 5, "errors": 2, "warnings": 3, "notes": 0}],
                "byProject": [{"project": "App", "targetFramework": "net10.0", "count": 5, "errors": 2, "warnings": 3}],
            },
            "baseline": {
                "path": "ferrous-baseline.sarif",
                "baselineTotal": 4,
                "newCount": 1,
                "baselinedCount": 4,
                "resolvedCount": 0,
                "byRule": [{"ruleId": "FE0502", "count": 1, "errors": 1, "warnings": 0, "notes": 0}],
                "byProject": [{"project": "App", "targetFramework": "net10.0", "count": 1, "errors": 1, "warnings": 0}],
            },
            "diagnostics": [
                {
                    "ruleId": "FE0502",
                    "level": "error",
                    "project": "App",
                    "targetFramework": "net10.0",
                    "file": "src/Worker.cs",
                    "line": 42,
                    "column": 13,
                    "message": "lock held across await | unsafe",
                }
            ],
        }
        md = ferrous_action.render_markdown_summary(report, "ferrous.sarif", sarif_exists=True)
        self.assertIn("## Ferrous Check — Failed", md)
        self.assertIn("| New diagnostics | 1 |", md)
        self.assertIn("| Baselined diagnostics | 4 |", md)
        self.assertIn("### New Diagnostics by Rule", md)
        self.assertIn("`src/Worker.cs:42:13`", md)
        self.assertIn("lock held across await \\| unsafe", md)

    def test_workflow_annotations_escaping_and_mode(self) -> None:
        self.assertTrue(ferrous_action.should_emit_annotations("auto", upload_sarif=False))
        self.assertFalse(ferrous_action.should_emit_annotations("auto", upload_sarif=True))
        self.assertTrue(ferrous_action.should_emit_annotations("always", upload_sarif=True))
        self.assertFalse(ferrous_action.should_emit_annotations("never", upload_sarif=False))

        lines = ferrous_action.format_workflow_annotations(
            [
                {
                    "ruleId": "FE0407",
                    "level": "error",
                    "file": "src/Foo,Bar:1.cs",
                    "line": 10,
                    "column": 5,
                    "message": "line1\nline2 100%",
                }
            ]
        )
        self.assertEqual(
            lines,
            ["::error title=FE0407,file=src/Foo%2CBar%3A1.cs,line=10,col=5::line1%0Aline2 100%25"],
        )

    def test_run_action_writes_outputs_and_summary(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            tmp_path = Path(tmp)
            output_file = tmp_path / "github_output.txt"
            summary_file = tmp_path / "github_summary.md"
            sarif_file = tmp_path / "ferrous.sarif"
            sarif_file.write_text("stale-from-earlier-step", encoding="utf-8")

            fake_report = {
                "passed": False,
                "buildSucceeded": False,
                "rulesFilter": [],
                "summary": {
                    "total": 2,
                    "errors": 2,
                    "warnings": 0,
                    "notes": 0,
                    "runs": 1,
                    "byRule": [{"ruleId": "FE0407", "count": 2, "errors": 2, "warnings": 0, "notes": 0}],
                    "byProject": [{"project": "Demo", "targetFramework": "net10.0", "count": 2, "errors": 2, "warnings": 0}],
                },
                "diagnostics": [
                    {
                        "ruleId": "FE0407",
                        "level": "error",
                        "project": "Demo",
                        "targetFramework": "net10.0",
                        "file": "Program.cs",
                        "line": 5,
                        "column": 9,
                        "message": "blocking call in async method",
                    }
                ],
            }

            def fake_run(*_args: object, **_kwargs: object) -> mock.Mock:
                # Stale file should have been removed before invoking dotnet-fe.
                self.assertFalse(sarif_file.exists())
                sarif_file.write_text(json.dumps({"version": "2.1.0", "runs": [{"tool": {}}]}), encoding="utf-8")
                return mock.Mock(returncode=1, stdout=json.dumps(fake_report), stderr="")

            env = {
                "INPUT_PATH": ".",
                "INPUT_PEDANTIC": "true",
                "INPUT_SARIF_FILE": str(sarif_file),
                "INPUT_UPLOAD_SARIF": "false",
                "INPUT_TOOL_COMMAND": "/fake/dotnet-fe",
                "INPUT_WRITE_SUMMARY": "true",
                "INPUT_ANNOTATIONS": "auto",
                "GITHUB_OUTPUT": str(output_file),
                "GITHUB_STEP_SUMMARY": str(summary_file),
            }

            with mock.patch.object(ferrous_action.subprocess, "run", side_effect=fake_run):
                rc = ferrous_action.run_action(env)

            # run_action always exits 0 so the subsequent SARIF upload step runs before enforcement.
            self.assertEqual(rc, 0)
            out_text = output_file.read_text(encoding="utf-8")
            self.assertIn("passed=false\n", out_text)
            self.assertIn("exit-code=1\n", out_text)
            self.assertIn("sarif-exists=true\n", out_text)
            self.assertIn("should-upload-sarif=false\n", out_text)
            self.assertIn("should-fail=true\n", out_text)
            self.assertIn("total=2\n", out_text)
            self.assertIn("errors=2\n", out_text)
            self.assertIn("new-count=2\n", out_text)
            summary_text = summary_file.read_text(encoding="utf-8")
            self.assertIn("## Ferrous Check — Failed", summary_text)
            self.assertIn("FE0407", summary_text)

    def test_sarif_has_runs_false_for_empty_runs(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            sarif_file = Path(tmp) / "empty.sarif"
            sarif_file.write_text(json.dumps({"version": "2.1.0", "runs": []}), encoding="utf-8")
            self.assertFalse(ferrous_action.sarif_has_runs(str(sarif_file)))

    def test_normalize_exit_code_avoids_modulo_256_zero(self) -> None:
        self.assertEqual(ferrous_action.normalize_exit_code(True, 0), 0)
        self.assertEqual(ferrous_action.normalize_exit_code(False, 1), 1)
        self.assertEqual(ferrous_action.normalize_exit_code(False, 256), 1)
        self.assertEqual(ferrous_action.normalize_exit_code(False, -9), 1)
        self.assertEqual(ferrous_action.normalize_exit_code(False, 0xC0000100), 1)

    def test_markdown_escaping_preserves_generics_and_neutralizes_backticks(self) -> None:
        cell = ferrous_action.escape_markdown_cell("Return Result<T, E> | path\\file")
        self.assertEqual(cell, "Return Result&lt;T, E&gt; \\| path\\\\file")

        span = ferrous_action.format_code_span("bad`path|name`", in_table=True)
        self.assertEqual(span, "`` bad`path\\|name` ``")

    def test_remove_stale_sarif_preserves_baseline_when_same_path(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            sarif = Path(tmp) / "ferrous.sarif"
            sarif.write_text("stale", encoding="utf-8")
            ferrous_action.remove_stale_sarif(str(sarif), str(sarif))
            self.assertTrue(sarif.is_file())

            ferrous_action.remove_stale_sarif(str(sarif), "")
            self.assertFalse(sarif.exists())


if __name__ == "__main__":
    unittest.main()
