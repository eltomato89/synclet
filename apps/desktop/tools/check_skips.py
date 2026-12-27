#!/usr/bin/env python3
"""Fails when a test was skipped that is not on the allow-list, so that a CI job whose Cloud Files or FUSE tests
silently skip does not count as green.

    check_skips.py <results directory> <number of test projects> [allowed test name prefix ...]

Reads the .trx reports of `dotnet test --report-xunit-trx --results-directory <results directory>`.
"""
import pathlib
import sys
import xml.etree.ElementTree as ET

RESULT = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}UnitTestResult"


def main(directory, projects, allowed):
    reports = sorted(pathlib.Path(directory).rglob("*.trx"))
    if len(reports) != int(projects):
        print(f"::error::{projects} test reports expected in {directory}, found {len(reports)}")
        return 1
    executed, skipped = 0, []
    for report in reports:
        for result in ET.parse(report).iter(RESULT):
            if result.get("outcome") in ("Passed", "Failed"):
                executed += 1
            else:
                skipped.append(result.get("testName", "?"))
    unexpected = sorted(name for name in skipped if not name.startswith(tuple(allowed)))
    print(f"{executed} tests ran, {len(skipped)} skipped, {len(unexpected)} of them not on the allow-list")
    for name in unexpected:
        print(f"::error::Skipped, but must run here: {name}")
    return 1 if unexpected or not executed else 0


if __name__ == "__main__":
    if len(sys.argv) < 3:
        sys.exit(__doc__)
    sys.exit(main(sys.argv[1], sys.argv[2], sys.argv[3:]))
