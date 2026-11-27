#!/usr/bin/env bash
# The zig the workflows set up must be the upstream release of the pinned Vezel.Zig.Toolsets
# package (src/Majorsilence.AppleTools.Package/build/AppleToolsZigVersion.props), e.g. 0.17.0.1
# -> 0.17.0, so the stubs CI checks are generated with the zig builds use.
set -euo pipefail
cd "$(dirname "$0")/.."
pin=$(sed -n 's:.*<AppleToolsZigVersion[^>]*>\([0-9.]*\)</AppleToolsZigVersion>.*:\1:p' src/Majorsilence.AppleTools.Package/build/AppleToolsZigVersion.props)
upstream=$(echo "$pin" | cut -d. -f1-3)
ci=$(sed -n "s/^  ZIG_VERSION: *//p" .github/workflows/ci.yml)
echo "pin $pin (zig $upstream); ci.yml ZIG_VERSION $ci"
[ "$ci" = "$upstream" ] || { echo "ci.yml ZIG_VERSION ($ci) does not match the pinned zig ($upstream)" >&2; exit 1; }
