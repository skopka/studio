"""Build the standalone unpacked Chrome/Edge extension without the native host."""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import re
from zipfile import ZIP_STORED, ZipFile, ZipInfo

ROOT = Path(__file__).resolve().parents[1]
EXTENSION = ROOT / "browser" / "extension"
FILES = (
    "manifest.json", "worker.js", "field.js", "studio.png",
    "options.html", "options.js", "picker.html", "picker.js", "picker.css",
    "_locales/en/messages.json", "_locales/ru/messages.json",
)


def package(tag):
    actual = {f.relative_to(EXTENSION).as_posix() for f in EXTENSION.rglob("*")
              if f.is_file() and not f.is_symlink()}
    if actual != set(FILES):
        raise SystemExit(f"Unexpected or missing extension files: {sorted(actual ^ set(FILES))}")
    files = {name: (EXTENSION / name).read_bytes() for name in FILES}
    # Keep the archive identical across Git checkouts on Windows and Linux.
    for name in files:
        if not name.endswith(".png"):
            files[name] = files[name].replace(b"\r\n", b"\n")
    manifest = json.loads(files["manifest.json"])
    version = manifest.get("version_name", manifest["version"])
    # Chromium compares numeric components. Keep the beta label in release tags and downloads.
    numeric = version.replace("-beta.", ".")
    if (manifest["manifest_version"] != 3 or
            not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-beta\.[1-9][0-9]*)?", version) or
            manifest["version"] != numeric or
            any(int(part) > 65535 or str(int(part)) != part for part in numeric.split("."))):
        raise SystemExit("Expected Manifest V3 and matching numeric and release versions")
    if tag and tag != f"browser-v{version}":
        raise SystemExit(f"Tag {tag!r} does not match browser-v{version}")
    en, ru = (json.loads(files[f"_locales/{lang}/messages.json"]) for lang in ("en", "ru"))
    if en.keys() != ru.keys() or any(not item["message"] for data in (en, ru) for item in data.values()):
        raise SystemExit("Incomplete browser translations")
    minimum = (ROOT / "browser/minimum-studio.txt").read_text(encoding="utf-8").strip()
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-beta\.[1-9][0-9]*)?", minimum):
        raise SystemExit("Invalid minimum Studio version")
    for locale in (en, ru):
        description = locale["description"]["message"]
        if f"Skopka Studio {minimum} " not in description or len(description) > 132:
            raise SystemExit(f"Check the extension description and minimum Studio version {minimum}")
    key = base64.b64decode(manifest["key"], validate=True)
    hex_id = hashlib.sha256(key).hexdigest()[:32]
    extension_id = "".join(chr(ord("a") + int(c, 16)) for c in hex_id)
    origin = f"chrome-extension://{extension_id}/"
    host = json.loads((ROOT / "browser/ru.skopka.studio.json").read_bytes())
    if origin not in host["allowed_origins"] or origin not in (ROOT / "BrowserHost.cs").read_text(encoding="utf-8"):
        raise SystemExit("The native host does not recognize this extension ID")

    output = ROOT / "bin" / "dist" / f"browser-v{version}"
    output.mkdir(parents=True, exist_ok=True)
    archive = output / f"Skopka-Studio-Browser-{version}.zip"
    with ZipFile(archive, "w", compression=ZIP_STORED) as bundle:
        for name, data in files.items():
            entry = ZipInfo(name)
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            bundle.writestr(entry, data)
    with ZipFile(archive) as bundle:
        if bundle.namelist() != list(FILES) or any(bundle.read(k) != v for k, v in files.items()):
            raise SystemExit("Invalid extension archive")
    digest = hashlib.sha256(archive.read_bytes()).hexdigest()
    archive.with_suffix(".zip.sha256").write_bytes(f"{digest}  {archive.name}\n".encode("ascii"))
    print(f"{archive.name}  SHA-256 {digest}  Minimum Studio for Windows {minimum}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--tag", help="Require a matching browser-vX.Y.Z or browser-vX.Y.Z-beta.N tag")
    package(parser.parse_args().tag)
