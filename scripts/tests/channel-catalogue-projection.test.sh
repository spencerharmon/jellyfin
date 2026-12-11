#!/usr/bin/env bash
# Owned Jellyfin HTTP/SQLite rig + real ChannelManager tests. No production endpoint.
# Builds the candidate server, runs the named catalogue/projection regression cases and the
# existing channel refresh/hierarchy suites, and requires exact non-zero TRX accounting.
set -euo pipefail
root="$(dirname "$(dirname "$(dirname "$(realpath "$0")")")")"
results="$(mktemp -d "${TMPDIR:-/var/tmp}/channel-catalogue-projection.XXXXXXXX")"
trap 'rm -rf "$results"' EXIT
export TMPDIR="$results"
# Never inherit deployment database/config settings into the owned test server.
while IFS= read -r name; do
    unset "$name"
done < <(compgen -v JELLYFIN_ || :)

run_tests() {
    local project="$1" filter="$2" label="$3" expected="$4"
    shift 4
    if ! dotnet test "$root/tests/$project/$project.csproj" \
        --filter "$filter" --verbosity quiet \
        --logger "trx;LogFileName=$label.trx" --results-directory "$results" \
        >"$results/$label.log" 2>&1; then
        tail -150 "$results/$label.log"
        return 1
    fi
    python3 -I - "$results/$label.trx" "$expected" "$label" "$@" <<'PY'
import sys
import xml.etree.ElementTree as ET

path, expected, label, names = sys.argv[1], int(sys.argv[2]), sys.argv[3], sys.argv[4:]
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
ran = sorted(r.get("testName", "").split("(")[0].rsplit(".", 1)[-1] for r in results)
missing = [n for n in names if n not in ran]
assert not missing, (label, "named regression cases did not execute", missing, ran)
for name in names:
    print(f"  ran+passed: {name}")
print(f"{label}: passed={expected}, failed=0, skipped=0 (strict TRX accounting)")
PY
}

catalogue_cases=(
    UnknownTitles_AreSearchVisible_ButAbsentFromFilteredBrowse_OnCacheMissAndRepeatedCacheHits
    PerUserFilter_ChangingAViewNeverDeletesAnotherUsersCatalogueRecords
    ColdAndInvalidatedCache_RebuildProjectionWithoutDeletion_AndCanonicalWarmupKeepsStableIds
    SeriesSeasonEpisodeHierarchy_IsCanonical_AndFolderBrowseIsFiltered
    TrueCanonicalRemoval_IsDeliberate_RemovesRecordsSearchAndCachedBrowse
    NonOptingInChannel_RetainsLegacyAuthoritativeBrowseSemantics
)
# Existing channel refresh/hierarchy manager suites (targeted refresh, latest bounds,
# authoritative folder pruning) must stay green.
run_tests Jellyfin.LiveTv.Tests \
    'FullyQualifiedName~ChannelPartialRefreshBoundsTests|FullyQualifiedName~ChannelManagerRefreshTests' \
    manager 19
run_tests Jellyfin.Server.Integration.Tests \
    'FullyQualifiedName~ChannelCatalogueProjectionServerTests|FullyQualifiedName~ChannelPartialRefreshServerTests' \
    owned-server 7 "${catalogue_cases[@]}" \
    LatestHttpAndTargetedService_PreserveNonPageMoviesEpisodesAndPersistedUserData
printf '%s\n' 'PASS: canonical catalogue sync separated from non-destructive per-user browse projection (owned server)'
