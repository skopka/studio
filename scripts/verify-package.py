"""Fail before signing if the self-contained payload differs from the audited inputs."""
from pathlib import Path
import hashlib
import json
import sys


def check(libraries, rid):
    runtime = "runtimepack.Microsoft.NETCore.App.Runtime." + rid + "/"
    versions = [tuple(map(int, key[len(runtime):].split("."))) for key in libraries if key.startswith(runtime)]
    if len(versions) != 1 or versions[0] < (10, 0, 16):
        raise ValueError("Missing or outdated .NET runtime " + rid)
    if [v for v in libraries if v.startswith("Tmds.DBus.Protocol/")] != ["Tmds.DBus.Protocol/0.21.3"]:
        raise ValueError("Unexpected D-Bus dependency")


if __name__ == "__main__":
    if sys.argv[1] == "--test":
        for runtime, dbus in [("10.0.1", "0.21.3"), ("10.0.16", "0.21.2")]:
            try:
                check(["runtimepack.Microsoft.NETCore.App.Runtime.win-x64/" + runtime,
                       "Tmds.DBus.Protocol/" + dbus], "win-x64")
            except ValueError:
                continue
            raise RuntimeError("Unsafe package accepted")
    else:
        folder, rid = Path(sys.argv[1]), sys.argv[2]
        check(json.loads((folder / "Skopka.Studio.deps.json").read_text())["libraries"], rid)
        tools = json.loads(Path(__file__).with_name("tool-hashes.json").read_text())[rid]
        for name, digest in tools.items():
            if hashlib.sha256((folder / name).read_bytes()).hexdigest() != digest:
                raise ValueError("Invalid executable " + name)
        print("Verified runtime, D-Bus, SOPS and age", rid)
