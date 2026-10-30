#!/usr/bin/env python3
"""Movie Paradise for Jellyfin and Emby: reproducible packages and their release metadata (7.0.0 Phase D1).

    tools/package.py build [--out DIR] [--dev-jellyfin-client-id ID] [--dev-emby-client-id ID]
                           [--smoke-base-url http://127.0.0.1:PORT]
    tools/package.py build --release --jellyfin-client-id ID --emby-client-id ID --base-url https://HOST/PATH \\
                           --timestamp 2026-11-01T00:00:00Z --notes NOTES.md [--out DIR]
    tools/package.py check-descriptors APP_JSON WEB_JSON [--release DIR]

Every build publishes each host TWICE, each time from a fresh copy of the sources in its own directory, and fails
unless every shipped file and every package is byte-identical between the two. A publish directory may hold only the
known build products (*.pdb, *.deps.json, dropped) and EXACTLY the host's allowlist; anything else (a server or SDK
assembly, a native library, an unknown file) fails the build.

A RELEASE needs the production OAuth client of each host (P-10), an https base address where the files will be
hosted (P-11), a fixed timestamp and the release notes. It builds from the committed tree only and writes:

    jellyfin/manifest.json                        the Jellyfin repository (the address the guides give)
    jellyfin/movieparadise-jellyfin_7.0.0.0.zip   the DLLs (Jellyfin writes its own meta.json on install)
    emby/MovieParadise.Emby.dll (+ .sha256)       the download the guides give (no archive to extract)
    emby/movieparadise-emby_7.0.0.0.zip           the DLL + RELEASE-NOTES.md, for archives
    emby/release.json                             version, minimum server, checksum, download address
    client-descriptors.json                       the file both clients ship (app assets/config/media_server_plugins.json,
                                                  web src/config/media-server-plugins.json), in ONE release
    build-info.json                               what the packages were built from

Without those inputs the build is a DEVELOPMENT one: packages named "-dev", NO manifest, release.json or descriptors,
so no address is ever invented. Its one exception is --smoke-base-url, which must be a loopback address: it writes a
development manifest for the local package smoke (D2) and nothing else.
"""

from __future__ import annotations

import argparse
import hashlib
import io
import ipaddress
import json
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile
from dataclasses import dataclass
from datetime import datetime
from pathlib import Path
from urllib.parse import urlsplit

ROOT = Path(__file__).resolve().parent.parent
VERSION = "7.0.0.0"
DISPLAY_VERSION = "7.0.0"
EMBY_LIB = ROOT / "spike" / "lib" / "emby-4.9.1.90"
KNOWN_BUILD_PRODUCTS = (".pdb", ".deps.json")
# Zip entries carry this fixed time and mode, so the same files always give the same bytes.
ZIP_TIME = (2026, 1, 1, 0, 0, 0)
ZIP_MODE = 0o644


class PackageError(Exception):
    """A refusal: the build or the inputs are not what a package may be made of."""


@dataclass(frozen=True)
class Host:
    key: str
    project: str
    allowlist: tuple[str, ...]
    target_abi: str
    supported: str


JELLYFIN = Host(
    key="jellyfin",
    project="src/MovieParadise.Jellyfin/MovieParadise.Jellyfin.csproj",
    allowlist=(
        "MovieParadise.Jellyfin.dll",
        "MovieParadise.Sync.Api.dll",
        "MovieParadise.Sync.Core.dll",
        "MovieParadise.Sync.Engine.dll",
        "MovieParadise.Sync.Persistence.dll",
        "MovieParadise.Sync.Sqlite.dll",
    ),
    target_abi="12.4.0.0",
    supported="12.4",
)
EMBY = Host(
    key="emby",
    project="src/MovieParadise.Emby/MovieParadise.Emby.csproj",
    allowlist=("MovieParadise.Emby.dll",),
    target_abi="4.9.1.90",
    supported="4.9",
)
HOSTS = (JELLYFIN, EMBY)

JELLYFIN_ENTRY = {
    "guid": "4e01fb82-c4ef-4559-bcce-92242853b351",
    "name": "Movie Paradise",
    "description": "Syncs watches, favorites and ratings between Jellyfin and Movie Paradise.",
    "overview": "Watched titles with play counts and dates, favorites and ratings, both ways.",
    "owner": "Movie Paradise",
    "category": "General",
}

CLIENT_ID = re.compile(r"^mpc_[0-9A-Za-z]{20,80}$")
TIMESTAMP = re.compile(r"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$")


# ── pure parts (unit-tested in tools/test_package.py) ─────────────────────────────────────────────────────────────


def sha256(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def md5(data: bytes) -> str:
    return hashlib.md5(data).hexdigest()


def select_shipped(files: dict[str, bytes], allowlist: tuple[str, ...]) -> dict[str, bytes]:
    """The shipped files of a publish directory (relative POSIX path -> bytes): the known build products dropped, the rest
    must be exactly the allowlist."""
    kept = {name: data for name, data in files.items() if not name.endswith(KNOWN_BUILD_PRODUCTS)}
    missing = sorted(set(allowlist) - set(kept))
    extra = sorted(set(kept) - set(allowlist))
    if missing or extra:
        raise PackageError(f"publish output does not match the allowlist: missing {missing}, unexpected {extra}")
    return kept


def deterministic_zip(entries: dict[str, bytes]) -> bytes:
    """A zip whose bytes depend only on the entries' names and contents."""
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w") as archive:
        for name in sorted(entries):
            info = zipfile.ZipInfo(name, date_time=ZIP_TIME)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.create_system = 3  # unix, so the mode below is read as such
            info.external_attr = ZIP_MODE << 16
            archive.writestr(info, entries[name], compresslevel=9)
    return buffer.getvalue()


def validate_release_inputs(
    jellyfin_client_id: str | None,
    emby_client_id: str | None,
    base_url: str | None,
    timestamp: str | None,
    notes: str | None,
) -> str:
    """The release inputs, checked; returns the base address without a trailing slash."""
    for label, value in (("--jellyfin-client-id", jellyfin_client_id), ("--emby-client-id", emby_client_id)):
        if not value or not CLIENT_ID.match(value):
            raise PackageError(f"{label} must be the production OAuth client id (mpc_...), P-10")
    if not base_url:
        raise PackageError("--base-url is required for a release (P-11 hosting)")
    parts = urlsplit(base_url)
    if parts.scheme != "https" or not parts.hostname or parts.query or parts.fragment:
        raise PackageError("--base-url must be an https address with a host and no query")
    if not timestamp or not TIMESTAMP.match(timestamp):
        raise PackageError("--timestamp must be fixed, like 2026-11-01T00:00:00Z")
    datetime.strptime(timestamp, "%Y-%m-%dT%H:%M:%SZ")
    if not notes or not notes.strip():
        raise PackageError("--notes must name a non-empty release notes file")
    return base_url.rstrip("/")


def validate_smoke_url(url: str) -> str:
    """A development manifest may only point at this machine (the package smoke, D2)."""
    parts = urlsplit(url)
    host = parts.hostname or ""
    if parts.scheme not in ("http", "https") or not parts.port:
        raise PackageError("--smoke-base-url must be http(s)://<loopback>:<port>")
    loopback = host == "localhost"
    if not loopback:
        try:
            loopback = ipaddress.ip_address(host).is_loopback
        except ValueError:
            loopback = False
    if not loopback:
        raise PackageError("--smoke-base-url must be a loopback address (127.0.0.1, ::1 or localhost)")
    return url.rstrip("/")


def jellyfin_zip_name(dev: bool) -> str:
    return f"movieparadise-jellyfin_{VERSION}{'-dev' if dev else ''}.zip"


def emby_zip_name(dev: bool) -> str:
    return f"movieparadise-emby_{VERSION}{'-dev' if dev else ''}.zip"


def jellyfin_manifest(base_url: str, zip_bytes: bytes, timestamp: str, notes: str, dev: bool) -> list[dict]:
    """The Jellyfin repository document: an array of plugins, each with its versions. `targetAbi` is the MINIMUM server
    version; `checksum` is the MD5 of the whole zip, which Jellyfin checks before installing."""
    return [
        {
            **JELLYFIN_ENTRY,
            "versions": [
                {
                    "version": VERSION,
                    "changelog": notes.strip(),
                    "targetAbi": JELLYFIN.target_abi,
                    "sourceUrl": f"{base_url}/jellyfin/{jellyfin_zip_name(dev)}",
                    "checksum": md5(zip_bytes),
                    "timestamp": timestamp,
                }
            ],
        }
    ]


def emby_release(base_url: str, dll_bytes: bytes, timestamp: str) -> dict:
    return {
        "version": VERSION,
        "targetAbi": EMBY.target_abi,
        "sha256": sha256(dll_bytes),
        "downloadUrl": f"{base_url}/emby/MovieParadise.Emby.dll",
        "timestamp": timestamp,
    }


def client_descriptors(base_url: str) -> dict:
    """The file both clients ship, word for word (MediaServerPluginRelease / media-server-plugin-releases.ts)."""
    return {
        "v": 1,
        "plugins": {
            "jellyfin": {
                "pluginVersion": DISPLAY_VERSION,
                "supportedVersions": JELLYFIN.supported,
                "installUrl": f"{base_url}/jellyfin/manifest.json",
            },
            "emby": {
                "pluginVersion": DISPLAY_VERSION,
                "supportedVersions": EMBY.supported,
                "installUrl": f"{base_url}/emby/MovieParadise.Emby.dll",
            },
        },
    }


def check_descriptors(app: object, web: object, release: object | None) -> list[str]:
    """What is wrong with the two clients' files (empty: nothing)."""
    problems = []
    if app != web:
        problems.append("the app's and the web's descriptor files differ")
    if release is not None and app != release:
        problems.append("the app's descriptor file differs from the release's client-descriptors.json")
    return problems


def compare_builds(first: dict[str, bytes], second: dict[str, bytes], what: str) -> None:
    if first.keys() != second.keys():
        raise PackageError(f"{what}: the two builds shipped different files")
    differing = sorted(name for name in first if first[name] != second[name])
    if differing:
        raise PackageError(f"{what}: not reproducible, these differ between the two builds: {differing}")


# ── the build (dotnet, git) ──────────────────────────────────────────────────────────────────────────────────────


def run(args: list[str], cwd: Path) -> str:
    result = subprocess.run(args, cwd=cwd, capture_output=True, text=True)
    if result.returncode != 0:
        raise PackageError(f"{' '.join(args[:3])} failed:\n{result.stdout[-4000:]}\n{result.stderr[-4000:]}")
    return result.stdout


def git(*args: str) -> str:
    return run(["git", *args], ROOT).strip()


def source_copy(destination: Path, committed_only: bool) -> None:
    """A fresh copy of the sources: the committed tree for a release, the working tree (tracked and untracked, not
    ignored) for a development build."""
    destination.mkdir(parents=True)
    if committed_only:
        archive = subprocess.run(["git", "archive", "--format=tar", "HEAD"], cwd=ROOT, capture_output=True, check=True)
        subprocess.run(["tar", "-x", "-C", str(destination)], input=archive.stdout, check=True)
        return
    listed = git("ls-files", "-co", "--exclude-standard", "-z").split("\0")
    for name in filter(None, listed):
        source = ROOT / name
        if source.is_file():
            target = destination / name
            target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(source, target)


def publish(copy: Path, host: Host, client_id: str, out: Path) -> dict[str, bytes]:
    if not (EMBY_LIB / "SQLitePCL.pretty.dll").exists():
        raise PackageError(f"the Emby build needs {EMBY_LIB} (spike/lib/README.md)")
    # No build servers: nothing outlives the build, and no compiler state is shared between the two builds.
    run(["dotnet", "restore", host.project, "--locked-mode", "--disable-build-servers"], copy)
    run(
        [
            "dotnet",
            "publish",
            host.project,
            "-c",
            "Release",
            "--no-restore",
            "--disable-build-servers",
            "-p:UseSharedCompilation=false",
            "-o",
            str(out),
            "-p:ContinuousIntegrationBuild=true",
            # The copy's own path never reaches a binary: two copies in two folders must build the same bytes.
            f"-p:PathMap={copy}=/_/",
            f"-p:MovieParadiseClientId={client_id}",
            f"-p:EmbyLib={EMBY_LIB}/",
        ],
        copy,
    )
    files = {p.relative_to(out).as_posix(): p.read_bytes() for p in sorted(out.rglob("*")) if p.is_file()}
    return select_shipped(files, host.allowlist)


def build_twice(host: Host, client_id: str, committed_only: bool, scratch: Path) -> dict[str, bytes]:
    shipped = []
    for run_index in (1, 2):
        copy = scratch / f"{host.key}-source-{run_index}"
        source_copy(copy, committed_only)
        shipped.append(publish(copy, host, client_id, scratch / f"{host.key}-out-{run_index}"))
    compare_builds(shipped[0], shipped[1], host.key)
    return shipped[0]


def write(path: Path, data: bytes | str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    if isinstance(data, str):
        path.write_text(data)
    else:
        path.write_bytes(data)


def write_json(path: Path, value: object) -> None:
    write(path, json.dumps(value, indent=2, ensure_ascii=False) + "\n")


def cmd_build(args: argparse.Namespace) -> int:
    release = args.release
    if release:
        base = validate_release_inputs(
            args.jellyfin_client_id, args.emby_client_id, args.base_url, args.timestamp,
            Path(args.notes).read_text() if args.notes and Path(args.notes).is_file() else None,
        )
        if args.smoke_base_url:
            raise PackageError("--smoke-base-url is for development builds only")
        if git("status", "--porcelain"):
            raise PackageError("a release builds from the committed tree: commit or stash first")
        ids = {"jellyfin": args.jellyfin_client_id, "emby": args.emby_client_id}
        notes = Path(args.notes).read_text()
        timestamp = args.timestamp
    else:
        for flag in ("jellyfin_client_id", "emby_client_id", "base_url", "timestamp", "notes"):
            if getattr(args, flag):
                raise PackageError(f"--{flag.replace('_', '-')} is for --release builds")
        base = validate_smoke_url(args.smoke_base_url) if args.smoke_base_url else None
        ids = {"jellyfin": args.dev_jellyfin_client_id or "", "emby": args.dev_emby_client_id or ""}
        for key, value in ids.items():
            if value and not CLIENT_ID.match(value):
                raise PackageError(f"--dev-{key}-client-id must be an OAuth client id (mpc_...)")
        notes = "Development build. Not for release."
        timestamp = "2026-01-01T00:00:00Z"

    out = Path(args.out) if args.out else ROOT / "artifacts" / (VERSION if release else f"{VERSION}-dev")
    if out.exists():
        raise PackageError(f"{out} exists: choose a new --out")
    dev = not release
    with tempfile.TemporaryDirectory(prefix="mp-package-") as tmp:
        scratch = Path(tmp)
        jellyfin = build_twice(JELLYFIN, ids["jellyfin"], release, scratch)
        emby = build_twice(EMBY, ids["emby"], release, scratch)

    jellyfin_zip = deterministic_zip(jellyfin)
    if jellyfin_zip != deterministic_zip(dict(reversed(list(jellyfin.items())))):
        raise PackageError("the Jellyfin zip depends on entry order")
    emby_dll = emby["MovieParadise.Emby.dll"]
    emby_zip = deterministic_zip({"MovieParadise.Emby.dll": emby_dll, "RELEASE-NOTES.md": notes.encode()})

    write(out / "jellyfin" / jellyfin_zip_name(dev), jellyfin_zip)
    write(out / "emby" / ("MovieParadise.Emby.dll" if release else "MovieParadise.Emby-dev.dll"), emby_dll)
    write(out / "emby" / emby_zip_name(dev), emby_zip)
    if release:
        write(out / "emby" / "MovieParadise.Emby.dll.sha256", f"{sha256(emby_dll)}  MovieParadise.Emby.dll\n")
        write_json(out / "jellyfin" / "manifest.json", jellyfin_manifest(base, jellyfin_zip, timestamp, notes, dev))
        write_json(out / "emby" / "release.json", emby_release(base, emby_dll, timestamp))
        write_json(out / "client-descriptors.json", client_descriptors(base))
    elif base:
        # The one development manifest: loopback only, for the local package smoke (D2).
        write_json(out / "jellyfin" / "manifest.json", jellyfin_manifest(base, jellyfin_zip, timestamp, notes, dev))

    global_json = json.loads((ROOT / "global.json").read_text())
    write_json(
        out / "build-info.json",
        {
            "version": VERSION,
            "mode": "release" if release else ("development + smoke manifest" if base else "development"),
            "commit": git("rev-parse", "HEAD"),
            "workingTreeChanges": bool(git("status", "--porcelain")),
            "sdk": {"dotnet": run(["dotnet", "--version"], ROOT).strip(), "globalJson": global_json.get("sdk", {})},
            "clientIds": ids,
            "timestamp": timestamp,
            "compileReferences": {
                "emby": {f: sha256((EMBY_LIB / f).read_bytes()) for f in ("SQLitePCL.pretty.dll", "SQLitePCLRawEx.core.dll")}
            },
            # Not compiled into the plugin: the Emby SQLite test gate runs on these (tests/MovieParadise.Emby.Tests).
            "gateInputs": {
                "emby": {
                    f: sha256((EMBY_LIB / f).read_bytes())
                    for f in ("EmbyServer.dll", "Emby.Sqlite.dll", "libsqlite3.so.3.49.2")
                    if (EMBY_LIB / f).exists()
                }
            },
            "outputs": {
                "jellyfin": {name: sha256(data) for name, data in sorted(jellyfin.items())},
                "jellyfinZip": {"sha256": sha256(jellyfin_zip), "md5": md5(jellyfin_zip)},
                "emby": {"MovieParadise.Emby.dll": sha256(emby_dll)},
                "embyZip": {"sha256": sha256(emby_zip)},
            },
            "reproducible": "each host published twice from fresh source copies; every shipped file identical",
        },
    )
    print(f"packages written to {out}")
    return 0


def cmd_check_descriptors(args: argparse.Namespace) -> int:
    app = json.loads(Path(args.app).read_text())
    web = json.loads(Path(args.web).read_text())
    release = json.loads((Path(args.release) / "client-descriptors.json").read_text()) if args.release else None
    problems = check_descriptors(app, web, release)
    for problem in problems:
        print(problem, file=sys.stderr)
    if not problems:
        print("the descriptors agree")
    return 1 if problems else 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    build = commands.add_parser("build")
    build.add_argument("--out")
    build.add_argument("--release", action="store_true")
    build.add_argument("--jellyfin-client-id")
    build.add_argument("--emby-client-id")
    build.add_argument("--base-url")
    build.add_argument("--timestamp")
    build.add_argument("--notes")
    build.add_argument("--dev-jellyfin-client-id", help="a development OAuth client for the Jellyfin package")
    build.add_argument("--dev-emby-client-id", help="a development OAuth client for the Emby package")
    build.add_argument("--smoke-base-url", help="loopback only: a development manifest for the local package smoke")
    build.set_defaults(handler=cmd_build)
    check = commands.add_parser("check-descriptors")
    check.add_argument("app")
    check.add_argument("web")
    check.add_argument("--release")
    check.set_defaults(handler=cmd_check_descriptors)
    args = parser.parse_args(argv)
    try:
        return args.handler(args)
    except PackageError as error:
        print(f"package.py: {error}", file=sys.stderr)
        return 2


if __name__ == "__main__":
    sys.exit(main())
