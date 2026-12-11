#!/usr/bin/env bash
# Stages the GitHub Pages site for Jekyll: site/ plus docs/*.md and CHANGELOG.md (as changelog.md),
# so the docs are written once and read the same on GitHub and on the site.
#
#   eng/stage-site.sh [out-dir] [baseurl]
#
# out-dir defaults to _site_src; baseurl (such as /Majorsilence.AppleTools) is added to its
# _config.yml when given. .github/workflows/pages.yml runs it before the Jekyll build.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
out=${1:-_site_src}
baseurl=${2:-}

rm -rf "$out"
mkdir -p "$out/docs"
cp -R "$root/site/." "$out/"
cp "$root"/docs/*.md "$out/docs/"
cp "$root/CHANGELOG.md" "$out/changelog.md"

if [ -n "$baseurl" ]; then
  printf '\nbaseurl: "%s"\n' "$baseurl" >> "$out/_config.yml"
fi

echo "Staged site in $out"
