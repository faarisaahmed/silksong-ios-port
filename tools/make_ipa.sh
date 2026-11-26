#!/bin/zsh
# Compiles Unity's exported Xcode project into an IPA for a signing tool like Sideloadly or Sideport (which signs it).
# Usage: make_ipa.sh <xcode project dir> <derived data dir> <output.ipa>
set -euo pipefail

export DEVELOPER_DIR=/Applications/Xcode.app/Contents/Developer  # works even if xcode-select points at the command line tools
XCODE_PROJ=${1:A}
DERIVED=${2:A}
OUT=${3:A}
STAGE=$DERIVED-ipa

set +e
xcodebuild \
  -project "$XCODE_PROJ/Unity-iPhone.xcodeproj" \
  -scheme Unity-iPhone \
  -configuration Release \
  -sdk iphoneos \
  -destination 'generic/platform=iOS' \
  -derivedDataPath "$DERIVED" \
  CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO CODE_SIGN_IDENTITY="" \
  build | grep -E "error:|\*\* BUILD"
XCODE_STATUS=${pipestatus[1]}
set -e
(( XCODE_STATUS == 0 )) || { echo "Xcode build failed"; exit 1; }

APP=$(find "$DERIVED/Build/Products" -maxdepth 2 -name "*.app" -type d | head -1)
[[ -d "$APP" ]] || { echo "No .app produced"; exit 1; }

rm -rf "$STAGE" && mkdir -p "$STAGE/Payload"
# Moved, not copied: the app is about 2 GB and the derived data is deleted after this anyway.
mv "$APP" "$STAGE/Payload/"
# The executable carries the entitlements it asks for (tools/entitlements.plist); the signing tool keeps them and
# enables what they need on the app ID. Ad-hoc only: the tool signs it for real.
EXE=$(/usr/libexec/PlistBuddy -c "Print :CFBundleExecutable" "$STAGE/Payload/${APP:t}/Info.plist")
codesign -f -s - --entitlements "${0:A:h}/entitlements.plist" "$STAGE/Payload/${APP:t}/$EXE"
rm -f "$OUT"
(cd "$STAGE" && zip -qry "$OUT" Payload)
rm -rf "$STAGE"
unzip -tq "$OUT" >/dev/null || { echo "The IPA came out corrupted"; exit 1; }
echo "IPA: $OUT ($(du -h "$OUT" | cut -f1))"
