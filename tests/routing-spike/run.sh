#!/usr/bin/env bash
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
work="$(mktemp -d)"
container=""
cleanup() {
    if [[ -n "$container" ]]; then docker rm -f "$container" >/dev/null 2>&1 || true; fi
    rm -rf "$work"
}
trap cleanup EXIT
image=teddysun/xray:26.11.9
docker pull "$image"
docker buildx imagetools inspect "$image"
docker image inspect --format '{{json .RepoDigests}}' "$image"
container="$(docker create "$image")"
docker cp "$container:/usr/bin/xray" "$work/xray"
chmod +x "$work/xray"
"$work/xray" version | tee "$work/version"
grep -Eq '^Xray 26\.11\.9([[:space:]]|$)' "$work/version"
git clone --quiet --depth 1 --branch v26.11.9 https://github.com/XTLS/Xray-core.git "$work/core"
git -C "$work/core" rev-parse HEAD
cd "$work/core"
go run "$root/tests/routing-spike/probe.go" "$work/xray"
