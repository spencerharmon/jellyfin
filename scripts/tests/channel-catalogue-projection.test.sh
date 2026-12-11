#!/usr/bin/env bash
# Canonical channel catalogue vs. per-user browse projection.
# Builds the real candidate server and runs its owned in-process HTTP/SQLite rig with an
# owned synthetic channel, plus the existing channel refresh/hierarchy suites.
# No production endpoint, credential or database is used.
set -euo pipefail
root="$(dirname "$(dirname "$(dirname "$(realpath "$0")")")")"
results="$(mktemp -d "${TMPDIR:-/var/tmp}/channel-catalogue-projection.XXXXXXXX")"
trap 'rm -rf "$results"' EXIT
export TMPDIR="$results"
# Never inherit deployment database/config settings into the owned test server.
while IFS= read -r name; do
    unset "$name"
done < <(compgen -v JELLYFIN_ || :)

# Build the real server (and test hosts) first so a compile failure is reported as such.
if ! dotnet build "$root/Jellyfin.Server/Jellyfin.Server.csproj" --verbosity quiet >"$results/build.log" 2>&1; then
    tail -60 "$results/build.log"
    exit 1
fi

# run_tests <project> <filter> <expected-count> <label> [required test-name ...]
run_tests() {
    local project="$1" filter="$2" expected="$3" label="$4"
    shift 4
    if ! dotnet test "$root/tests/$project/$project.csproj" \
        --filter "$filter" --verbosity quiet \
        --logger "trx;LogFileName=$label.trx" --results-directory "$results" \
        >"$results/$label.log" 2>&1; then
        tail -100 "$results/$label.log"
        return 1
    fi
    python3 -I - "$results/$label.trx" "$expected" "$label" "$@" <<'PY'
import sys
import xml.etree.ElementTree as ET

path, expected, label, required = sys.argv[1], int(sys.argv[2]), sys.argv[3], sys.argv[4:]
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
names = {r.get("testName", "").rsplit(".", 1)[-1] for r in results}
missing = [n for n in required if n not in names]
assert not missing, (label, "required regression cases did not execute", missing)
print(f"{label}: passed={expected}, failed=0, skipped=0 (strict TRX accounting; required={len(required)})")
PY
}

run_tests Jellyfin.Server.Integration.Tests \
    'FullyQualifiedName~ChannelCatalogueProjectionServerTests' 4 projection-server \
    UnknownTitlesSearchableWhileBrowseFilteredOnCacheMissHitAndInvalidation \
    PerUserFilteringNeverDeletesAnotherUsersCatalogueRecords \
    CanonicalRemovalIsDeliberateAndScopedToSyncedSnapshots \
    NonOptInChannelKeepsAuthoritativeFolderSemantics
run_tests Jellyfin.LiveTv.Tests \
    'FullyQualifiedName~ChannelPartialRefreshBoundsTests|FullyQualifiedName~ChannelManagerRefreshTests' \
    19 channel-manager
run_tests Jellyfin.Server.Integration.Tests \
    'FullyQualifiedName~ChannelPartialRefreshServerTests' 1 partial-refresh-server \
    LatestHttpAndTargetedService_PreserveNonPageMoviesEpisodesAndPersistedUserData
printf '%s\n' 'PASS: canonical catalogue persisted + searchable; browse projection filtered on miss/hit/invalidation, per user, non-destructive; deliberate canonical removal; legacy channels and refresh/hierarchy suites unchanged'
