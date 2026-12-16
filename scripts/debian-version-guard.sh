#!/bin/sh
set -eu

# dpkg calls the incoming preinst with the installed and incoming versions.
# The installed prerm also runs when the incoming .deb predates this guard.
case "$DPKG_MAINTSCRIPT_NAME:$1" in
    preinst:upgrade|prerm:failed-upgrade) installed=$2; incoming=$3 ;;
    prerm:upgrade) installed='@STUDIO_VERSION@'; incoming=$2 ;;
    *) exit 0 ;;
esac

if ! dpkg --compare-versions "$incoming" ge "$installed"; then
    echo "Skopka Studio $installed is already installed. Cannot install $incoming over it." >&2
    exit 1
fi
