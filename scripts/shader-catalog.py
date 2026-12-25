"""Fetch or pack the stock shader catalog (Assets/Shaders/Vanilla) for release builds.

The catalog is SPIR-V compiled from the installed game's own shaders by
scripts/build-shader-suite.ps1, so CI cannot rebuild it: it has no game files.
A release build instead restores the catalog from a pinned archive:

    scripts/shader-catalog.json   {"url", "sha256", "prefix", ...}

`fetch` downloads that archive, checks its SHA-256, extracts the members under
`prefix` into Assets/Shaders/Vanilla, then checks the extracted catalog against
the committed Docs/ShaderSuiteCoverage.json: catalog.xml.gz must hash to its
CatalogSha256, and every module and metadata file the catalog lists must match
the hash the catalog records for it.

`pack` writes a reproducible archive of the local catalog (no *.bak files) for
publishing as a dedicated catalog release; point the pin at it afterwards.

    python scripts/shader-catalog.py fetch [--pin scripts/shader-catalog.json] [--replace]
    python scripts/shader-catalog.py pack [--out dist/se-vulkan-shader-catalog.zip]
"""
import argparse
import gzip
import hashlib
import json
import shutil
import sys
import tempfile
import urllib.request
import xml.etree.ElementTree as ET
import zipfile
from pathlib import Path, PurePosixPath

ROOT = Path(__file__).resolve().parent.parent
CATALOG = ROOT / "Assets" / "Shaders" / "Vanilla"
COVERAGE = ROOT / "Docs" / "ShaderSuiteCoverage.json"
PIN = ROOT / "scripts" / "shader-catalog.json"
EPOCH = (2020, 1, 1, 0, 0, 0)


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def verify(directory):
    """Tie the catalog to the committed coverage summary and to its own module hashes."""
    expected = json.loads(COVERAGE.read_text(encoding="utf-8"))["CatalogSha256"]
    registry = directory / "catalog.xml.gz"
    if not registry.is_file():
        sys.exit(f"{registry} is missing")
    actual = sha256(registry)
    if actual != expected:
        sys.exit(f"catalog.xml.gz is {actual}; Docs/ShaderSuiteCoverage.json expects {expected}")
    root = ET.fromstring(gzip.decompress(registry.read_bytes()))
    modules = root.find("Modules")
    checked = 0
    for module in modules:
        for suffix, key in ((".spv", "Sha256"), (".xml", "MetadataSha256")):
            path = directory / "Modules" / (module.get("Sha256") + suffix)
            if not path.is_file() or sha256(path) != module.get(key):
                sys.exit(f"{path.relative_to(directory)} is missing or does not match the catalog")
            checked += 1
    print(f"Catalog {actual} matches Docs/ShaderSuiteCoverage.json; {checked} module files match catalog.xml.gz.")


def fetch(args):
    pin = json.loads(args.pin.read_text(encoding="utf-8"))
    prefix = pin.get("prefix", "")
    if CATALOG.exists() and any(CATALOG.iterdir()):
        if not args.replace:
            sys.exit(f"{CATALOG} is not empty; pass --replace to overwrite it with the pinned catalog.")
        shutil.rmtree(CATALOG)
    with tempfile.TemporaryDirectory() as scratch:
        archive = Path(scratch) / "catalog.zip"
        print(f"Downloading {pin['url']}")
        with urllib.request.urlopen(pin["url"]) as response, open(archive, "wb") as output:
            shutil.copyfileobj(response, output)
        actual = sha256(archive)
        if actual != pin["sha256"].lower():
            sys.exit(f"Archive is {actual}; the pin expects {pin['sha256']}")
        CATALOG.mkdir(parents=True, exist_ok=True)
        extracted = 0
        with zipfile.ZipFile(archive) as source:
            for member in source.infolist():
                if member.is_dir() or not member.filename.startswith(prefix):
                    continue
                relative = PurePosixPath(member.filename[len(prefix):])
                if relative.is_absolute() or ".." in relative.parts:
                    sys.exit(f"Unsafe archive member {member.filename}")
                target = CATALOG.joinpath(*relative.parts)
                target.parent.mkdir(parents=True, exist_ok=True)
                with source.open(member) as data, open(target, "wb") as output:
                    shutil.copyfileobj(data, output)
                extracted += 1
    if not extracted:
        sys.exit(f"No archive members under '{prefix}'")
    print(f"Extracted {extracted} files into {CATALOG}")
    verify(CATALOG)


def pack(args):
    verify(CATALOG)
    files = sorted(p for p in CATALOG.rglob("*") if p.is_file() and not p.name.endswith(".bak"))
    args.out.parent.mkdir(parents=True, exist_ok=True)
    args.out.unlink(missing_ok=True)
    with zipfile.ZipFile(args.out, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as output:
        for path in files:
            item = zipfile.ZipInfo(path.relative_to(CATALOG).as_posix(), EPOCH)
            item.create_system = 3
            item.external_attr = 0o100644 << 16
            item.compress_type = zipfile.ZIP_DEFLATED
            with open(path, "rb") as source, output.open(item, "w") as target:
                shutil.copyfileobj(source, target)
    print(f"{args.out}: {len(files)} files, sha256 {sha256(args.out)} (pin it with prefix \"\")")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    fetch_parser = commands.add_parser("fetch", help="restore the pinned catalog into Assets/Shaders/Vanilla")
    fetch_parser.add_argument("--pin", type=Path, default=PIN)
    fetch_parser.add_argument("--replace", action="store_true")
    fetch_parser.set_defaults(run=fetch)
    pack_parser = commands.add_parser("pack", help="archive the local catalog for a dedicated catalog release")
    pack_parser.add_argument("--out", type=Path, default=ROOT / "dist" / "se-vulkan-shader-catalog.zip")
    pack_parser.set_defaults(run=pack)
    verify_parser = commands.add_parser("verify", help="check the local catalog against the committed coverage summary")
    verify_parser.set_defaults(run=lambda _: verify(CATALOG))
    args = parser.parse_args()
    args.run(args)


if __name__ == "__main__":
    main()
