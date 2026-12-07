#!/usr/bin/env bash
# Build GitLabMR cho macOS (mặc định osx-arm64) – đóng gói GitLabMR.app, tự chứa .NET runtime.
#   ./build.sh               -> publish/osx-arm64/GitLabMR.app + publish/GitLabMR-osx-arm64.zip
#   ./build.sh osx-x64       -> bản cho Mac Intel
#   ./build.sh linux-x64     -> bản Linux (thư mục + zip)
set -euo pipefail

RID="${1:-osx-arm64}"
ROOT="$(cd "$(dirname "$0")" && pwd)"
# Kiểm tra ui.html trước (1 lỗi JS làm trắng cả app); không có node thì bỏ qua
if command -v node >/dev/null 2>&1; then node "$ROOT/scripts/check-ui.js"; else echo "(bỏ qua check-ui: không có node)"; fi
OUT="$ROOT/publish/$RID"
ZIP="$ROOT/publish/GitLabMR-$RID.zip"
# VERSION=1.6.0 ./build.sh  -> ép version (CI lấy từ tag); mặc định đọc trong csproj
VERSION="${VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/GitLabMR/GitLabMR.csproj")}"
VERSION="${VERSION#v}"

rm -rf "$OUT" "$ZIP"
dotnet publish "$ROOT/GitLabMR/GitLabMR.csproj" -c Release -r "$RID" --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile=true -p:DebugType=none -p:Version="$VERSION" -o "$OUT/bin"

if [[ "$RID" == osx-* ]]; then
  APP="$OUT/GitLabMR.app"
  mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
  cp -R "$OUT/bin/." "$APP/Contents/MacOS/"
  chmod +x "$APP/Contents/MacOS/GitLabMR"
  # Icon .icns từ assets/icon.png (sips + iconutil có sẵn trên macOS)
  if command -v iconutil >/dev/null 2>&1 && [[ -f "$ROOT/GitLabMR/assets/icon.png" ]]; then
    ICONSET="$OUT/AppIcon.iconset"
    mkdir -p "$ICONSET"
    for s in 16 32 128 256 512; do
      sips -z "$s" "$s" "$ROOT/GitLabMR/assets/icon.png" --out "$ICONSET/icon_${s}x${s}.png" >/dev/null
      sips -z "$((s * 2))" "$((s * 2))" "$ROOT/GitLabMR/assets/icon.png" --out "$ICONSET/icon_${s}x${s}@2x.png" >/dev/null
    done
    iconutil -c icns "$ICONSET" -o "$APP/Contents/Resources/AppIcon.icns"
    rm -rf "$ICONSET"
  fi
  cat > "$APP/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>GitLab MR</string>
  <key>CFBundleDisplayName</key><string>GitLab MR</string>
  <key>CFBundleIdentifier</key><string>com.haopv.gitlabmr</string>
  <key>CFBundleExecutable</key><string>GitLabMR</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleIconFile</key><string>AppIcon</string>
  <key>CFBundleShortVersionString</key><string>${VERSION}</string>
  <key>CFBundleVersion</key><string>${VERSION}</string>
  <key>LSMinimumSystemVersion</key><string>11.0</string>
  <key>NSHighResolutionCapable</key><true/>
</dict>
</plist>
EOF
  rm -rf "$OUT/bin"
  # Ký ad-hoc (bắt buộc với Apple Silicon); không có chứng chỉ Apple nên chưa notarize
  if command -v codesign >/dev/null 2>&1; then codesign --force --deep --sign - "$APP"; fi
  if command -v ditto >/dev/null 2>&1; then
    (cd "$OUT" && ditto -c -k --keepParent GitLabMR.app "$ZIP")
  else
    (cd "$OUT" && zip -qry "$ZIP" GitLabMR.app)
  fi
else
  (cd "$OUT/bin" && zip -qry "$ZIP" .)
fi

# PACK=1 ./build.sh osx-arm64 -> thêm gói Velopack ở publish/velopack-<rid>: GitLabMR-<rid>-Setup.pkg (bộ cài, tự cập nhật),
# feed releases.<rid>.json + .nupkg để app đã cài tự tải bản mới (giống Windows). Kênh = rid: Mac M1 và Mac Intel cập nhật riêng.
if [[ "${PACK:-}" == "1" && "$RID" == osx-* ]]; then
  VPK_VERSION="1.2.161"   # giữ trùng version gói Velopack trong GitLabMR.csproj
  TOOLS="$ROOT/publish/tools"
  if [[ ! -x "$TOOLS/vpk" ]]; then dotnet tool install vpk --version "$VPK_VERSION" --tool-path "$TOOLS"; fi
  REL="$ROOT/publish/velopack-$RID"
  rm -rf "$REL"
  # Giữ như bản zip cũ để cài đè / macOS nhận là cùng 1 app: GitLabMR.app, bundle id com.haopv.gitlabmr, Info.plist cũ
  ICNS="$OUT/GitLabMR.app/Contents/Resources/AppIcon.icns"
  if [[ -f "$ICNS" ]]; then
    "$TOOLS/vpk" pack --packId GitLabMR --packVersion "$VERSION" --packDir "$OUT/GitLabMR.app/Contents/MacOS" --mainExe GitLabMR       --packTitle "GitLabMR" --packAuthors "HaoPhamVan96" --plist "$OUT/GitLabMR.app/Contents/Info.plist" --icon "$ICNS"       --channel "$RID" --runtime "$RID" --delta None --outputDir "$REL"
  else
    "$TOOLS/vpk" pack --packId GitLabMR --packVersion "$VERSION" --packDir "$OUT/GitLabMR.app/Contents/MacOS" --mainExe GitLabMR       --packTitle "GitLabMR" --packAuthors "HaoPhamVan96" --plist "$OUT/GitLabMR.app/Contents/Info.plist"       --channel "$RID" --runtime "$RID" --delta None --outputDir "$REL"
  fi
  echo "Velopack -> $REL"
  ls -la "$REL"
fi

# File .dmg (chỉ macOS): mở ra kéo GitLabMR.app vào Applications.
# Có PACK=1 thì lấy .app trong gói Portable của Velopack (đã gắn bộ tự cập nhật), không thì lấy .app thường.
if [[ "$RID" == osx-* ]] && command -v hdiutil >/dev/null 2>&1; then
  DMG="$ROOT/publish/GitLabMR-$RID.dmg"
  STAGE="$OUT/dmg"
  rm -rf "$DMG" "$STAGE"
  mkdir -p "$STAGE"
  PORTABLE="$(ls "$ROOT/publish/velopack-$RID/"*-Portable.zip 2>/dev/null | head -n 1 || true)"
  if [[ "${PACK:-}" == "1" && -n "$PORTABLE" ]]; then
    ditto -x -k "$PORTABLE" "$STAGE"
  else
    ditto "$OUT/GitLabMR.app" "$STAGE/GitLabMR.app"
  fi
  ls -d "$STAGE"/*.app >/dev/null
  ln -s /Applications "$STAGE/Applications"
  hdiutil create -volname "GitLab MR" -srcfolder "$STAGE" -ov -format UDZO -fs HFS+ "$DMG"
  rm -rf "$STAGE"
  echo "Dmg -> $DMG"
fi

echo "OK -> $OUT"
echo "Zip -> $ZIP"
