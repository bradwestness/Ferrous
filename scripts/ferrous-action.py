#!/usr/bin/env python3
"""Helper script for the Ferrous Check GitHub Action (action.yml).

All GitHub Action inputs are read from environment variables to prevent
expression injection and shell-quoting bugs across Linux, macOS, and Windows.
"""

from __future__ import annotations

import html
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import uuid
from pathlib import Path
from typing import Any

MAX_WORKFLOW_ANNOTATIONS = 25
MAX_SUMMARY_DIAGNOSTICS = 25
TOOL_PACKAGE_ID = "Ferrous.Tool"


def parse_bool(value: str | None, default: bool = False) -> bool:
    if value is None or value.strip() == "":
        return default
    return value.strip().lower() in ("1", "true", "yes", "on")


def normalize_exit_code(passed: bool, returncode: int) -> int:
    if passed:
        return 0
    if 1 <= returncode <= 125:
        return returncode
    return 1


def resolve_tool_binary(tool_dir: Path) -> str:
    candidates = [
        tool_dir / "dotnet-fe.exe",
        tool_dir / "dotnet-fe",
    ]
    for candidate in candidates:
        if candidate.is_file():
            return str(candidate)
    return str(tool_dir / ("dotnet-fe.exe" if os.name == "nt" else "dotnet-fe"))


def build_install_command(
    tool_dir: Path,
    tool_version: str,
    tool_source: str,
) -> list[str]:
    cmd = [
        "dotnet",
        "tool",
        "install",
        TOOL_PACKAGE_ID,
        "--tool-path",
        str(tool_dir),
    ]
    if tool_version.strip():
        cmd.extend(["--version", tool_version.strip()])
    if tool_source.strip():
        cmd.extend(["--add-source", tool_source.strip()])
    return cmd


def install_tool(env: dict[str, str]) -> tuple[str, Path | None]:
    explicit_cmd = env.get("INPUT_TOOL_COMMAND", "").strip()
    if explicit_cmd:
        return explicit_cmd, None

    runner_temp = env.get("RUNNER_TEMP") or env.get("TMPDIR") or tempfile.gettempdir()
    Path(runner_temp).mkdir(parents=True, exist_ok=True)
    tool_dir = Path(tempfile.mkdtemp(prefix="ferrous-tool-", dir=runner_temp))

    cmd = build_install_command(
        tool_dir=tool_dir,
        tool_version=env.get("INPUT_TOOL_VERSION", ""),
        tool_source=env.get("INPUT_TOOL_SOURCE", ""),
    )
    print(f"::group::Installing {TOOL_PACKAGE_ID}")
    result = subprocess.run(
        cmd,
        env=env,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        check=False,
    )
    print_untrusted_text(result.stdout)
    if result.stderr:
        print_untrusted_text(result.stderr, stream=sys.stderr)
    print("::endgroup::")
    if result.returncode != 0:
        shutil.rmtree(tool_dir, ignore_errors=True)
        raise RuntimeError(f"Failed to install {TOOL_PACKAGE_ID} (exit code {result.returncode}).")

    binary = resolve_tool_binary(tool_dir)
    if not Path(binary).is_file():
        shutil.rmtree(tool_dir, ignore_errors=True)
        raise RuntimeError(f"Installed {TOOL_PACKAGE_ID}, but executable was not found at '{binary}'.")
    return binary, tool_dir


def build_check_command(tool_binary: str, env: dict[str, str]) -> tuple[list[str], str]:
    target_path = env.get("INPUT_PATH", ".").strip() or "."
    sarif_file = env.get("INPUT_SARIF_FILE", "ferrous.sarif").strip() or "ferrous.sarif"

    cmd = [tool_binary, "check", target_path, "--format", "json", "--sarif", sarif_file]

    if parse_bool(env.get("INPUT_PEDANTIC"), default=True):
        cmd.append("--pedantic")
    if parse_bool(env.get("INPUT_WARN_ONLY"), default=False):
        cmd.append("--warn-only")
    if parse_bool(env.get("INPUT_NO_RESTORE"), default=False):
        cmd.append("--no-restore")
    if parse_bool(env.get("INPUT_NO_RELAX_TESTS"), default=False):
        cmd.append("--no-relax-tests")
    if parse_bool(env.get("INPUT_EMBED_ATTRIBUTES"), default=False):
        cmd.append("--embed-attributes")

    baseline = env.get("INPUT_BASELINE", "").strip()
    if baseline:
        cmd.extend(["--baseline", baseline])

    rules = env.get("INPUT_RULES", "").strip()
    if rules:
        cmd.extend(["--rules", rules])

    configuration = env.get("INPUT_CONFIGURATION", "").strip()
    if configuration:
        cmd.extend(["-c", configuration])

    return cmd, sarif_file


def remove_stale_sarif(sarif_file: str, baseline_file: str) -> None:
    sarif_path = Path(sarif_file)
    if not sarif_path.is_file():
        return
    if baseline_file.strip():
        try:
            if sarif_path.resolve() == Path(baseline_file.strip()).resolve():
                return
        except OSError:
            pass
    try:
        sarif_path.unlink()
    except OSError:
        pass


def extract_json_report(stdout: str) -> dict[str, Any] | None:
    stripped = stdout.strip()
    if not stripped:
        return None
    try:
        parsed = json.loads(stripped)
        return parsed if isinstance(parsed, dict) else None
    except json.JSONDecodeError:
        start = stripped.find("{")
        end = stripped.rfind("}")
        if start >= 0 and end > start:
            try:
                parsed = json.loads(stripped[start : end + 1])
                return parsed if isinstance(parsed, dict) else None
            except json.JSONDecodeError:
                return None
        return None


def sarif_has_runs(sarif_path: str) -> bool:
    path = Path(sarif_path)
    if not path.is_file():
        return False
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError):
        return False
    runs = data.get("runs")
    return isinstance(runs, list) and len(runs) > 0


def escape_markdown_cell(text: str) -> str:
    single_line = text.replace("\r", " ").replace("\n", " ")
    escaped_html = html.escape(single_line, quote=False)
    return escaped_html.replace("\\", "\\\\").replace("|", "\\|")


def format_code_span(text: str, in_table: bool = False) -> str:
    single_line = text.replace("\r", " ").replace("\n", " ")
    if in_table:
        # In GFM tables, unescaped '|' splits table columns even inside backticks.
        single_line = single_line.replace("|", "\\|")
    runs = re.findall(r"`+", single_line)
    fence = "`" * (max((len(r) for r in runs), default=0) + 1)
    if single_line.startswith("`") or single_line.endswith("`") or (single_line.startswith(" ") and single_line.endswith(" ")):
        return f"{fence} {single_line} {fence}"
    return f"{fence}{single_line}{fence}"


def escape_annotation_property(value: str) -> str:
    return (
        value.replace("%", "%25")
        .replace("\r", "%0D")
        .replace("\n", "%0A")
        .replace(":", "%3A")
        .replace(",", "%2C")
    )


def escape_annotation_data(value: str) -> str:
    return value.replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")


def print_untrusted_text(text: str, stream: Any = None) -> None:
    if not text:
        return
    target = stream if stream is not None else sys.stdout
    token = f"ferrous-stop-{uuid.uuid4().hex}"
    print(f"::stop-commands::{token}", file=target)
    print(text.rstrip("\n"), file=target)
    print(f"::{token}::", file=target)


def format_location(diag: dict[str, Any]) -> str:
    file_path = str(diag.get("file") or "<unknown>")
    line = int(diag.get("line") or 0)
    col = int(diag.get("column") or 0)
    if line <= 0:
        return file_path
    if col > 0:
        return f"{file_path}:{line}:{col}"
    return f"{file_path}:{line}"


def render_markdown_summary(report: dict[str, Any], sarif_file: str, sarif_exists: bool) -> str:
    passed = bool(report.get("passed", False))
    summary = report.get("summary") or {}
    baseline = report.get("baseline")
    rules_filter = report.get("rulesFilter") or []
    diagnostics = report.get("diagnostics") or []
    error_msg = report.get("error")

    status_label = "Passed" if passed else "Failed"
    lines: list[str] = [f"## Ferrous Check — {status_label}", ""]

    if error_msg:
        lines.append(f"> **Error:** {escape_markdown_cell(str(error_msg))}")
        lines.append("")

    total = int(summary.get("total") or 0)
    errors = int(summary.get("errors") or 0)
    warnings = int(summary.get("warnings") or 0)
    notes = int(summary.get("notes") or 0)
    runs = int(summary.get("runs") or 0)

    if isinstance(baseline, dict):
        new_count = int(baseline.get("newCount") or 0)
        baselined_count = int(baseline.get("baselinedCount") or 0)
        resolved_count = int(baseline.get("resolvedCount") or 0)
        lines.extend(
            [
                "| Metric | Count |",
                "| :--- | ---: |",
                f"| New diagnostics | {new_count} |",
                f"| Baselined diagnostics | {baselined_count} |",
                f"| Resolved diagnostics | {resolved_count} |",
                f"| Total diagnostics | {total} ({errors} errors, {warnings} warnings, {notes} notes) |",
                f"| Project runs | {runs} |",
                "",
            ]
        )
    else:
        lines.extend(
            [
                "| Metric | Count |",
                "| :--- | ---: |",
                f"| Total diagnostics | {total} |",
                f"| Errors | {errors} |",
                f"| Warnings | {warnings} |",
                f"| Notes | {notes} |",
                f"| Project runs | {runs} |",
                "",
            ]
        )

    if rules_filter:
        filter_text = ", ".join(format_code_span(str(r)) for r in rules_filter)
        lines.append(f"**Rules filter:** {filter_text}")
        lines.append("")

    if sarif_exists:
        lines.append(f"**SARIF output:** {format_code_span(sarif_file)}")
        lines.append("")

    rule_rows = (
        baseline.get("byRule") if isinstance(baseline, dict) and baseline.get("byRule") else summary.get("byRule")
    ) or []
    if rule_rows:
        heading = (
            "### New Diagnostics by Rule"
            if isinstance(baseline, dict) and baseline.get("byRule")
            else "### Diagnostics by Rule"
        )
        lines.extend(
            [
                heading,
                "",
                "| Rule | Count | Errors | Warnings | Notes |",
                "| :--- | ---: | ---: | ---: | ---: |",
            ]
        )
        for row in rule_rows:
            rule_id = format_code_span(str(row.get("ruleId") or ""), in_table=True)
            lines.append(
                f"| {rule_id} | {int(row.get('count') or 0)} | {int(row.get('errors') or 0)} | {int(row.get('warnings') or 0)} | {int(row.get('notes') or 0)} |"
            )
        lines.append("")

    project_rows = (
        baseline.get("byProject") if isinstance(baseline, dict) and baseline.get("byProject") else summary.get("byProject")
    ) or []
    if project_rows:
        heading = (
            "### New Diagnostics by Project"
            if isinstance(baseline, dict) and baseline.get("byProject")
            else "### Diagnostics by Project"
        )
        lines.extend(
            [
                heading,
                "",
                "| Project | TFM | Count | Errors | Warnings |",
                "| :--- | :--- | ---: | ---: | ---: |",
            ]
        )
        for row in project_rows:
            proj = format_code_span(str(row.get("project") or ""), in_table=True)
            tfm = format_code_span(str(row.get("targetFramework") or ""), in_table=True)
            lines.append(
                f"| {proj} | {tfm} | {int(row.get('count') or 0)} | {int(row.get('errors') or 0)} | {int(row.get('warnings') or 0)} |"
            )
        lines.append("")

    if diagnostics:
        heading = "### New Diagnostics" if isinstance(baseline, dict) else "### Diagnostics"
        shown = diagnostics[:MAX_SUMMARY_DIAGNOSTICS]
        lines.extend(
            [
                heading,
                "",
                "| Rule | Level | Location | Message |",
                "| :--- | :--- | :--- | :--- |",
            ]
        )
        for diag in shown:
            rule_id = format_code_span(str(diag.get("ruleId") or ""), in_table=True)
            level = escape_markdown_cell(str(diag.get("level") or ""))
            loc = format_code_span(format_location(diag), in_table=True)
            msg = escape_markdown_cell(str(diag.get("message") or ""))
            lines.append(f"| {rule_id} | {level} | {loc} | {msg} |")
        remaining = len(diagnostics) - len(shown)
        if remaining > 0:
            lines.append("")
            lines.append(f"_…and {remaining} more diagnostic(s) in {format_code_span(sarif_file)}._")
        lines.append("")

    return "\n".join(lines).rstrip() + "\n"


def format_workflow_annotations(
    diagnostics: list[dict[str, Any]],
    max_count: int = MAX_WORKFLOW_ANNOTATIONS,
) -> list[str]:
    annotations: list[str] = []
    for diag in diagnostics[:max_count]:
        level = str(diag.get("level") or "warning").lower()
        command = "error" if level == "error" else ("notice" if level == "note" else "warning")
        rule_id = str(diag.get("ruleId") or "FE")
        message = str(diag.get("message") or "")
        file_path = str(diag.get("file") or "")
        line = int(diag.get("line") or 0)
        col = int(diag.get("column") or 0)

        props: list[str] = [f"title={escape_annotation_property(rule_id)}"]
        if file_path:
            props.append(f"file={escape_annotation_property(file_path)}")
        if line > 0:
            props.append(f"line={line}")
        if col > 0:
            props.append(f"col={col}")

        annotations.append(f"::{command} {','.join(props)}::{escape_annotation_data(message)}")
    return annotations


def should_emit_annotations(annotations_mode: str, upload_sarif: bool) -> bool:
    mode = annotations_mode.strip().lower() or "auto"
    if mode == "always":
        return True
    if mode == "never":
        return False
    return not upload_sarif


def write_github_outputs(output_path: str | None, outputs: dict[str, str]) -> None:
    if not output_path:
        return
    with open(output_path, "a", encoding="utf-8") as handle:
        for key, value in outputs.items():
            clean_key = re.sub(r"[^A-Za-z0-9_-]", "_", key)
            if "\n" in value or "\r" in value:
                delimiter = f"FERROUS_EOF_{uuid.uuid4().hex}"
                handle.write(f"{clean_key}<<{delimiter}\n{value}\n{delimiter}\n")
            else:
                handle.write(f"{clean_key}={value}\n")


def print_console_summary(report: dict[str, Any]) -> None:
    passed = bool(report.get("passed", False))
    summary = report.get("summary") or {}
    baseline = report.get("baseline")
    print(
        f"Ferrous Check {'PASSED' if passed else 'FAILED'}: "
        f"{int(summary.get('total') or 0)} total "
        f"({int(summary.get('errors') or 0)} errors, {int(summary.get('warnings') or 0)} warnings, "
        f"{int(summary.get('notes') or 0)} notes) across {int(summary.get('runs') or 0)} project run(s)."
    )
    if isinstance(baseline, dict):
        print(
            f"Baseline diff: {int(baseline.get('newCount') or 0)} new, "
            f"{int(baseline.get('baselinedCount') or 0)} baselined, "
            f"{int(baseline.get('resolvedCount') or 0)} resolved."
        )
    if report.get("error"):
        print_untrusted_text(f"Error: {report['error']}", stream=sys.stderr)
    if report.get("buildOutput") and not bool(report.get("buildSucceeded", True)):
        print("::group::dotnet build output")
        print_untrusted_text(str(report["buildOutput"]))
        print("::endgroup::")


def build_subprocess_env(env: dict[str, str]) -> dict[str, str]:
    sub_env = dict(env)
    if not sub_env.get("DOTNET_ROOT"):
        dotnet_bin = shutil.which("dotnet", path=sub_env.get("PATH"))
        if dotnet_bin:
            sub_env["DOTNET_ROOT"] = str(Path(dotnet_bin).resolve().parent)
    return sub_env


def run_action(env: dict[str, str]) -> int:
    sub_env = build_subprocess_env(env)
    tool_binary, temp_tool_dir = install_tool(sub_env)
    try:
        cmd, sarif_file = build_check_command(tool_binary, sub_env)
        remove_stale_sarif(sarif_file, sub_env.get("INPUT_BASELINE", ""))
        print_untrusted_text(f"Running: {' '.join(cmd)}")

        proc = subprocess.run(
            cmd,
            env=sub_env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            check=False,
        )
        report = extract_json_report(proc.stdout)
        sarif_exists = sarif_has_runs(sarif_file)

        if report is None:
            print_untrusted_text(proc.stdout)
            if proc.stderr:
                print_untrusted_text(proc.stderr, stream=sys.stderr)
            report = {
                "passed": proc.returncode == 0,
                "buildSucceeded": proc.returncode == 0,
                "error": proc.stderr.strip() or f"dotnet fe check exited with code {proc.returncode} without JSON output.",
                "summary": {"total": 0, "errors": 0, "warnings": 0, "notes": 0, "runs": 0, "byRule": [], "byProject": []},
                "diagnostics": [],
            }

        print_console_summary(report)

        upload_sarif = parse_bool(env.get("INPUT_UPLOAD_SARIF"), default=True)
        fail_on_error = parse_bool(env.get("INPUT_FAIL_ON_ERROR"), default=True)
        if should_emit_annotations(env.get("INPUT_ANNOTATIONS", "auto"), upload_sarif):
            for line in format_workflow_annotations(report.get("diagnostics") or []):
                print(line)

        if parse_bool(env.get("INPUT_WRITE_SUMMARY"), default=True):
            summary_path = env.get("GITHUB_STEP_SUMMARY")
            if summary_path:
                markdown = render_markdown_summary(report, sarif_file, sarif_exists)
                with open(summary_path, "a", encoding="utf-8") as handle:
                    handle.write(markdown)

        summary = report.get("summary") or {}
        baseline = report.get("baseline")
        passed = bool(report.get("passed", False)) and proc.returncode == 0
        exit_code = normalize_exit_code(passed, proc.returncode)

        outputs = {
            "passed": "true" if passed else "false",
            "exit-code": str(exit_code),
            "sarif-file": sarif_file,
            "sarif-exists": "true" if sarif_exists else "false",
            "should-upload-sarif": "true" if (upload_sarif and sarif_exists) else "false",
            "should-fail": "true" if (fail_on_error and not passed) else "false",
            "total": str(int(summary.get("total") or 0)),
            "errors": str(int(summary.get("errors") or 0)),
            "warnings": str(int(summary.get("warnings") or 0)),
            "new-count": str(int(baseline.get("newCount") or 0) if isinstance(baseline, dict) else int(summary.get("total") or 0)),
            "baselined-count": str(int(baseline.get("baselinedCount") or 0) if isinstance(baseline, dict) else 0),
            "resolved-count": str(int(baseline.get("resolvedCount") or 0) if isinstance(baseline, dict) else 0),
        }
        write_github_outputs(env.get("GITHUB_OUTPUT"), outputs)
        return 0
    finally:
        if temp_tool_dir is not None:
            shutil.rmtree(temp_tool_dir, ignore_errors=True)


def main() -> int:
    try:
        return run_action(dict(os.environ))
    except Exception as exc:  # noqa: BLE001
        print(f"::error::{escape_annotation_data(f'Ferrous Check action failed: {exc}')}", file=sys.stderr)
        try:
            write_github_outputs(
                os.environ.get("GITHUB_OUTPUT"),
                {
                    "passed": "false",
                    "exit-code": "1",
                    "sarif-exists": "false",
                    "should-upload-sarif": "false",
                    "should-fail": "true",
                },
            )
        except OSError:
            pass
        return 1


if __name__ == "__main__":
    sys.exit(main())
