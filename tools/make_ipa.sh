#!/bin/zsh
# Compiles Unity's exported Xcode project into an IPA for a signing tool like Sideloadly or Sideport (which signs it).
# Usage: make_ipa.sh <xcode project dir> <derived data dir> <output.ipa>
set -euo pipefail

export DEVELOPER_DIR=/Applications/Xcode.app/Contents/Developer  # works even if xcode-select points at the command line tools
XCODE_PROJ=${1:A}
DERIVED=${2:A}
OUT=${3:A}
STAGE=$DERIVED-ipa

# Xcode 15's linker can't link game code over 128 MB ("B/BL out of range"): it doesn't add the jump stubs newer
# versions do. Compiling the game code for size instead of speed keeps it under that (Silksong 1.1 with the mod
# loader's hook points: 153 MB at -O3, 137 MB at -Os).
if [[ $(xcodebuild -version | head -1) == "Xcode 15."* ]]; then
  PBX="$XCODE_PROJ/Unity-iPhone.xcodeproj/project.pbxproj"
  sed -i '' -e 's/ --compiler-flags=-O[sz] / /' \
    -e 's/--configuration=\\"$IL2CPP_CONFIG\\" /--configuration=\\"$IL2CPP_CONFIG\\" --compiler-flags=-Oz /' "$PBX"
  grep -q -- '--compiler-flags=-Oz' "$PBX" || { echo "Couldn't set the game code to compile for size (needed with Xcode 15)"; exit 1; }
fi

set +e
xcodebuild \
  -project "$XCODE_PROJ/Unity-iPhone.xcodeproj" \
  -scheme Unity-iPhone \
  -configuration Release \
  -sdk iphoneos \
  -destination 'generic/platform=iOS' \
  -derivedDataPath "$DERIVED" \
  CODE_SIGNING_ALLOWED=NO CODE_SIGNING_REQUIRED=NO CODE_SIGN_IDENTITY="" \
  build | grep -E "error:|^ld: |\*\* BUILD"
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
