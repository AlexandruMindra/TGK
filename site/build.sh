#!/usr/bin/env bash
# Builds the TGK website (tgk.aptsolutions.ro) into dist/site and dist/site.tar.gz: the pages in site/ plus the
# app icon and screenshots, which stay in assets/ and docs/images/ (one copy in the repo). See site/README.md.
set -euo pipefail
cd "$(dirname "$0")/.."
out=dist/site
rm -rf "$out"
mkdir -p "$out/img"
cp site/index.html site/style.css site/app.js "$out/"
cp assets/icon.png "$out/img/icon.png"
for shot in home files host-options local-vault; do
  cp "docs/images/$shot.png" "$out/img/$shot.png"
done
tar -C "$out" -czf dist/site.tar.gz .
echo "Built $out ($(du -sh "$out" | cut -f1)) and dist/site.tar.gz"
