#!/usr/bin/env bash
# Real manager tests + an owned Jellyfin HTTP/SQLite rig. No production endpoint.
set -euo pipefail
root="$(dirname "$(dirname "$(dirname "$(realpath "$0")")")")"
results="$(mktemp -d "${TMPDIR:-/var/tmp}/channel-partial-refresh.XXXXXXXX")"
trap 'rm -rf "$results"' EXIT
export TMPDIR="$results"
# Never inherit deployment database/config settings into the owned test server.
while IFS= read -r name; do
    unset "$name"
done < <(compgen -v JELLYFIN_ || :)

run_tests() {
    local project="$1" filter="$2" expected="$3" label="$4"
    if ! dotnet test "$root/tests/$project/$project.csproj" \
        --filter "$filter" --verbosity quiet \
        --logger "trx;LogFileName=$label.trx" --results-directory "$results" \
        >"$results/$label.log" 2>&1; then
        tail -100 "$results/$label.log"
        return 1
    fi
    python3 -I - "$results/$label.trx" "$expected" "$label" <<'PY'
import sys
import xml.etree.ElementTree as ET

path, expected, label = sys.argv[1], int(sys.argv[2]), sys.argv[3]
ns = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
root = ET.parse(path).getroot()
summary = root.find("t:ResultSummary", ns)
assert summary is not None and summary.get("outcome") == "Completed", "incomplete test run"
counters = summary.find("t:Counters", ns)
assert counters is not None, "missing test accounting"
for key in ("total", "executed", "passed"):
    assert int(counters.get(key, "-1")) == expected > 0, (label, key, counters.attrib)
for key in ("failed", "error", "timeout", "aborted", "inconclusive", "notExecuted", "notRunnable", "disconnected", "warning"):
    assert int(counters.get(key, "-1")) == 0, (label, key, counters.attrib)
results = root.findall("t:Results/t:UnitTestResult", ns)
assert len(results) == expected, (label, "missing individual results")
assert all(r.get("outcome") == "Passed" for r in results), "skipped or unsuccessful test"
assert len({r.get("executionId") for r in results}) == expected, "duplicate results"
print(f"{label}: passed={expected}, failed=0, skipped=0 (strict TRX accounting)")
PY
}

run_tests Jellyfin.LiveTv.Tests \
    'FullyQualifiedName~ChannelPartialRefreshBoundsTests|FullyQualifiedName~ChannelManagerRefreshTests' \
    19 manager
run_tests Jellyfin.Server.Integration.Tests \
    'FullyQualifiedName~ChannelPartialRefreshServerTests' 1 owned-server
printf '%s\n' 'PASS: bounded latest/targeted refresh and owned-server movie/episode survival'
