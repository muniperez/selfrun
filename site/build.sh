#!/usr/bin/env bash
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
output=${1:?Usage: site/build.sh NEW_OUTPUT_DIRECTORY}

mkdir -p "$(dirname "$output")"
mkdir "$output"
install -m 644 "$root/site/public/"{index.html,downloads.html,seed.html,seed.css,seed-connection.mjs,seed-page.mjs,styles.css,mark.svg} "$output/"
install -m 644 "$root/site/public/"{seed-catalog.mjs,provider-catalog.json} "$output/"
mkdir "$output/media"
install -m 644 "$root/docs/assets/screenshots/console.png" "$output/media/"
