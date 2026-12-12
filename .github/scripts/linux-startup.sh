#!/usr/bin/env bash
# Run inside a private X server so only this application can satisfy the window check.
set -euo pipefail
executable=$(realpath "$1")
profile=$(mktemp -d)
export XDG_CONFIG_HOME="$profile/config" XDG_DATA_HOME="$profile/data" XDG_CACHE_HOME="$profile/cache"
mkdir -p "$XDG_CONFIG_HOME" "$XDG_DATA_HOME" "$XDG_CACHE_HOME"
"$executable" &
pid=$!
cleanup() {
    kill "$pid" 2>/dev/null || true
    wait "$pid" 2>/dev/null || true
}
trap cleanup EXIT
for _ in {1..100}; do
    kill -0 "$pid"
    if xwininfo -name Vesper 2>/dev/null | grep -q 'Map State: IsViewable'; then
        sleep 2
        kill -0 "$pid"
        xwininfo -name Vesper | grep 'Map State: IsViewable'
        exit 0
    fi
    sleep 0.2
done
echo 'Vesper did not show its main window.' >&2
exit 1
