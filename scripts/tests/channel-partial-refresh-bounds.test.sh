#!/usr/bin/env bash
# Real manager tests AND an owned TestServer/SQLite rig. Never targets a live server.
set -euo pipefail
root="$(realpath "$(dirname "$0")/../..")"
results="$(mktemp -d "${TMPDIR:-/var/tmp}/channel-partial-refresh.XXXXXXXX")"
trap 'rm -rf "$results"' EXIT
# JellyfinApplicationFactory places its database/config below Path.GetTempPath().
# Scope that too so the trap tears down the entire owned server rig.
export TMPDIR="$results"
export DOTNET_CLI_TELEMETRY_OPTOUT=1

dotnet test "$root/tests/Jellyfin.LiveTv.Tests/Jellyfin.LiveTv.Tests.csproj" \
    --filter 'FullyQualifiedName~ChannelPartialRefreshBoundsTests|FullyQualifiedName~ChannelManagerRefreshTests' \
    --logger 'console;verbosity=normal' --logger 'trx;LogFileName=manager.trx' \
    --results-directory "$results"
python3 "$root/scripts/tests/assert-channel-test-results.py" "$results/manager.trx" 19

dotnet test "$root/tests/Jellyfin.Server.Integration.Tests/Jellyfin.Server.Integration.Tests.csproj" \
    --filter 'FullyQualifiedName~ChannelPartialRefreshBoundsTests' \
    --logger 'console;verbosity=normal' --logger 'trx;LogFileName=server.trx' \
    --results-directory "$results"
python3 "$root/scripts/tests/assert-channel-test-results.py" "$results/server.trx" 1
printf 'PASS: channel partial refresh bounds (manager + isolated server; zero skips)\n'
