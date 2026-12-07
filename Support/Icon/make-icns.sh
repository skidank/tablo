#!/bin/sh
# Regenerate Support/AppIcon.icns from Support/Icon/AppIcon.svg.
# Needs rsvg-convert (brew install librsvg) and macOS iconutil.
set -eu
cd "$(dirname "$0")"
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
set_dir=$tmp/AppIcon.iconset
mkdir -p "$set_dir"
for s in 16 32 128 256 512; do
  rsvg-convert -w $s        AppIcon.svg -o "$set_dir/icon_${s}x${s}.png"
  rsvg-convert -w $((s*2))  AppIcon.svg -o "$set_dir/icon_${s}x${s}@2x.png"
done
iconutil -c icns "$set_dir" -o ../AppIcon.icns
echo "wrote Support/AppIcon.icns"
