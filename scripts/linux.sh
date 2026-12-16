#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
version=$(cat scripts/package-version.txt | tr -d '\r\n')
case "${TARGET_ARCH:-$(uname -m)}" in
  x86_64)
    cpu=amd64; rid=linux-x64
    sops=e5bec3346a873ae91d871550f3e698c1aad962aff462a080e40f25fde17fef6b
    age=63d2f666efd5456eff86c956449ecb322f2b6eb6c5a5af4714ebb318650867cd ;;
  aarch64)
    cpu=arm64; rid=linux-arm64
    sops=53b0abacd38ef1b12a66d6c100956691b9cefce018d91f81e73ddf7438b94d77
    age=2d6f8a8c3eb30f365103993601a71fce71e57eeccf6a4c43c42192f899eab436 ;;
  *) exit 1 ;;
esac
out="${STUDIO_DIST:-$PWD/bin/dist/$version}"
mkdir -p "$out"
work=$(mktemp -d)
app="$work/skopka-studio"
pkg="$work/debian"
dotnet publish Skopka.Studio.csproj -c Release -r "$rid" --self-contained true --artifacts-path "$work/build" -o "$app" -p:TpmCompiler="${TPM_CC:-cc}" -p:Version="$version" -p:DebugType=None
fetch() {
  curl --proto '=https' --proto-redir '=https' -fsSL --retry 3 "$1" -o "$2"
  echo "$3  $2" | sha256sum -c -
}
fetch "https://github.com/getsops/sops/releases/download/v3.13.3/sops-v3.13.3.linux.$cpu" "$app/sops" "$sops"
fetch "https://github.com/FiloSottile/age/releases/download/v1.4.0/age-v1.4.0-linux-$cpu.tar.gz" "$work/age.tar.gz" "$age"
tar -xzf "$work/age.tar.gz" -C "$work"
for tool in age age-keygen age-plugin-batchpass; do install -m755 "$work/age/$tool" "$app/"; done
chmod 755 "$app/sops"
cp "$work/age/LICENSE" "$app/age-LICENSE.txt"
cp docs/distribution.md LICENSE "$app/"
cp -R licenses "$app/licenses"
python3 scripts/verify-package.py "$app" "$rid"
for binary in Skopka.Studio libskopka-tpm2.so libstudio-files.so sops age; do
  case "$cpu" in
    amd64) readelf -h "$app/$binary" | grep -q 'X86-64' ;;
    arm64) readelf -h "$app/$binary" | grep -q 'AArch64' ;;
  esac
done
name="Skopka-Studio-$rid"
tar --owner=0 --group=0 -C "$work" -czf "$out/$name-Portable.tar.gz" skopka-studio
mkdir -p "$pkg/DEBIAN" "$pkg/opt" "$pkg/usr/share/applications" "$pkg/usr/share/pixmaps"
mv "$app" "$pkg/opt/skopka-studio"
cp scripts/package-version.txt "$pkg/opt/skopka-studio/studio.install"
cp Assets/studio.png "$pkg/usr/share/pixmaps/skopka-studio.png"
deb_version=${version/-beta./~beta.}
sed "s/@STUDIO_VERSION@/$deb_version/g" scripts/debian-version-guard.sh > "$pkg/DEBIAN/prerm"
install -m755 scripts/debian-version-guard.sh "$pkg/DEBIAN/preinst"
chmod 755 "$pkg/DEBIAN/prerm"
cat > "$pkg/DEBIAN/control" <<EOF
Package: skopka-studio
Version: $deb_version
Architecture: $cpu
Maintainer: Skopka <skopka@users.noreply.github.com>
Depends: libc6, libgcc-s1, libstdc++6, libfontconfig1, libx11-6, libice6, libsm6, libxrandr2, libxi6, libxcursor1, libxrender1, libicu74 | libicu72 | libicu76 | libicu70, libssl3t64 | libssl3
Recommends: libtss2-esys-3.0.2-0t64 | libtss2-esys-3.0.2-0, libtss2-tctildr0t64 | libtss2-tctildr0
Description: Skopka Studio developer tools for secrets, SSH and configuration files
EOF
cat > "$pkg/usr/share/applications/skopka-studio.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=Skopka Studio
Exec=/opt/skopka-studio/Skopka.Studio
Icon=skopka-studio
Terminal=false
Categories=Development;Utility;
EOF
dpkg-deb --root-owner-group -Zxz -z3 --build "$pkg" "$out/$name.deb"
cd "$out"
for file in "$name.deb" "$name-Portable.tar.gz"; do sha256sum "$file" > "$file.sha256"; sha256sum -c "$file.sha256"; done
