"""Package the runtime asset bundle that Pulsar downloads and extracts on plugin load.

Modelled on CometWorks/linux-compat (linux-native-wrappers, linux-dependencies):
one archive per platform, reproducible bytes, and a release-manifest.json with
the hash Pulsar checks. The hub manifest declares each archive as

    <Asset Name="AssetsWin" Url=".../se-vulkan-assets-win-x64.zip" Sha256="..."
           Extract="true" Placement="Bin" Platforms="Windows" />

Pulsar verifies the SHA-256, then extracts the archive into the plugin's cache
Bin folder beside plugin.dll. NativeBackend and BootstrapAssets already search the
plugin assembly's own folder, so the archive mirrors the repository Assets/ layout:

    Native/<rid>/se_vulkan_native.dll | libse_vulkan_native.so
    Shaders/*.hlsl, Shaders/*.hlsli          plugin HLSL compiled at runtime
    Shaders/Compiled/*.spv                   SPIR-V built with the native library
    Shaders/Vanilla/<catalog manifests>      stock shader catalog recipes and hashes only; the
                                             plugin compiles the modules from the installed game
    Tools/<rid>/**                           DXC + SPIRV-Tools and their licences
    Media/README.md, Media/<rid>/**          libmpv/FFmpeg runtime and Legal

Usage:

    python scripts/package-assets.py --tag assets-1.9.0 \
        [--native-win PATH] [--native-linux PATH] [--compiled DIR] [--rid win-x64 linux-x64] \
        [--catalog-pin scripts/shader-catalog.json]

--native-* and --compiled take fresh build outputs, so a release can be packaged
from a clean build of the pinned commit without deploying into Assets/. Each
native library must export every function declared in Native/include, or nothing
is written. Output goes to dist/ (git-ignored).
"""
import argparse
import hashlib
import importlib.util
import json
import subprocess
import sys
import zipfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "Assets"
DIST = ROOT / "dist"
REPOSITORY = "PhoenixTheSage/SE-Vulkan"

# A fixed timestamp and fixed POSIX modes make the archive reproducible from the same inputs.
EPOCH = (2020, 1, 1, 0, 0, 0)

PLATFORMS = {
    "win-x64": {"library": "se_vulkan_native.dll", "format": "PE", "platform": "Windows", "executables": set()},
    "linux-x64": {"library": "libse_vulkan_native.so", "format": "ELF", "platform": "Linux",
                  "executables": {"Tools/linux-x64/bin/dxc", "Tools/linux-x64/bin/spirv-val"}},
}


def load_verifier():
    spec = importlib.util.spec_from_file_location("verify_native_assets", ROOT / "scripts" / "verify-native-assets.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


CATALOG_MANIFESTS = ("catalog.xml.gz", "coverage.xml", "Extra/manifest.xml", "LightTiles/manifest.xml", "ObjectTint/manifest.xml")


def sha256(path):
    digest = hashlib.sha256()
    with open(path, "rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    return digest.hexdigest()


def tree(directory, prefix, exclude_suffixes=()):
    if not directory.is_dir():
        raise FileNotFoundError(f"Required asset directory is missing: {directory}")
    files = [p for p in directory.rglob("*") if p.is_file() and not p.name.endswith(exclude_suffixes)]
    if not files:
        raise FileNotFoundError(f"Required asset directory is empty: {directory}")
    return {f"{prefix}/{p.relative_to(directory).as_posix()}": p for p in files}


def collect(rid, native, compiled):
    info = PLATFORMS[rid]
    entries = {f"Native/{rid}/{info['library']}": native}
    for source in sorted((ASSETS / "Shaders").glob("*.hlsl*")):
        entries[f"Shaders/{source.name}"] = source
    entries.update(tree(compiled, "Shaders/Compiled"))
    # Only the catalog manifests ship: no SPIR-V or metadata compiled from the game's shaders. The plugin compiles
    # those from the player's installed game on first launch and checks each module against these hashes.
    for relative in CATALOG_MANIFESTS:
        source = ASSETS / "Shaders" / "Vanilla" / relative
        if not source.is_file():
            raise FileNotFoundError(f"Stock shader catalog manifest is missing: {source}")
        entries[f"Shaders/Vanilla/{relative}"] = source
    entries.update(tree(ASSETS / "Tools" / rid, f"Tools/{rid}"))
    entries["Media/README.md"] = ASSETS / "Media" / "README.md"
    entries.update(tree(ASSETS / "Media" / rid, f"Media/{rid}"))
    return entries


def write_zip(archive, entries, executables):
    archive.unlink(missing_ok=True)
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as output:
        for name in sorted(entries):
            item = zipfile.ZipInfo(name, EPOCH)
            item.create_system = 3
            item.external_attr = (0o100755 if name in executables else 0o100644) << 16
            item.compress_type = zipfile.ZIP_DEFLATED
            with open(entries[name], "rb") as source, output.open(item, "w") as target:
                for block in iter(lambda: source.read(1 << 20), b""):
                    target.write(block)


def git(*arguments):
    return subprocess.run(["git", "-C", str(ROOT), *arguments], check=True, capture_output=True, text=True).stdout.strip()


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--tag", required=True, help="GitHub release tag the archives will be uploaded to")
    parser.add_argument("--rid", nargs="+", choices=sorted(PLATFORMS), default=sorted(PLATFORMS))
    parser.add_argument("--native-win", type=Path, default=ASSETS / "Native" / "win-x64" / "se_vulkan_native.dll")
    parser.add_argument("--native-linux", type=Path, default=ASSETS / "Native" / "linux-x64" / "libse_vulkan_native.so")
    parser.add_argument("--compiled", type=Path, default=ASSETS / "Shaders" / "Compiled")
    parser.add_argument("--out", type=Path, default=DIST)
    parser.add_argument("--catalog-pin", type=Path,
                        help="shader-catalog.json the stock catalog was restored from; recorded in the manifest")
    args = parser.parse_args()

    verifier = load_verifier()
    natives = {"win-x64": args.native_win.resolve(), "linux-x64": args.native_linux.resolve()}
    plans = {}
    for rid in args.rid:
        info = PLATFORMS[rid]
        missing = verifier.missing_exports(natives[rid].read_bytes(), info["format"])
        if missing:
            sys.exit(f"{natives[rid]} lacks {len(missing)} required exports (e.g. {sorted(missing)[:3]}); rebuild it from this commit.")
        plans[rid] = collect(rid, natives[rid], args.compiled.resolve())

    args.out.mkdir(parents=True, exist_ok=True)
    manifest = {"repository": REPOSITORY, "tag": args.tag, "source_commit": git("rev-parse", "HEAD"),
                "source_dirty": bool(git("status", "--porcelain", "--", "Native", "Assets/Shaders")),
                "required_exports": len(verifier.required), "archives": []}
    if args.catalog_pin:
        pin = json.loads(args.catalog_pin.read_text(encoding="utf-8"))
        manifest["shader_catalog"] = {"url": pin["url"], "sha256": pin["sha256"], "prefix": pin.get("prefix", ""),
                                      "catalog_sha256": sha256(ASSETS / "Shaders" / "Vanilla" / "catalog.xml.gz")}
    for rid, entries in plans.items():
        info = PLATFORMS[rid]
        archive = args.out / f"se-vulkan-assets-{rid}.zip"
        write_zip(archive, entries, info["executables"])
        with zipfile.ZipFile(archive) as check:
            bad = check.testzip()
            if bad:
                sys.exit(f"{archive.name}: corrupt member {bad}")
        digest = sha256(archive)
        manifest["archives"].append({
            "name": archive.name, "rid": rid, "platform": info["platform"], "sha256": digest,
            "bytes": archive.stat().st_size, "files": len(entries),
            "url": f"https://github.com/{REPOSITORY}/releases/download/{args.tag}/{archive.name}",
            "contents": {name: sha256(path) for name, path in sorted(entries.items())},
        })
        print(f"{archive.name}: {len(entries)} files, {archive.stat().st_size / 1048576:.1f} MiB, sha256 {digest}")
    (args.out / "release-manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote {args.out / 'release-manifest.json'}")


if __name__ == "__main__":
    main()
