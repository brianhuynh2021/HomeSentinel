#!/usr/bin/env bash
set -euo pipefail

project_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
"$project_dir/scripts/build_mac_guard.sh"
mkdir -p "$project_dir/dist"
staging="$(mktemp -d "$project_dir/.guard-build/dmg.XXXXXX")"
trap 'rm -r "$staging"' EXIT
/usr/bin/ditto "$project_dir/.guard-build/HomeSentinelGuard.app" "$staging/HomeSentinel Guard.app"
ln -s /Applications "$staging/Applications"
cat > "$staging/ĐỌC TRƯỚC KHI DÙNG.txt" <<'TEXT'
HomeSentinel Guard cho Mac

Kéo HomeSentinel Guard.app vào Applications, rồi mở ứng dụng.
Trong ứng dụng, chọn Cài Gmail: nhập Gmail gửi, 1–5 email nhận và App Password.
App Password được lưu trong Keychain của Mac. Không cần mở web hoặc Docker.
Chọn Gửi email thử để kiểm tra cấu hình trước khi bật canh phòng.

Ứng dụng này được tạo cục bộ, chưa ký Developer ID hoặc công chứng bởi Apple.
TEXT
output="$project_dir/dist/HomeSentinel-Guard-macOS-$(uname -m).dmg"
/usr/bin/hdiutil create -quiet -volname "HomeSentinel Guard" -srcfolder "$staging" -format UDZO -fs HFS+ -ov "$output"
/usr/bin/hdiutil verify "$output" >/dev/null
echo "Built $output"
