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
    jellyfin/movieparadise-jellyfin_7.0.0.0.zip   the DLLs + the license documents (Jellyfin writes its own meta.json
                                                  on install)
    jellyfin/SOURCE.md                            the package's GPL source directions, beside the zip
    emby/LICENSE                                  the MIT text, beside the bare DLL
    emby/MovieParadise.Emby.dll (+ .sha256)       the download the guides give (no archive to extract)
    emby/movieparadise-emby_7.0.0.0.zip           the DLL + RELEASE-NOTES.md + the license documents, for archives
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
import os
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
# The public repository: the Jellyfin package's SOURCE.md points at the commit it was built from (the GPL source offer).
REPO_URL = "https://github.com/movieparadiseapp/movie-paradise-jellyfin-emby"


@dataclass(frozen=True)
class RequiredSource:
    """A library the Jellyfin package requires but does not contain (the server supplies it), and where its source is.
    `assemblies`: what the shipped DLLs reference directly (empty: needed only by another entry). `packages`: the restored
    (NuGet id, version) whose nuspec must name `commit` (checked at every build). `commit_from_history`: the nuspec names
    the repository but no commit, so `commit` was found in that repository's history (`note` says how). `where`: the
    source's address when it is not `<repository>/tree/<commit>`."""
    name: str
    license: str
    repository: str
    commit: str
    assemblies: tuple[str, ...] = ()
    packages: tuple[tuple[str, str], ...] = ()
    note: str = ""
    commit_from_history: bool = False
    where: str = ""

    @property
    def address(self) -> str:
        return self.where or f"{self.repository}/tree/{self.commit}"


# Every assembly the shipped Jellyfin DLLs reference DIRECTLY is our own, part of the .NET 10 shared frameworks the server
# runs on (GPL-3.0 section 1, System Libraries), or listed here with `assemblies`; the build refuses anything else
# (check_required_sources). The entries without `assemblies` are what those libraries need in turn: every package the
# restore of the Jellyfin host and of the projects it references resolves is listed here, or brings only assemblies of
# those frameworks, or is one of BUILD_ONLY_PACKAGES; the build refuses anything else, and an entry the restore no
# longer resolves (check_source_chain).
JELLYFIN_SOURCE = "https://github.com/jellyfin/jellyfin"
JELLYFIN_COMMIT = "83d0d0e7f76e23e2e085c8ff67d28b772d35967d"
DOTNET_SOURCE = "https://github.com/dotnet/dotnet"
DOTNET_COMMIT = "0427b9abbead3fa64c6655eb4290c537397131fa"
SQLITE_CHECKIN = "d4c0e51e4aeb96955b99185ab9cde75c339e2c29c3f3f12428d364a10d782c62"
JELLYFIN_REQUIRED_SOURCES = (
    RequiredSource(
        name="Jellyfin 12.4.0 (Jellyfin.Controller, Jellyfin.Model, Jellyfin.Common, Jellyfin.Data, "
        "Jellyfin.Database.Implementations)",
        license="GPL-3.0-only",
        repository=JELLYFIN_SOURCE,
        commit=JELLYFIN_COMMIT,
        assemblies=("MediaBrowser.Controller", "MediaBrowser.Model", "MediaBrowser.Common", "Jellyfin.Data",
                    "Jellyfin.Database.Implementations"),
        packages=(("jellyfin.controller", "12.4.0"), ("jellyfin.model", "12.4.0"), ("jellyfin.common", "12.4.0"),
                  ("jellyfin.data", "12.4.0"), ("jellyfin.database.implementations", "12.4.0")),
    ),
    RequiredSource(
        name="Microsoft.Data.Sqlite 10.0.14",
        license="MIT",
        repository=DOTNET_SOURCE,
        commit=DOTNET_COMMIT,
        assemblies=("Microsoft.Data.Sqlite",),
        packages=(("microsoft.data.sqlite.core", "10.0.14"),),
    ),
    RequiredSource(
        name="Jellyfin 12.4.0, the libraries the ones above need (Jellyfin.Extensions, Jellyfin.Naming, "
        "Jellyfin.MediaEncoding.Keyframes)",
        license="GPL-3.0-only",
        repository=JELLYFIN_SOURCE,
        commit=JELLYFIN_COMMIT,
        packages=(("jellyfin.extensions", "12.4.0"), ("jellyfin.naming", "12.4.0"),
                  ("jellyfin.mediaencoding.keyframes", "12.4.0")),
    ),
    RequiredSource(
        name="Entity Framework Core 10.0.14 (needed by Jellyfin.Database.Implementations)",
        license="MIT",
        repository=DOTNET_SOURCE,
        commit=DOTNET_COMMIT,
        packages=(("microsoft.entityframeworkcore", "10.0.14"), ("microsoft.entityframeworkcore.abstractions", "10.0.14"),
                  ("microsoft.entityframeworkcore.analyzers", "10.0.14"),
                  ("microsoft.entityframeworkcore.relational", "10.0.14")),
    ),
    RequiredSource(
        name="Polly 8.7.0 (Polly, Polly.Core; needed by Jellyfin.Database.Implementations)",
        license="BSD-3-Clause",
        repository="https://github.com/App-vNext/Polly",
        commit="a824c6b9258daa2879b8fa2ea768bf06bd5e6cf0",
        packages=(("polly", "8.7.0"), ("polly.core", "8.7.0")),
    ),
    RequiredSource(
        name="Diacritics 4.1.8 (needed by Jellyfin.Extensions)",
        license="MIT",
        repository="https://github.com/thomasgalliker/Diacritics.NET",
        commit="574dc15fe66cf1706bc3d9ccb17b6ef4a25f5583",
        packages=(("diacritics", "4.1.8"),),
    ),
    RequiredSource(
        name="ICU4N 60.1.0-alpha.356 (ICU4N, ICU4N.Transliterator; needed by Jellyfin.Extensions)",
        license="Apache-2.0",
        repository="https://github.com/NightOwl888/ICU4N",
        commit="24cbe1cab43a16f1020488e766976edae4d5d238",
        packages=(("icu4n", "60.1.0-alpha.356"), ("icu4n.transliterator", "60.1.0-alpha.356")),
    ),
    RequiredSource(
        name="J2N 2.0.0 (needed by ICU4N)",
        license="Apache-2.0",
        repository="https://github.com/NightOwl888/J2N",
        commit="ca530a621b935deeb854593acba0ebd103ceb35e",
        packages=(("j2n", "2.0.0"),),
    ),
    RequiredSource(
        name="NEbml 1.1.0.5 (needed by Jellyfin.MediaEncoding.Keyframes)",
        license="MIT",
        repository="https://github.com/OlegZee/NEbml",
        commit="888179c0d146a0e292100babec3b9fba4427bc5e",
        packages=(("nebml", "1.1.0.5"),),
    ),
    RequiredSource(
        name="SQLitePCLRaw 2.1.13 (needed by Microsoft.Data.Sqlite)",
        license="Apache-2.0",
        repository="https://github.com/ericsink/SQLitePCL.raw",
        commit="0873d14f6dcb3a8537444679468499ab9f5a782a",
        packages=(("sqlitepclraw.core", "2.1.13"),),
        commit_from_history=True,
        note="its packages name the repository but no commit, and the repository has no 2.1.13 tag: this is the commit "
        "of its maint_21 branch that sets the version to 2.1.13, made on 2026-08-13, the day the packages were published",
    ),
    RequiredSource(
        name="SQLite 3.53.3 (the native library SQLitePCLRaw loads on Jellyfin 12.4)",
        license="public domain",
        repository="https://sqlite.org/src",
        commit=SQLITE_CHECKIN,
        where=f"https://sqlite.org/src/info/{SQLITE_CHECKIN}",
        note="the check-in the e_sqlite3 library of SQLitePCLRaw.lib.e_sqlite3 2.1.13 reports as its source; that "
        "package is built with https://github.com/ericsink/cb",
    ),
    RequiredSource(
        name="Microsoft.Bcl.AsyncInterfaces 8.0.0 (a build-time dependency of the portable System.Text.Json; on .NET 10 "
        "the runtime has these types)",
        license="MIT",
        repository="https://github.com/dotnet/runtime",
        commit="5535e31a712343a63f5d7d796cd874e563e5ac14",
        packages=(("microsoft.bcl.asyncinterfaces", "8.0.0"),),
    ),
)


# Restored packages that bring nothing to load (reference facades and platform tables for the netstandard2.0 libraries).
# Named one by one: a package is not taken for build tooling just because it brings no assembly.
BUILD_ONLY_PACKAGES = frozenset({("netstandard.library", "2.0.3"), ("microsoft.netcore.platforms", "1.1.0")})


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


def source_notice(commit: str, release: bool) -> str:
    """SOURCE.md of the Jellyfin package: where its complete corresponding source is."""
    if not re.fullmatch(r"[0-9a-f]{40}", commit):
        raise PackageError(f"not a full commit id: {commit!r}")
    build = "Release build" if release else "Development build (may include uncommitted changes; not for distribution)"
    lines = [
        "# Source code",
        "",
        f"Movie Paradise for Jellyfin {DISPLAY_VERSION}. {build}.",
        "",
        "Because the plugin is built against Jellyfin's GPL-3.0-only libraries, this package is distributed under the GNU",
        "General Public License, version 3 (GPL-3.0.txt). Its corresponding source, all public and kept available for as",
        "long as this package is offered:",
        "",
        "- This plugin, including the script that builds this package (tools/package.py):",
        f"  {REPO_URL}/tree/{commit}",
        "",
        "The libraries it references directly are not included here (your Jellyfin server supplies them). Their sources:",
        "",
    ]

    def entry(required: RequiredSource) -> str:
        note = f" ({required.note})" if required.note else ""
        return f"- {required.name}, {required.license}: {required.address}{note}"

    lines += [entry(required) for required in JELLYFIN_REQUIRED_SOURCES if required.assemblies]
    lines += ["", "The libraries those need in turn, also supplied by the server:", ""]
    lines += [entry(required) for required in JELLYFIN_REQUIRED_SOURCES if not required.assemblies]
    lines += [
        "",
        "Everything else the plugin or these libraries reference is part of the .NET 10 runtime and the ASP.NET Core",
        "shared framework the server runs on (System Libraries in the GPL's terms). The packager checks this list against",
        "what the build restores, every time. The project's own source code is also available under the MIT License",
        "(LICENSE).",
        "THIRD-PARTY-NOTICES.md lists every library the plugins use.",
        "",
    ]
    return "\n".join(lines)


def sdk_source_commit(nuspec: str) -> str | None:
    """The <repository commit="..."> a nuspec names, or None."""
    found = re.search(r'<repository\b[^>]*\bcommit="([0-9a-f]{40})"', nuspec)
    return found.group(1) if found else None


def check_required_sources(references: set[str], framework: set[str], packages_dir: Path) -> None:
    """Every referenced assembly is our own, a shared-framework assembly or covered by JELLYFIN_REQUIRED_SOURCES, and
    every listed package's restored nuspec names the commit the source directions give (or, for a source whose commit
    comes from the repository's history, names that repository and no other commit)."""
    listed = {name for required in JELLYFIN_REQUIRED_SOURCES for name in required.assemblies}
    unknown = sorted(r for r in references if not r.startswith("MovieParadise.") and r not in framework and r not in listed)
    if unknown:
        raise PackageError(f"the Jellyfin DLLs reference {unknown}: add their source to JELLYFIN_REQUIRED_SOURCES")
    for required in JELLYFIN_REQUIRED_SOURCES:
        for package_id, version in required.packages:
            nuspec = packages_dir / package_id / version / f"{package_id}.nuspec"
            if not nuspec.is_file():
                raise PackageError(f"{nuspec} is missing: restore the solution first")
            text = nuspec.read_text()
            named = sdk_source_commit(text)
            if required.commit_from_history and named is None:
                if f'url="{required.repository}"' not in text:
                    raise PackageError(f"{package_id} {version} does not name {required.repository} as its source")
            elif named != required.commit:
                raise PackageError(f"{package_id} {version} names source commit {named}, the notices say {required.commit}")


def restored_packages(assets: Path, seen: set[Path] | None = None) -> dict[tuple[str, str], set[str]]:
    """What the restore of a project, and of the projects it references, resolved (its obj/project.assets.json):
    (lower-case NuGet id, version) -> what the package brings: the names of its assemblies (to compile against, to run
    with, or for one runtime only) and the file names of anything native. A package a referenced project keeps private
    appears in that project's own file only, so those are read as well."""
    seen = set() if seen is None else seen
    if not assets.is_file():
        raise PackageError(f"{assets} is missing: restore the project first")
    document = json.loads(assets.read_text())
    packages: dict[tuple[str, str], set[str]] = {}
    for libraries in document["targets"].values():
        for key, info in libraries.items():
            name, version = key.split("/", 1)
            if info.get("type") == "project":
                project = (assets.parent.parent / document["libraries"][key]["path"]).resolve()
                if project not in seen:
                    seen.add(project)
                    for found, names in restored_packages(project.parent / "obj" / "project.assets.json", seen).items():
                        packages.setdefault(found, set()).update(names)
                continue
            payload = [item for part in ("compile", "runtime", "native", "runtimeTargets") for item in info.get(part, {})
                       if not item.endswith("/_._")]
            # An assembly by its name (the frameworks are compared by name); anything else by its file name, which no
            # framework assembly name equals.
            names = {Path(item).stem if item.endswith(".dll") else Path(item).name for item in payload}
            packages.setdefault((name.lower(), version), set()).update(names)
    return packages


def check_source_chain(packages: dict[tuple[str, str], set[str]], framework: set[str]) -> None:
    """The source directions cover the whole chain: every restored package is listed in JELLYFIN_REQUIRED_SOURCES, or
    brings only assemblies of the shared frameworks the server runs on, or is one of BUILD_ONLY_PACKAGES and brings
    nothing; and every package named in either list is one the restore still resolves, at that version."""
    listed = {found for required in JELLYFIN_REQUIRED_SOURCES for found in required.packages}

    def covered(found: tuple[str, str], names: set[str]) -> bool:
        if found in listed:
            return True
        if found in BUILD_ONLY_PACKAGES:
            return not names
        return bool(names) and names <= framework

    unknown = sorted(f"{name} {version}" for (name, version), names in packages.items() if not covered((name, version), names))
    if unknown:
        raise PackageError(f"the Jellyfin build restores {unknown}: add their source to JELLYFIN_REQUIRED_SOURCES")
    stale = sorted(f"{name} {version}" for name, version in (listed | BUILD_ONLY_PACKAGES) - set(packages))
    if stale:
        raise PackageError(f"tools/package.py names {stale}, which the Jellyfin build no longer restores")


def shared_framework_assemblies(major: int = 10) -> set[str]:
    """The assembly names of the newest installed Microsoft.NETCore.App and Microsoft.AspNetCore.App of `major` (the
    runtime Jellyfin 12.4 runs on)."""
    names: set[str] = set()
    for framework in ("Microsoft.NETCore.App", "Microsoft.AspNetCore.App"):
        found = []
        for line in run(["dotnet", "--list-runtimes"], ROOT).splitlines():
            match = re.match(rf"^{re.escape(framework)} ({major}\.\d+\.\d+) \[(.+)\]$", line.strip())
            if match:
                found.append((tuple(int(x) for x in match.group(1).split(".")), Path(match.group(2)) / match.group(1)))
        if not found:
            raise PackageError(f"no {framework} {major}.x runtime installed: the reference check needs it")
        names |= {dll.stem for dll in max(found)[1].glob("*.dll")}
    return names


def assembly_references(dlls: dict[str, bytes], scratch: Path) -> set[str]:
    """The assembly names the given DLLs reference (tools/assembly_refs.cs)."""
    folder = scratch / "references"
    folder.mkdir()
    for name, data in dlls.items():
        (folder / name).write_bytes(data)
    out = run(["dotnet", "run", str(ROOT / "tools" / "assembly_refs.cs"), "--", *sorted(str(folder / n) for n in dlls)], ROOT)
    return {line.split("\t")[1] for line in out.splitlines() if line.count("\t") == 2}


def nuget_packages_dir() -> Path:
    return Path(os.environ.get("NUGET_PACKAGES") or Path.home() / ".nuget" / "packages")


def committed_file(commit: str, path: str) -> bytes:
    return subprocess.run(["git", "show", f"{commit}:{path}"], cwd=ROOT, capture_output=True, check=True).stdout


def license_entries(host: Host, commit: str, release: bool, read=None) -> dict[str, bytes]:
    """The license documents a package carries next to its DLLs: LICENSE and THIRD-PARTY-NOTICES.md in both; the
    Jellyfin package also carries the GPL text and SOURCE.md. `read` gives a repository file's bytes (a release reads
    them from its commit, like its sources)."""
    read = read or (lambda path: (ROOT / path).read_bytes())
    entries = {"LICENSE": read("LICENSE"), "THIRD-PARTY-NOTICES.md": read("THIRD-PARTY-NOTICES.md")}
    if host is JELLYFIN:
        entries["GPL-3.0.txt"] = read("licenses/GPL-3.0.txt")
        entries["SOURCE.md"] = source_notice(commit, release).encode()
    return entries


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


def source_copy(destination: Path, committed_only: bool, commit: str) -> None:
    """A fresh copy of the sources: the given commit for a release (the one its notices name, read once before any
    build), the working tree (tracked and untracked, not ignored) for a development build."""
    destination.mkdir(parents=True)
    if committed_only:
        archive = subprocess.run(["git", "archive", "--format=tar", commit], cwd=ROOT, capture_output=True, check=True)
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


def build_twice(host: Host, client_id: str, committed_only: bool, scratch: Path, commit: str) -> dict[str, bytes]:
    shipped = []
    for run_index in (1, 2):
        copy = scratch / f"{host.key}-source-{run_index}"
        source_copy(copy, committed_only, commit)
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
    # Read once, before any build: the release sources are archived from exactly this commit and the notices name it.
    commit = git("rev-parse", "HEAD")
    with tempfile.TemporaryDirectory(prefix="mp-package-") as tmp:
        scratch = Path(tmp)
        jellyfin = build_twice(JELLYFIN, ids["jellyfin"], release, scratch, commit)
        emby = build_twice(EMBY, ids["emby"], release, scratch, commit)
        framework = shared_framework_assemblies()
        check_required_sources(assembly_references(jellyfin, scratch), framework, nuget_packages_dir())
        host_assets = scratch / f"{JELLYFIN.key}-source-1" / Path(JELLYFIN.project).parent / "obj" / "project.assets.json"
        check_source_chain(restored_packages(host_assets), framework)
    read = (lambda path: committed_file(commit, path)) if release else None

    jellyfin_files = {**jellyfin, **license_entries(JELLYFIN, commit, release, read)}
    jellyfin_zip = deterministic_zip(jellyfin_files)
    if jellyfin_zip != deterministic_zip(dict(reversed(list(jellyfin_files.items())))):
        raise PackageError("the Jellyfin zip depends on entry order")
    emby_dll = emby["MovieParadise.Emby.dll"]
    emby_zip = deterministic_zip(
        {"MovieParadise.Emby.dll": emby_dll, "RELEASE-NOTES.md": notes.encode(), **license_entries(EMBY, commit, release, read)}
    )

    write(out / "jellyfin" / jellyfin_zip_name(dev), jellyfin_zip)
    # Beside the downloads too: the Jellyfin source directions next to its zip, the MIT text next to the bare Emby DLL.
    write(out / "jellyfin" / "SOURCE.md", jellyfin_files["SOURCE.md"])
    write(out / "emby" / "LICENSE", license_entries(EMBY, commit, release, read)["LICENSE"])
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
            "commit": commit,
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
