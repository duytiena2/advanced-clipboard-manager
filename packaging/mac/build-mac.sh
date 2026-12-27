#!/usr/bin/env bash
set -euo pipefail

ARCH="${1:-osx-arm64}"
VERSION="${2:-0.1.0}"
APP_NAME="Advanced Clipboard Manager"
BUNDLE_DIR="dist/$ARCH/$APP_NAME.app"
SIGN_IDENTITY="${MACOS_SIGN_IDENTITY:--}"

echo "==> Building $APP_NAME for $ARCH (v$VERSION)"

# IncludeNativeLibrariesForSelfExtract ensures Avalonia/SkiaSharp/HarfBuzzSharp native dylibs are embedded
# (and any remaining loose .dylib files are copied into Contents/MacOS as well).
dotnet publish src/ClipboardManager.Mac -c Release -r "$ARCH" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none \
  -p:Version="$VERSION" -o "publish/$ARCH"

rm -rf "$BUNDLE_DIR"
mkdir -p "$BUNDLE_DIR/Contents/MacOS"
mkdir -p "$BUNDLE_DIR/Contents/Resources"

cp "publish/$ARCH/ClipboardManager" "$BUNDLE_DIR/Contents/MacOS/"
# Copy any non-bundled native libraries if present
find "publish/$ARCH" -maxdepth 1 -name '*.dylib' -exec cp {} "$BUNDLE_DIR/Contents/MacOS/" \;
chmod +x "$BUNDLE_DIR/Contents/MacOS/ClipboardManager"
cp packaging/mac/Info.plist "$BUNDLE_DIR/Contents/"

# Replace version in Info.plist
if [[ "$OSTYPE" == "darwin"* ]]; then
  sed -i '' "s/0.1.0/$VERSION/g" "$BUNDLE_DIR/Contents/Info.plist"
else
  sed -i "s/0.1.0/$VERSION/g" "$BUNDLE_DIR/Contents/Info.plist"
fi

# Sign the bundle (Apple Silicon requires at least an ad-hoc signature to run without SIGKILL).
if command -v codesign &> /dev/null; then
  echo "==> Signing bundle with identity: $SIGN_IDENTITY"
  codesign --force --deep --sign "$SIGN_IDENTITY" "$BUNDLE_DIR"
fi

mkdir -p dist
(
  cd "dist/$ARCH"
  rm -f "../../dist/AdvancedClipboardManager-$ARCH.zip"
  zip -ry "../../dist/AdvancedClipboardManager-$ARCH.zip" "$APP_NAME.app"
)

if command -v hdiutil &> /dev/null; then
  echo "==> Creating .dmg installer"
  DMG_TEMP="dist/$ARCH/dmg_temp"
  rm -rf "$DMG_TEMP"
  mkdir -p "$DMG_TEMP"
  cp -R "$BUNDLE_DIR" "$DMG_TEMP/"
  ln -s /Applications "$DMG_TEMP/Applications"
  hdiutil create -volname "$APP_NAME" -srcfolder "$DMG_TEMP" -ov -format UDZO "dist/AdvancedClipboardManager-$ARCH.dmg"
  rm -rf "$DMG_TEMP"
  echo "==> Done: dist/AdvancedClipboardManager-$ARCH.dmg"
fi

echo "==> Done: dist/AdvancedClipboardManager-$ARCH.zip"
