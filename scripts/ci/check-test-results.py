#!/usr/bin/env python3
"""Summarises TRX test results and fails on any failed test or any skipped test that is not explicitly allowed.

A skipped test must never look like a pass. The only allowed skips in GitHub-hosted CI are listed below with the
reason; everything else that is not executed fails the build. Usage: check-test-results.py <results-dir>
"""
import glob
import os
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}

# Allowed skips (prefix of the fully qualified test name) and why.
ALLOWED_SKIPS = {
    "SecurityPolicy.IntegrationTests.Phase4.RealOcrTests.":
        "Real Tesseract OCR: the TesseractOCR package ships Windows native binaries only and the English "
        "language data is installed by scripts/Initialize-Ocr.ps1. Run locally with SPI_REQUIRE_OCR=true.",
}


def main() -> int:
    root = sys.argv[1] if len(sys.argv) > 1 else "TestResults"
    files = sorted(glob.glob(os.path.join(root, "**", "*.trx"), recursive=True))
    if not files:
        print(f"No TRX files found under {root}: a run without results is not a pass.")
        return 1

    totals = {"Passed": 0, "Failed": 0, "NotExecuted": 0, "Other": 0}
    failed, unexpected_skips, allowed_skips = [], [], []
    for path in files:
        tree = ET.parse(path)
        for result in tree.getroot().iterfind(".//t:Results/t:UnitTestResult", NS):
            name = result.get("testName", "?")
            outcome = result.get("outcome", "Other")
            totals[outcome if outcome in totals else "Other"] += 1
            if outcome == "Failed":
                failed.append(name)
            elif outcome == "NotExecuted":
                reason = next((r for prefix, r in ALLOWED_SKIPS.items() if name.startswith(prefix)), None)
                (allowed_skips if reason else unexpected_skips).append((name, reason))

    lines = [
        "## Test results",
        "",
        "| Passed | Failed | Skipped | Other |",
        "| --- | --- | --- | --- |",
        f"| {totals['Passed']} | {totals['Failed']} | {totals['NotExecuted']} | {totals['Other']} |",
        "",
    ]
    if failed:
        lines += ["### Failed", ""] + [f"- `{n}`" for n in failed] + [""]
    if unexpected_skips:
        lines += ["### Skipped without an allowed reason (fails the build)", ""] + [f"- `{n}`" for n, _ in unexpected_skips] + [""]
    if allowed_skips:
        lines += ["### Allowed skips", ""] + [f"- `{n}`: {r}" for n, r in allowed_skips] + [""]
    report = "\n".join(lines)
    print(report)
    summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if summary:
        with open(summary, "a", encoding="utf-8") as handle:
            handle.write(report + "\n")

    if totals["Passed"] == 0:
        print("No test passed: a run without results is not a pass.")
        return 1
    return 1 if failed or unexpected_skips or totals["Other"] else 0


if __name__ == "__main__":
    sys.exit(main())
