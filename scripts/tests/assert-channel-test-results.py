#!/usr/bin/env python3
"""Fail closed on missing TRX, filter drift, skipped, failed or zero executed tests."""
import sys
import xml.etree.ElementTree as ET


def require(condition, detail):
    if not condition:
        raise SystemExit(f"FAIL test accounting: {detail}")


report, count = sys.argv[1:]
expected = int(count)
require(expected > 0, "expected count must be positive")
root = ET.parse(report).getroot()
ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
counters = root.find("t:ResultSummary/t:Counters", ns)
require(counters is not None, "missing counters")
for key in ("total", "executed", "passed"):
    require(int(counters.attrib[key]) == expected, (key, counters.attrib, expected))
for key, value in counters.attrib.items():
    if key not in ("total", "executed", "passed"):
        require(int(value) == 0, (key, value))
results = root.findall("t:Results/t:UnitTestResult", ns)
require(len(results) == expected, (len(results), expected))
require(all(r.attrib["outcome"] == "Passed" for r in results), "non-passing outcome")
require(len({r.attrib["testId"] for r in results}) == expected, "duplicate results")
print(f"PASS accounting: {expected} executed, {expected} passed, 0 failed/skipped")
