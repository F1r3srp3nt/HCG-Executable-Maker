#!/bin/bash
# HCG LifeOS through Executable Maker's macOS route, on your own Mac (read this before running it).
#
#   bash verify-lifeos-macos-route.sh <your hcg-lifeos clone> [path to "HCG Executable Maker.app"]
#
# What it does, in order:
#   1. Source: fetches origin/main in your clone and exports that commit with `git archive` into a new folder under
#      ~/HCG-LifeOS-validation/<time>/. Your working tree, branches and local changes are not touched.
#   2. Inspect (Maker's own --xcode-mac, the same inspection and routes as New Build): the macOS route is offered and
#      uses App/LifeOS.xcodeproj; scheme "LifeOS Release" → target "LifeOS Release" (HCG LifeOS.app); scheme "LifeOS" →
#      the Founder Beta target "LifeOS" (LifeOS.app).
#   3. Builds both editions for Apple silicon (arm64, Release configuration) into that folder and checks each app's
#      name, bundle ID and architecture. Nothing is installed, copied to /Applications, notarized or published.
#   4. Your data: lists both editions' sandbox containers (~/Library/Containers/<bundle ID>) and copies each one that
#      exists into the validation folder before anything is opened.
#   5. Nothing is launched. A Release candidate (com.hakmicapitalgroup.lifeos.release) opened from a build folder would
#      run in the installed HCG LifeOS's data container, so this script never opens it; neither is the Founder Beta
#      (com.hakmicapitalgroup.lifeos) opened. Launch qualification follows the HCG LifeOS repository's own procedure.
set -uo pipefail

REPO="${1:-}"
MAKER_APP="${2:-/Applications/HCG Executable Maker.app}"
MAKER="$MAKER_APP/Contents/MacOS/HCGExecutableMaker"
RELEASE_ID=com.hakmicapitalgroup.lifeos.release
FOUNDER_ID=com.hakmicapitalgroup.lifeos

if [ -z "$REPO" ] || [ ! -d "$REPO/.git" ]; then echo "Usage: bash $0 <hcg-lifeos clone> [HCG Executable Maker.app]"; exit 2; fi
if [ ! -x "$MAKER" ]; then echo "HCG Executable Maker not found at $MAKER_APP (pass its path as the second argument)."; exit 2; fi
[ "$(uname -m)" = arm64 ] || echo "Note: this Mac is $(uname -m); the arm64 build is checked but cannot be launched here."

STAMP="$(date +%Y%m%d-%H%M%S)"
OUT="$HOME/HCG-LifeOS-validation/$STAMP"
mkdir -p "$OUT"
exec > >(tee "$OUT/validation.log") 2>&1
FAILED=0
ok()   { echo "✓ $*"; }
bad()  { echo "✗ $*"; FAILED=$((FAILED + 1)); }
need() { if grep -F -- "$2" "$3" >/dev/null; then ok "$1"; else bad "$1 (expected: $2)"; fi; }

echo "== HCG LifeOS macOS route check — $STAMP"
echo "Output folder: $OUT"
sw_vers | tr '\n' ' '; echo; xcodebuild -version 2>/dev/null | head -1

# 1. Source: origin/main, exported (the clone's working tree is not changed).
git -C "$REPO" fetch --quiet origin main || { echo "git fetch failed (network or credentials)."; exit 1; }
COMMIT="$(git -C "$REPO" rev-parse origin/main)"
SRC="$OUT/hcg-lifeos-${COMMIT:0:7}"
mkdir -p "$SRC" && git -C "$REPO" archive "$COMMIT" | tar -x -C "$SRC"
echo "LifeOS source: origin/main $COMMIT ($(git -C "$REPO" log -1 --format=%cI "$COMMIT")) → $SRC"

# 2. Inspection and scheme → target, through Maker.
"$MAKER" --xcode-mac "$SRC" --inspect-only > "$OUT/inspect.txt" 2>&1
head -1 "$OUT/inspect.txt"
need "The iPhone Companion still leads (iOS route, Mobile Build Studio)" "iOS application" "$OUT/inspect.txt"
need "The macOS route is offered" "Build route: macOS app (.app, Xcode)" "$OUT/inspect.txt"
need "It uses App/LifeOS.xcodeproj" "Xcode project App/LifeOS.xcodeproj" "$OUT/inspect.txt"
if grep -F "Projects found: 0" "$OUT/inspect.txt" >/dev/null; then bad "No “Projects found: 0”"; else ok "No “Projects found: 0”"; fi
for pair in "LifeOS Release|LifeOS Release|HCG LifeOS.app" "LifeOS|LifeOS|LifeOS.app"; do
  IFS='|' read -r scheme target product <<< "$pair"
  f="$OUT/inspect-$(echo "$scheme" | tr ' ' '-').txt"
  "$MAKER" --xcode-mac "$SRC" --project App/LifeOS.xcodeproj --scheme "$scheme" --inspect-only > "$f" 2>&1
  need "Scheme “$scheme” selects target “$target” → $product" "app target $target → $product · scheme $scheme" "$f"
done

# 3. Build both editions (arm64, Release), then check name, bundle ID and architecture with Apple's tools.
build() { # scheme out-subfolder expected-app expected-id
  echo "== Building scheme “$1” (Release, arm64)…"
  "$MAKER" --xcode-mac "$SRC" --project App/LifeOS.xcodeproj --scheme "$1" --configuration Release --arch arm64 \
    --formats app,zip --out "$OUT/$2" --trust > "$OUT/build-$2.txt" 2>&1
  grep -E "^(Result|Artifact|Build log|Release Passport):" "$OUT/build-$2.txt"
  local app; app="$(find "$OUT/$2" -maxdepth 4 -type d -name "$3" | head -1)"
  if [ -z "$app" ]; then bad "“$1” produced $3"; return; fi
  ok "“$1” produced $app"
  local id; id="$(/usr/libexec/PlistBuddy -c 'Print :CFBundleIdentifier' "$app/Contents/Info.plist" 2>/dev/null)"
  [ "$id" = "$4" ] && ok "bundle ID $id" || bad "bundle ID $id (expected $4)"
  local exe; exe="$app/Contents/MacOS/$(/usr/libexec/PlistBuddy -c 'Print :CFBundleExecutable' "$app/Contents/Info.plist")"
  local archs; archs="$(lipo -archs "$exe" 2>/dev/null)"
  [ "$archs" = arm64 ] && ok "architecture $archs" || bad "architecture $archs (expected arm64)"
  codesign --verify --deep --strict "$app" 2>/dev/null && ok "codesign --verify passes" || bad "codesign --verify"
  echo "   display name: $(/usr/libexec/PlistBuddy -c 'Print :CFBundleDisplayName' "$app/Contents/Info.plist" 2>/dev/null) · version $(/usr/libexec/PlistBuddy -c 'Print :CFBundleShortVersionString' "$app/Contents/Info.plist" 2>/dev/null)"
  eval "$5=\"\$app\""
}
RELEASE_APP=""; FOUNDER_APP=""
build "LifeOS Release" release "HCG LifeOS.app" "$RELEASE_ID" RELEASE_APP
build "LifeOS" founder "LifeOS.app" "$FOUNDER_ID" FOUNDER_APP
echo "Founder Beta build (not opened by this script): ${FOUNDER_APP:-none}"

# 4. Your data: each edition has its own sandbox container; copy any that exist before anything is opened.
echo "== Your LifeOS data (sandbox containers, one per bundle ID)"
for id in "$RELEASE_ID" "$FOUNDER_ID"; do
  c="$HOME/Library/Containers/$id"
  if [ -d "$c" ]; then
    store="$c/Data/Library/Application Support/HCG LifeOS/lifeos.json"
    echo "  $id: $c$( [ -f "$store" ] && echo " · lifeos.json $(stat -f '%z bytes, modified %Sm' "$store")")"
    if ditto "$c" "$OUT/container-backup/$id" 2>/dev/null; then ok "copied to $OUT/container-backup/$id"
    else bad "could not copy $c (macOS may need Terminal to have Full Disk Access)"; fi
  else
    echo "  $id: no container yet (that edition has not been run on this Mac)"
  fi
done
echo "  Any LifeOS running now:"; pgrep -fl "LifeOS.app/Contents/MacOS/" || echo "  (none)"

# 5. Not launched. A Release candidate opened from a build folder runs as com.hakmicapitalgroup.lifeos.release, in the
#    same container as an installed HCG LifeOS, so it would read and migrate that data. This script opens neither edition.
echo "== Launch: not done by this script"
echo "  Built (not opened): HCG LifeOS ${RELEASE_APP:-none} · Founder Beta ${FOUNDER_APP:-none}"
[ -d "$HOME/Library/Containers/$RELEASE_ID" ] && echo "  $RELEASE_ID has a container on this Mac: opening this build would use that data."
echo "  Launch qualification follows the HCG LifeOS repository's own procedure."

echo
[ "$FAILED" -eq 0 ] && echo "ALL CHECKS PASSED" || echo "$FAILED CHECK(S) FAILED"
echo "Log: $OUT/validation.log"
exit "$FAILED"
