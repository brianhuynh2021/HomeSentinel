#!/usr/bin/env bash
set -euo pipefail
project_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
bundle="$project_dir/.guard-build/HomeSentinelGuard.app"
mkdir -p "$bundle/Contents/MacOS"
mkdir -p "$bundle/Contents/Resources"
cp "$project_dir/mac-guard/Info.plist" "$bundle/Contents/Info.plist"
icon_tmp="$(mktemp -d "$project_dir/.guard-build/HomeSentinel.XXXXXX")"
iconset="$icon_tmp/HomeSentinel.iconset"
mkdir -p "$iconset"
trap 'rm -r "$icon_tmp"' EXIT
for size in 16 32 128 256 512; do
  sips -s format png -z "$size" "$size" "$project_dir/wwwroot/icons/icon.svg" --out "$iconset/icon_${size}x${size}.png" >/dev/null
  double=$((size * 2))
  sips -s format png -z "$double" "$double" "$project_dir/wwwroot/icons/icon.svg" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$bundle/Contents/Resources/HomeSentinel.icns"
xcrun swiftc "$project_dir/mac-guard/GuardArchive.swift" "$project_dir/mac-guard/GuardLink.swift" "$project_dir/mac-guard/HomeSentinelGuard.swift" "$project_dir/mac-guard/GuardMail.swift" "$project_dir/mac-guard/GuardSchedule.swift" "$project_dir/mac-guard/GuardZone.swift" "$project_dir/mac-guard/GuardMailStatus.swift" "$project_dir/mac-guard/GuardPersonAlarm.swift" -framework AppKit -framework AVFoundation -framework CoreImage -framework Security -framework Vision -o "$bundle/Contents/MacOS/HomeSentinelGuard"
echo "Built $bundle"
