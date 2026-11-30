#!/usr/bin/env bash
set -euo pipefail

repo="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/../.." && pwd)"
source_dir="${1:-/run/media/pat/store/bk/_emu/_COMMODORE}"
cache_dir="${D64E_AUDIT_CACHE:-$HOME/.cache/d64-listings}"
report="$cache_dir/archive-audit.csv"
failed_dir="$cache_dir/failed-archives"

mkdir -p "$cache_dir" "$cache_dir/audit-tmp" "$failed_dir"

for tool in tar gzip unzip 7z unar lha arj; do
  if ! command -v "$tool" >/dev/null 2>&1; then
    echo "required archive tool not found: $tool" >&2
    exit 1
  fi
done

# Build with the normal TMPDIR so MSBuild/NuGet scratch files do not pollute audit-tmp.
dotnet build "$repo/research/printdirs/archive-audit/ArchiveAudit.csproj" -c Release

export TMPDIR="$cache_dir/audit-tmp"
dotnet "$repo/research/printdirs/archive-audit/bin/Release/net10.0/archive-audit.dll" \
  "$source_dir" "$report" --failed-dir "$failed_dir"
python3 "$repo/research/printdirs/load_archive_audit.py" "$report" "$source_dir"
