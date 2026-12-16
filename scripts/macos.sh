#!/bin/bash
set -euo pipefail
cd "$(dirname "$0")/.."
[[ "$(uname -s)" == Darwin ]] || { echo "Run on macOS with Xcode Command Line Tools and .NET 10 SDK."; exit 1; }
host=$(uname -m)
target=${TARGET_ARCH:-$host}
case "$target" in
  arm64)
    arch=arm64
    rid=osx-arm64
    sops_hash=b97c0d434aab577dc40310e8d22ff9e45eef4c80638ab978daae9b4681c59286
    age_hash=4df1e454ac5385da12332df159e74c1c834cd59aac80dc084d0dcac3a9ce4876 ;;
  x86_64)
    arch=amd64
    rid=osx-x64
    sops_hash=42162d5cef10b74fcf80a045a70e658d7ce6e63d6ea1be6f347e44015714468d
    age_hash=1e85787809b37cd1917f67029f47f47ee9c9940545beb1f60e08ee5feac3fade ;;
  *) exit 1 ;;
esac
version=$(tr -d '\r\n' <scripts/package-version.txt)
dist="$PWD/bin/dist/$version"
mkdir -p "$dist"
work=$(mktemp -d "$PWD/bin/mac.XXXXXXXX")
app="$work/Skopka Studio.app"
bin="$app/Contents/MacOS"
resources="$app/Contents/Resources"
mkdir -p "$resources/Studio.iconset" "$work/tools"
fetch() {
  curl --proto '=https' --proto-redir '=https' -fsSL --retry 3 "$1" -o "$2"
  [[ "$(shasum -a 256 "$2" | cut -d ' ' -f1)" == "$3" ]] || { echo "SHA-256 mismatch: $2"; exit 1; }
}
fetch "https://github.com/getsops/sops/releases/download/v3.13.3/sops-v3.13.3.darwin.$arch" "$work/tools/sops" "$sops_hash"
fetch "https://github.com/FiloSottile/age/releases/download/v1.4.0/age-v1.4.0-darwin-$arch.tar.gz" "$work/age.tar.gz" "$age_hash"
tar -xzf "$work/age.tar.gz" -C "$work"
for tool in age age-keygen age-plugin-batchpass; do
  cp "$work/age/$tool" "$work/tools/"
done
chmod 755 "$work/tools/"*
export PATH="$work/tools:$PATH"
if [[ "$target" == "$host" ]]; then
  dotnet build tests/Skopka.Smoke.csproj -c Release -o "$work/tests"
  cp "$work/tools/"* "$work/tests/"
  # Keep Unix socket paths under Darwin's sockaddr_un limit.
  test_tmp=$(mktemp -d /tmp/skopka.XXXXXXXX)
  trap 'rmdir "$test_tmp" 2>/dev/null || true' EXIT
  TMPDIR="$test_tmp/" dotnet "$work/tests/Skopka.Smoke.dll"
fi
dotnet publish Skopka.Studio.csproj -c Release -r "$rid" --self-contained true -p:RuntimeFrameworkVersion="${STUDIO_MAC_RUNTIME:-10.0.16}" -p:Version="$version" -p:DebugType=None -o "$bin"
test -f "$bin/libstudio-mac.dylib"
cp "$work/tools/"* "$bin/"
python3 scripts/verify-package.py "$bin" "$rid"
cp "$work/age/LICENSE" "$resources/age-LICENSE.txt"
cp scripts/Info.plist "$app/Contents/Info.plist"
cp docs/distribution.md LICENSE "$resources/"
cp -R licenses "$resources/licenses"
plutil -replace CFBundleShortVersionString -string "${version%%-*}" "$app/Contents/Info.plist"
plutil -lint "$app/Contents/Info.plist"
for size in 16 32 128 256 512; do
  icon="$resources/Studio.iconset/icon_${size}x${size}"
  sips -z "$size" "$size" Assets/studio.png --out "$icon.png" >/dev/null
  sips -z "$((2*size))" "$((2*size))" Assets/studio.png --out "$icon@2x.png" >/dev/null
done
iconutil -c icns "$resources/Studio.iconset" -o "$resources/Studio.icns"
mv "$resources/Studio.iconset" "$work/"
# Local ad-hoc signature only. Do not re-sign or rewrite the pinned SOPS binary.
# MacOS is reserved for native code. Keep the .NET probing paths via relative links.
# The apphost resolves the managed DLL symlink before probing for libhostpolicy.
mkdir -p "$resources/runtime"
for entry in "$bin/"*; do
  leaf=$(basename "$entry")
  case "$leaf" in
    Skopka.Studio) continue ;;
    *.dylib)
      # Some .NET runtime signatures have inconsistent embedded timestamps.
      # Only retry this diagnostic on staged runtime libraries from the restored pack.
      if ! codesign --force --sign - "$entry" 2>"$work/sign.log"; then
        cat "$work/sign.log" >&2
        grep -q 'timestamps differ' "$work/sign.log" || exit 1
        test "$rid" = osx-arm64 && test "${STUDIO_MAC_RUNTIME:-10.0.16}" = 10.0.16 || exit 1
        # A failed codesign can already have changed the staged file. Re-extract
        # from the pinned NuGet archive instead of relying on its current contents.
        package="microsoft.netcore.app.runtime.$rid"
        pack="${NUGET_PACKAGES:-$HOME/.nuget/packages}/$package/10.0.16/$package.10.0.16.nupkg"
        echo "b5abaf56d9c784e9e07571b513cd2c5ad51cfb637c745320e915e4096805386f  $pack" | shasum -a 256 -c -
        unzip -p "$pack" "runtimes/$rid/native/$leaf" > "$work/$leaf"
        xcrun codesign_allocate -i "$work/$leaf" -r -o "$work/restaged.dylib"
        chmod 755 "$work/restaged.dylib"
        codesign --sign - "$work/restaged.dylib"
        mv "$work/restaged.dylib" "$entry"
      fi
      codesign --verify --strict "$entry"
      ;;
  esac
  mv "$entry" "$resources/runtime/$leaf"
  ln -s "../Resources/runtime/$leaf" "$entry"
done
codesign --force --sign - "$app"
codesign --verify "$app"
cmp "$work/tools/sops" "$bin/sops"
for binary in "$bin/Skopka.Studio" "$bin/"*.dylib "$bin/sops" "$bin/age" "$bin/age-keygen" "$bin/age-plugin-batchpass"; do
  lipo "$binary" -verify_arch "$target"
done
if [[ "$target" == "$host" && "${GITHUB_ACTIONS:-}" == true ]]; then
  # The hosted runner has an empty profile. Check native loading and app startup.
  "$bin/Skopka.Studio" &
  studio_pid=$!
  sleep 8
  kill -0 "$studio_pid"
  kill -TERM "$studio_pid"
  wait "$studio_pid" || [[ $? == 143 ]]
fi
name="Skopka-Studio-$rid"
ditto -c -k --keepParent "$app" "$dist/$name-Portable.zip"
hdiutil create -ov -format UDZO -volname "Skopka Studio" -srcfolder "$app" "$PWD/bin/Skopka-Studio-$rid.dmg"

(cd bin && shasum -a 256 "$name.dmg" > "$name.dmg.sha256" && shasum -a 256 -c "$name.dmg.sha256")

# Sign the installed variant after adding its marker. Keep it out of the portable archive.
cp scripts/package-version.txt "$resources/runtime/studio.install"
ln -s ../Resources/runtime/studio.install "$bin/studio.install"
codesign --force --sign - "$app"
codesign --verify "$app"
mkdir -p "$work/scripts"
install -m755 scripts/macos-preinstall.sh "$work/scripts/preinstall"
cp scripts/package-version.txt "$work/scripts/"
pkgbuild --scripts "$work/scripts" --component "$app" --install-location /Applications --identifier ru.skopka.studio --version "${version/-beta./.}" "$dist/$name.pkg"
cd "$dist"
for file in "$name.pkg" "$name-Portable.zip"; do shasum -a 256 "$file" > "$file.sha256"; shasum -a 256 -c "$file.sha256"; done
