#!/bin/sh
# Exercise the installer hooks without installing an app or changing the package database.
set -eu
cd "$(dirname "$0")/.."
work=$(mktemp -d)
trap 'rm -f "$work/package-version.txt" "$work/preinstall" "$work/deb-guard" "$work/log" "$marker" "$app/Skopka.Studio"; rmdir "$app" "$work/Applications/Skopka Studio.app/Contents" "$work/Applications/Skopka Studio.app" "$work/Applications" "$work"' EXIT
app="$work/Applications/Skopka Studio.app/Contents/MacOS"
marker="$app/studio.install"
mkdir -p "$app"
cp scripts/macos-preinstall.sh "$work/preinstall"
printf '%s\n' 0.1.0-beta.9 > "$work/package-version.txt"
check() {
    expected=$1
    shift
    result=0
    "$@" > "$work/log" 2>&1 || result=$?
    if [ "$result" != "$expected" ]; then
        cat "$work/log"
        echo "Unexpected exit $result, expected $expected for $*" >&2
        exit 1
    fi
    if [ "$expected" = 1 ]; then grep -q 'Skopka Studio' "$work/log"; fi
}
mac() { check "$1" sh "$work/preinstall" test.pkg /Applications "$work"; }
mac 0
touch "$app/Skopka.Studio"
mac 1
for v in 0.1.0-beta.8 0.1.0-beta.9 0.0.99; do
    echo "$v" > "$marker"
    mac 0
done
for v in 0.1.0-beta.10 0.1.0 0.2.0-beta.1 invalid; do
    echo "$v" > "$marker"
    mac 1
done
echo 0.1.0 > "$work/package-version.txt"
echo 0.1.0-beta.10 > "$marker"
mac 0
echo 0.1.0 > "$marker"
mac 0
echo 'PASS macOS installer version comparisons'

if [ "$(uname -s)" = Linux ]; then
    sed 's/@STUDIO_VERSION@/0.1.0~beta.9/g' scripts/debian-version-guard.sh > "$work/deb-guard"
    deb() { expected=$1; script=$2; shift 2; check "$expected" env DPKG_MAINTSCRIPT_NAME="$script" sh "$work/deb-guard" "$@"; }
    deb 0 preinst install
    deb 0 preinst upgrade 0.1.0~beta.8 0.1.0~beta.9
    deb 0 preinst upgrade 0.1.0~beta.9 0.1.0~beta.9
    deb 1 preinst upgrade 0.1.0~beta.10 0.1.0~beta.9
    deb 0 preinst upgrade 0.1.0~beta.10 0.1.0
    deb 1 preinst upgrade 0.1.0 0.1.0~beta.10
    deb 0 prerm remove
    deb 0 prerm upgrade 0.1.0~beta.10
    deb 1 prerm upgrade 0.1.0~beta.8
    deb 1 prerm failed-upgrade 0.1.0~beta.9 0.1.0~beta.8
    echo 'PASS Debian installer version comparisons'
fi
