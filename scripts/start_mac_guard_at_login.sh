#!/usr/bin/env bash
set -u

app="$HOME/Applications/HomeSentinel Guard.app"
if [[ -d "$app" ]]; then
  /usr/bin/open "$app"
else
  echo "Mac guard app is missing from Applications; run the quick-launch installer."
fi
