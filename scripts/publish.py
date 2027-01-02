#!/usr/bin/env python3
"""Build self-contained Yenrun hosts and cross-target release bundles.

The wasm payload is platform independent, so every Yenrun CLI bundle contains
the host executables for all supported targets. This lets a Windows install
emit Linux/macOS executables and vice versa without a cross-compiler.
"""

from __future__ import annotations

import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
import zipfile


ROOT = Path(__file__).resolve().parent.parent
CLI_PROJECT = ROOT / "src" / "Yenrun.Cli" / "Yenrun.Cli.csproj"
TARGETS = ("win-x64", "linux-x64", "osx-x64", "osx-arm64")


def binary_name(rid: str) -> str:
    return "yenrun.exe" if rid.startswith("win-") else "yenrun"


def run(command: list[str]) -> None:
    print("+ " + " ".join(command), flush=True)
    subprocess.run(command, cwd=ROOT, check=True)


def publish_host(rid: str, hosts_dir: Path) -> Path:
    destination = hosts_dir / rid
    if destination.exists():
        shutil.rmtree(destination)
    destination.mkdir(parents=True)
    run(
        [
            "dotnet",
            "publish",
            str(CLI_PROJECT),
            "-c",
            "Release",
            "-r",
            rid,
            "--self-contained",
            "true",
            "-p:PublishSingleFile=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:PublishTrimmed=true",
            "-p:DebugType=None",
            "-p:DebugSymbols=false",
            "-warnaserror",
            "-o",
            str(destination),
        ]
    )
    binary = destination / binary_name(rid)
    if not binary.is_file():
        raise RuntimeError(f"publish did not produce {binary}")
    for extra in destination.iterdir():
        if extra != binary:
            if extra.is_file():
                extra.unlink()
            else:
                shutil.rmtree(extra)
    shutil.copy2(ROOT / "LICENSE", destination / "LICENSE")
    return binary


def copy_bundle_tree(bundle: Path, rid: str, hosts_dir: Path) -> None:
    bundle.mkdir(parents=True)
    shutil.copy2(hosts_dir / rid / binary_name(rid), bundle / binary_name(rid))
    shutil.copy2(ROOT / "LICENSE", bundle / "LICENSE")
    shutil.copy2(ROOT / "README.md", bundle / "README.md")

    for target in TARGETS:
        target_dir = bundle / "hosts" / target
        target_dir.mkdir(parents=True)
        shutil.copy2(hosts_dir / target / binary_name(target), target_dir / binary_name(target))
        shutil.copy2(hosts_dir / target / "LICENSE", target_dir / "LICENSE")


def make_zip(bundle: Path, archive: Path) -> None:
    with zipfile.ZipFile(archive, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as output:
        for path in sorted(bundle.rglob("*")):
            if not path.is_file():
                continue
            relative = Path(bundle.name) / path.relative_to(bundle)
            info = zipfile.ZipInfo(str(relative).replace(os.sep, "/"))
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = (0o100755 if path.name in ("yenrun", "yenrun.exe") else 0o100644) << 16
            output.writestr(info, path.read_bytes())


def make_tar(gz_path: Path, bundle: Path) -> None:
    with tarfile.open(gz_path, "w:gz") as output:
        for path in sorted(bundle.rglob("*")):
            arcname = str(Path(bundle.name) / path.relative_to(bundle)).replace(os.sep, "/")
            info = output.gettarinfo(str(path), arcname=arcname)
            if path.is_dir():
                info.mode = 0o755
                output.addfile(info)
            elif path.is_file():
                info.mode = 0o755 if path.name in ("yenrun", "yenrun.exe") else 0o644
                with path.open("rb") as source:
                    output.addfile(info, source)


def sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as source:
        for chunk in iter(lambda: source.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--skip-hosts",
        action="store_true",
        help="package existing artifacts/hosts without invoking dotnet publish",
    )
    args = parser.parse_args()

    artifacts = ROOT / "artifacts"
    hosts_dir = artifacts / "hosts"
    release_dir = artifacts / "release"
    bundles_dir = artifacts / "bundles"
    hosts_dir.mkdir(parents=True, exist_ok=True)

    if not args.skip_hosts:
        for rid in TARGETS:
            publish_host(rid, hosts_dir)

    for rid in TARGETS:
        if not (hosts_dir / rid / binary_name(rid)).is_file():
            raise RuntimeError(f"missing host bundle for {rid}; run without --skip-hosts")

    if release_dir.exists():
        shutil.rmtree(release_dir)
    release_dir.mkdir(parents=True)
    if bundles_dir.exists():
        shutil.rmtree(bundles_dir)
    bundles_dir.mkdir(parents=True)

    archives: list[Path] = []
    for rid in TARGETS:
        bundle = bundles_dir / f"yenrun-{rid}"
        copy_bundle_tree(bundle, rid, hosts_dir)
        archive = release_dir / (f"yenrun-{rid}.zip" if rid.startswith("win-") else f"yenrun-{rid}.tar.gz")
        if rid.startswith("win-"):
            make_zip(bundle, archive)
        else:
            make_tar(archive, bundle)
        archives.append(archive)

    checksums = release_dir / "SHA256SUMS.txt"
    with checksums.open("w", encoding="utf-8", newline="\n") as output:
        for archive in sorted(archives):
            output.write(f"{sha256(archive)}  {archive.name}\n")

    for archive in archives:
        print(f"{archive.relative_to(ROOT)}  {sha256(archive)}  {archive.stat().st_size} bytes")

    return 0


if __name__ == "__main__":
    sys.exit(main())
