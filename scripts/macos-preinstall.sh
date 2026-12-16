#!/bin/sh
set -eu

# Installer passes the destination volume as $3. The app always installs in /Applications.
app="$3/Applications/Skopka Studio.app"
marker="$app/Contents/MacOS/studio.install"
if [ ! -f "$marker" ]; then
    if [ -e "$app/Contents/MacOS/Skopka.Studio" ]; then
        echo "Cannot verify the existing Skopka Studio version. Check the app in Applications." >&2
        exit 1
    fi
    exit 0
fi

incoming=$(cat "$(dirname "$0")/package-version.txt")
# The receipt's fourth numeric component cannot distinguish a stable release from beta.N.
LC_ALL=C awk -v incoming="$incoming" '
function parse(v, nums, parts) {
    if (v !~ /^[0-9]+\.[0-9]+\.[0-9]+(-beta\.[1-9][0-9]*)?$/) return 0
    split(v, parts, /-beta\./)
    split(parts[1], nums, /\./)
    nums[4] = parts[2] == "" ? 2147483647 : parts[2] + 0
    return 1
}
NR == 1 { installed = $0; sub(/\r$/, "", installed) }
END {
    if (NR != 1 || !parse(installed, old) || !parse(incoming, newver)) {
        print "Cannot verify the installed Skopka Studio version."
        exit 1
    }
    for (i = 1; i <= 4; i++) {
        if (old[i] + 0 < newver[i] + 0) exit 0
        if (old[i] + 0 > newver[i] + 0) {
            print "Skopka Studio " installed " is already installed. Cannot install " incoming " over it."
            exit 1
        }
    }
}' "$marker" >&2
