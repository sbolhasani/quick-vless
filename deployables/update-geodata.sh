#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "${BASH_SOURCE[0]}")"
command -v python3 >/dev/null || { echo "GeoData requires python3" >&2; exit 1; }
command -v flock >/dev/null || { echo "GeoData requires flock" >&2; exit 1; }
mkdir -p data/geodata
exec 9>data/geodata/.download.lock
flock -n 9 || exit 0
python3 geodata-stage.py
