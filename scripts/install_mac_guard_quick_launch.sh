#!/usr/bin/env bash
set -euo pipefail

project_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
app="$project_dir/.guard-build/HomeSentinelGuard.app"
installed_app="$HOME/Applications/HomeSentinel Guard.app"
agent="$HOME/Library/LaunchAgents/local.homesentinel.guard.startup.plist"
support_dir="$HOME/Library/Application Support/HomeSentinel Guard"
label="local.homesentinel.guard.startup"

"$project_dir/scripts/build_mac_guard.sh"
mkdir -p "$HOME/Applications" "$HOME/Library/LaunchAgents" "$support_dir"
chmod 700 "$support_dir"
if [[ -L "$installed_app" ]]; then
  if [[ "$(readlink "$installed_app")" != "$app" ]]; then
    echo "Refusing to replace a shortcut pointing elsewhere: $installed_app" >&2
    exit 1
  fi
  rm "$installed_app"
elif [[ -e "$installed_app" ]]; then
  existing_id=$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$installed_app/Contents/Info.plist" 2>/dev/null || true)
  if [[ "$existing_id" != "local.homesentinel.guard" ]]; then
    echo "Refusing to replace an unrelated application: $installed_app" >&2
    exit 1
  fi
fi
/usr/bin/ditto "$app" "$installed_app"

python3 - "$project_dir/.env" "$support_dir/mail-bootstrap.json" <<'PY'
import json
import os
import sys
from pathlib import Path

source, destination = map(Path, sys.argv[1:])
if source.exists() and not destination.exists():
    values = dict(line.split("=", 1) for line in source.read_text().splitlines() if "=" in line and not line.startswith("#"))
    sender = values.get("GUARD_SMTP_USER", "").strip()
    password = values.get("GUARD_SMTP_PASSWORD", "").strip()
    recipients = [value.strip() for value in values.get("GUARD_DEFAULT_RECIPIENT", sender).split(",") if value.strip()]
    if sender and password and recipients:
        temporary = destination.with_suffix(".tmp")
        fd = os.open(temporary, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
        with os.fdopen(fd, "w") as output:
            json.dump({"sender": sender, "recipients": recipients, "appPassword": password}, output)
        os.replace(temporary, destination)
PY

startup="$support_dir/start-at-login.sh"
cp "$project_dir/scripts/start_mac_guard_at_login.sh" "$startup"
chmod 700 "$startup"
python3 - "$agent" "$startup" "$support_dir/startup.log" <<'PY'
import plistlib
import sys
from pathlib import Path

agent, startup, log = sys.argv[1:]
payload = {
    "Label": "local.homesentinel.guard.startup",
    "ProgramArguments": ["/bin/bash", startup],
    "RunAtLoad": True,
    "StandardOutPath": log,
    "StandardErrorPath": log,
}
with Path(agent).open("wb") as output:
    plistlib.dump(payload, output)
PY
chmod 644 "$agent"
plutil -lint "$agent"

domain="gui/$(id -u)"
if launchctl print "$domain/$label" >/dev/null 2>&1; then
  launchctl bootout "$domain/$label"
fi
launchctl bootstrap "$domain" "$agent"
echo "Quick launch: $installed_app"
echo "Starts at Mac login: $agent"
