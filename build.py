#!/usr/bin/env python3
"""Publish self-contained Avalonia single-file builds for supported platforms."""

import argparse
import gzip
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
PROJECT = ROOT / "gtmm" / "gtmm.csproj"
INSTALLER_PROJECT = ROOT / "gtmm.Installer" / "gtmm.Installer.csproj"
DIST = ROOT / "dist"

LINUX_RIDS = ("linux-x64", "linux-arm64")
WINDOWS_RIDS = ("win-x64", "win-arm64")


def publish(runtime_id: str, version: str) -> Path:
    output_dir = DIST / runtime_id
    if output_dir.exists():
        shutil.rmtree(output_dir)

    command = [
        "dotnet",
        "publish",
        str(PROJECT),
        "--configuration",
        "Release",
        "--runtime",
        runtime_id,
        "--self-contained",
        "-p:PublishSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=true",
        "-p:DebugType=None",
        "-p:DebugSymbols=false",
        f"-p:Version={version}",
        "--output",
        str(output_dir),
    ]
    print(f"\nPublishing {runtime_id}...", flush=True)
    subprocess.run(command, cwd=ROOT, check=True)

    executable = output_dir / ("gtmm.exe" if runtime_id.startswith("win-") else "gtmm")
    if not executable.is_file():
        raise FileNotFoundError(f"Publish succeeded but expected executable was not created: {executable}")
    for symbol_file in output_dir.glob("*.pdb"):
        symbol_file.unlink()
    extra_files = [path.name for path in output_dir.iterdir() if path != executable]
    if extra_files:
        raise RuntimeError(f"Expected a single-file publish, found extra output in {output_dir}: {extra_files}")
    print(f"Created {executable.relative_to(ROOT)}", flush=True)
    return executable


def publish_windows_installer(runtime_id: str, version: str, portable_exe: Path) -> Path:
    output_dir = DIST / f"{runtime_id}-setup"
    if output_dir.exists():
        shutil.rmtree(output_dir)

    with tempfile.TemporaryDirectory(prefix=f"gtmm-payload-{runtime_id}-") as temp_dir:
        gz_path = Path(temp_dir) / "GtmmPayload.gz"
        print(f"Compressing {portable_exe.relative_to(ROOT)} for {runtime_id} installer...", flush=True)
        with portable_exe.open("rb") as src, gzip.open(gz_path, "wb", compresslevel=9) as dst:
            shutil.copyfileobj(src, dst, length=1024 * 1024)

        command = [
            "dotnet",
            "publish",
            str(INSTALLER_PROJECT),
            "--configuration",
            "Release",
            "--runtime",
            runtime_id,
            "--self-contained",
            "-p:PublishSingleFile=true",
            "-p:EnableCompressionInSingleFile=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:DebugType=None",
            "-p:DebugSymbols=false",
            f"-p:Version={version}",
            f"-p:GtmmPayloadPath={gz_path.resolve()}",
            "--output",
            str(output_dir),
        ]
        print(f"Publishing {runtime_id} Windows installer...", flush=True)
        subprocess.run(command, cwd=ROOT, check=True)

    installer_exe = output_dir / "gtmm-setup.exe"
    if not installer_exe.is_file():
        raise FileNotFoundError(f"Installer publish succeeded but expected executable was not created: {installer_exe}")
    for symbol_file in output_dir.glob("*.pdb"):
        symbol_file.unlink()
    extra_files = [path.name for path in output_dir.iterdir() if path != installer_exe]
    if extra_files:
        raise RuntimeError(
            f"Expected a single-file installer publish, found extra output in {output_dir}: {extra_files}"
        )
    print(f"Created {installer_exe.relative_to(ROOT)}", flush=True)
    return installer_exe


def main() -> None:
    parser = argparse.ArgumentParser(description="Build one-file Avalonia releases.")
    targets = parser.add_mutually_exclusive_group()
    targets.add_argument("--linux", action="store_true", help="Build Linux x64 and ARM64 (glibc)")
    targets.add_argument("--windows", action="store_true", help="Build Windows x64 and ARM64")
    targets.add_argument("--all", action="store_true", help="Build every supported target")
    targets.add_argument("--rid", choices=LINUX_RIDS + WINDOWS_RIDS, help="Build one runtime identifier")
    parser.add_argument("--version", default="1.0.0", help="Application version (optionally prefixed with v)")
    parser.add_argument(
        "--skip-installer",
        action="store_true",
        help="Skip building standalone Windows installer executables",
    )
    args = parser.parse_args()

    version = args.version.removeprefix("v").removeprefix("V")
    if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?", version):
        parser.error("--version must be a semantic version such as 1.2.3 or v1.2.3-rc.1")
    runtimes = (
        (args.rid,)
        if args.rid
        else LINUX_RIDS + WINDOWS_RIDS
        if args.all
        else WINDOWS_RIDS
        if args.windows
        else LINUX_RIDS
    )
    DIST.mkdir(exist_ok=True)
    for runtime_id in runtimes:
        executable = publish(runtime_id, version)
        if runtime_id.startswith("win-") and not args.skip_installer:
            if sys.platform != "win32":
                print(
                    f"Skipping {runtime_id} Windows installer on non-Windows host "
                    "(requires Windows csc.exe to embed Uninstall.exe).",
                    flush=True,
                )
            else:
                publish_windows_installer(runtime_id, version, executable)

    print("\nAll requested single-file builds completed.")


if __name__ == "__main__":
    main()
