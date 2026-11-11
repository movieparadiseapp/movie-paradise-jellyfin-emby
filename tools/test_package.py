"""Unit tests for tools/package.py's pure parts (7.0.0 Phase D1). Run: python3 -m unittest tools/test_package.py"""

import contextlib
import hashlib
import io
import json
import sys
import tempfile
import unittest
import zipfile
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import package  # noqa: E402

BASE = "https://downloads.example.org/movieparadise/7.0.0"
CLIENT = "mpc_" + "A" * 49


class SelectShipped(unittest.TestCase):
    ALLOW = ("A.dll", "B.dll")

    def test_known_build_products_are_dropped_and_the_rest_is_exactly_the_allowlist(self):
        files = {"A.dll": b"a", "B.dll": b"b", "A.pdb": b"x", "A.deps.json": b"{}"}
        self.assertEqual(package.select_shipped(files, self.ALLOW), {"A.dll": b"a", "B.dll": b"b"})

    def test_a_missing_file_fails(self):
        with self.assertRaisesRegex(package.PackageError, r"missing \['B.dll'\]"):
            package.select_shipped({"A.dll": b"a"}, self.ALLOW)

    def test_an_unexpected_assembly_native_library_or_folder_fails(self):
        for extra in ("Jellyfin.Controller.dll", "libsqlite3.so", "runtimes/linux-x64/native/e_sqlite3.so", "notes.txt"):
            with self.assertRaisesRegex(package.PackageError, "unexpected", msg=extra):
                package.select_shipped({"A.dll": b"a", "B.dll": b"b", extra: b"?"}, self.ALLOW)

    def test_the_real_allowlists(self):
        self.assertEqual(package.EMBY.allowlist, ("MovieParadise.Emby.dll",))
        self.assertIn("MovieParadise.Sync.Sqlite.dll", package.JELLYFIN.allowlist)
        self.assertEqual(len(package.JELLYFIN.allowlist), 6)


class DeterministicZip(unittest.TestCase):
    def test_same_entries_same_bytes_whatever_the_order(self):
        a = package.deterministic_zip({"b.dll": b"2", "a.dll": b"1"})
        b = package.deterministic_zip({"a.dll": b"1", "b.dll": b"2"})
        self.assertEqual(a, b)

    def test_entries_are_sorted_with_a_fixed_time_and_mode(self):
        archive = zipfile.ZipFile(io.BytesIO(package.deterministic_zip({"b.dll": b"2", "a.dll": b"1"})))
        self.assertEqual([i.filename for i in archive.infolist()], ["a.dll", "b.dll"])
        for info in archive.infolist():
            self.assertEqual(info.date_time, package.ZIP_TIME)
            self.assertEqual(info.external_attr >> 16, package.ZIP_MODE)
        self.assertEqual(archive.read("a.dll"), b"1")

    def test_different_contents_different_bytes(self):
        self.assertNotEqual(package.deterministic_zip({"a.dll": b"1"}), package.deterministic_zip({"a.dll": b"2"}))


class ReleaseInputs(unittest.TestCase):
    def ok(self, **over):
        values = dict(
            jellyfin_client_id=CLIENT, emby_client_id=CLIENT, base_url=BASE + "/",
            timestamp="2026-11-01T00:00:00Z", notes="Movie Paradise 7.0.0",
        )
        values.update(over)
        return package.validate_release_inputs(**values)

    def test_complete_inputs_give_the_base_without_a_trailing_slash(self):
        self.assertEqual(self.ok(), BASE)

    def test_every_missing_or_wrong_input_is_refused(self):
        for over in (
            dict(jellyfin_client_id=None),
            dict(emby_client_id=""),
            dict(emby_client_id="not-a-client"),
            dict(base_url=None),
            dict(base_url="http://downloads.example.org/x"),
            dict(base_url="https:///nohost"),
            dict(base_url=BASE + "?v=1"),
            dict(timestamp=None),
            dict(timestamp="2026-11-01"),
            dict(timestamp="now"),
            dict(notes=None),
            dict(notes="   "),
        ):
            with self.assertRaises(package.PackageError, msg=str(over)):
                self.ok(**over)


class SmokeUrl(unittest.TestCase):
    def test_loopback_only(self):
        for url in ("http://127.0.0.1:8088", "http://localhost:8088/", "http://[::1]:8088", "http://127.0.0.2:9"):
            self.assertTrue(package.validate_smoke_url(url).startswith("http"), url)
        for url in ("http://192.168.1.10:8088", "http://example.org:8088", "http://127.0.0.1", "ftp://127.0.0.1:21"):
            with self.assertRaises(package.PackageError, msg=url):
                package.validate_smoke_url(url)


class Metadata(unittest.TestCase):
    ZIP = b"zip-bytes"
    DLL = b"dll-bytes"

    def test_the_jellyfin_repository_document(self):
        doc = package.jellyfin_manifest(BASE, self.ZIP, "2026-11-01T00:00:00Z", "notes\n", dev=False)
        self.assertIsInstance(doc, list)
        self.assertEqual(len(doc), 1)
        entry = doc[0]
        self.assertEqual(entry["guid"], "4e01fb82-c4ef-4559-bcce-92242853b351")
        version = entry["versions"][0]
        self.assertEqual(version["version"], "7.0.0.0")
        self.assertEqual(version["targetAbi"], "12.4.0.0")
        self.assertEqual(version["checksum"], hashlib.md5(self.ZIP).hexdigest())
        self.assertEqual(version["sourceUrl"], f"{BASE}/jellyfin/movieparadise-jellyfin_7.0.0.0.zip")
        self.assertEqual(version["changelog"], "notes")
        self.assertEqual(version["timestamp"], "2026-11-01T00:00:00Z")

    def test_a_development_manifest_points_at_the_dev_zip(self):
        doc = package.jellyfin_manifest("http://127.0.0.1:8088", self.ZIP, "2026-01-01T00:00:00Z", "dev", dev=True)
        self.assertTrue(doc[0]["versions"][0]["sourceUrl"].endswith("movieparadise-jellyfin_7.0.0.0-dev.zip"))

    def test_the_emby_release_document(self):
        doc = package.emby_release(BASE, self.DLL, "2026-11-01T00:00:00Z")
        self.assertEqual(doc["sha256"], hashlib.sha256(self.DLL).hexdigest())
        self.assertEqual(doc["downloadUrl"], f"{BASE}/emby/MovieParadise.Emby.dll")
        self.assertEqual(doc["targetAbi"], "4.9.1.90")

    def test_the_client_descriptors_are_the_clients_format(self):
        doc = package.client_descriptors(BASE)
        self.assertEqual(doc["v"], 1)
        self.assertEqual(set(doc["plugins"]), {"jellyfin", "emby"})
        for entry in doc["plugins"].values():
            self.assertEqual(set(entry), {"pluginVersion", "supportedVersions", "installUrl"})
            self.assertTrue(entry["installUrl"].startswith("https://"))
        self.assertEqual(doc["plugins"]["jellyfin"]["installUrl"], f"{BASE}/jellyfin/manifest.json")
        self.assertEqual(doc["plugins"]["emby"]["installUrl"], f"{BASE}/emby/MovieParadise.Emby.dll")
        self.assertEqual(doc["plugins"]["jellyfin"]["supportedVersions"], "12.4")
        self.assertEqual(doc["plugins"]["emby"]["supportedVersions"], "4.9")
        json.dumps(doc)


class LicenseEntries(unittest.TestCase):
    COMMIT = "0123456789abcdef0123456789abcdef01234567"

    def test_the_jellyfin_package_carries_the_mit_license_the_gpl_and_its_source_offer(self):
        entries = package.license_entries(package.JELLYFIN, self.COMMIT, release=True)
        self.assertEqual(set(entries), {"LICENSE", "THIRD-PARTY-NOTICES.md", "GPL-3.0.txt", "SOURCE.md"})
        self.assertEqual(entries["LICENSE"], (package.ROOT / "LICENSE").read_bytes())
        self.assertIn("MIT License", entries["LICENSE"].decode())
        gpl = entries["GPL-3.0.txt"]
        # The FSF's gpl-3.0.txt, byte for byte.
        self.assertEqual(hashlib.sha256(gpl).hexdigest(), "3972dc9744f6499f0f9b2dbf76696f2ae7ad8af9b23dde66d6af86c9dfb36986")
        source = entries["SOURCE.md"].decode()
        self.assertIn(f"{package.REPO_URL}/tree/{self.COMMIT}", source)
        self.assertIn("Release build", source)
        self.assertNotIn("not for distribution", source)

    def test_the_source_directions_name_every_required_source(self):
        source = package.source_notice(self.COMMIT, release=True)
        self.assertIn(f"{package.REPO_URL}/tree/{self.COMMIT}", source)
        for required in package.JELLYFIN_REQUIRED_SOURCES:
            self.assertRegex(required.commit, r"^[0-9a-f]{40,64}$")
            self.assertIn(required.commit, required.address)
            self.assertIn(f"- {required.name}, {required.license}: {required.address}", source)
        self.assertIn("https://github.com/jellyfin/jellyfin/tree/83d0d0e7f76e23e2e085c8ff67d28b772d35967d", source)
        self.assertIn("https://github.com/dotnet/dotnet/tree/0427b9abbead3fa64c6655eb4290c537397131fa", source)
        self.assertIn("https://github.com/ericsink/SQLitePCL.raw/tree/0873d14f6dcb3a8537444679468499ab9f5a782a", source)
        self.assertIn(f"https://sqlite.org/src/info/{package.SQLITE_CHECKIN}", source)
        self.assertIn("System Libraries", source)
        self.assertNotIn("not listed yet", source)
        # The directly referenced libraries come first, the ones those need after their own heading.
        direct, _, chain = source.partition("The libraries those need in turn")
        self.assertIn("Microsoft.Data.Sqlite 10.0.14", direct)
        self.assertNotIn("Polly", direct)
        self.assertIn("Polly 8.7.0", chain)

    NUSPEC = '<package><metadata><repository type="git" url="{}" commit="{}" /></metadata></package>'
    NUSPEC_NO_COMMIT = '<package><metadata><repository type="git" url="{}" /></metadata></package>'

    def restored(self, root: Path, overrides: dict | None = None) -> None:
        """The listed packages as a restore leaves them: each nuspec names its source's commit, and a source whose
        commit comes from the repository's history names the repository only. `overrides`: package id -> nuspec text."""
        for required in package.JELLYFIN_REQUIRED_SOURCES:
            for package_id, version in required.packages:
                folder = root / package_id / version
                folder.mkdir(parents=True, exist_ok=True)
                text = (self.NUSPEC_NO_COMMIT.format(required.repository) if required.commit_from_history
                        else self.NUSPEC.format(required.repository, required.commit))
                (folder / f"{package_id}.nuspec").write_text((overrides or {}).get(package_id, text))

    def test_every_reference_must_be_ours_the_frameworks_or_listed(self):
        framework = {"System.Runtime", "netstandard", "Microsoft.Extensions.Http"}
        listed = {a for r in package.JELLYFIN_REQUIRED_SOURCES for a in r.assemblies}
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.restored(root)
            package.check_required_sources({"MovieParadise.Sync.Core", "System.Runtime", *listed}, framework, root)
            with self.assertRaisesRegex(package.PackageError, "Newtonsoft.Json"):
                package.check_required_sources({"System.Runtime", "Newtonsoft.Json"}, framework, root)

    def test_a_listed_package_must_name_the_same_commit(self):
        self.assertEqual(package.sdk_source_commit(self.NUSPEC.format("https://example.org/x", "a" * 40)), "a" * 40)
        self.assertIsNone(package.sdk_source_commit(self.NUSPEC_NO_COMMIT.format("https://example.org/x")))
        self.assertIsNone(package.sdk_source_commit("<package />"))
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.restored(root, {"jellyfin.data": self.NUSPEC.format("https://github.com/jellyfin/jellyfin", "f" * 40)})
            with self.assertRaisesRegex(package.PackageError, "jellyfin.data"):
                package.check_required_sources(set(), set(), root)
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.restored(root)
            (root / "microsoft.data.sqlite.core" / "10.0.14" / "microsoft.data.sqlite.core.nuspec").unlink()
            with self.assertRaisesRegex(package.PackageError, "missing"):
                package.check_required_sources(set(), set(), root)

    def test_a_commit_found_in_the_history_still_needs_the_package_to_name_that_repository(self):
        raw = next(r for r in package.JELLYFIN_REQUIRED_SOURCES if r.commit_from_history)
        (package_id, _), = raw.packages
        cases = {
            "names the repository, no commit": (self.NUSPEC_NO_COMMIT.format(raw.repository), None),
            "names the same commit": (self.NUSPEC.format(raw.repository, raw.commit), None),
            "names another repository": (self.NUSPEC_NO_COMMIT.format("https://example.org/fork"), "does not name"),
            "names no repository": ("<package />", "does not name"),
            "names another commit": (self.NUSPEC.format(raw.repository, "f" * 40), "names source commit"),
        }
        for label, (nuspec, refusal) in cases.items():
            with self.subTest(label), tempfile.TemporaryDirectory() as tmp:
                root = Path(tmp)
                self.restored(root, {package_id: nuspec})
                if refusal is None:
                    package.check_required_sources(set(), set(), root)
                else:
                    with self.assertRaisesRegex(package.PackageError, refusal):
                        package.check_required_sources(set(), set(), root)

    def test_only_a_source_marked_so_may_come_without_a_commit_in_its_package(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.restored(root, {"polly": self.NUSPEC_NO_COMMIT.format("https://github.com/App-vNext/Polly")})
            with self.assertRaisesRegex(package.PackageError, "polly 8.7.0 names source commit None"):
                package.check_required_sources(set(), set(), root)

    def test_the_restored_packages_name_the_pinned_commits(self):
        if not (package.nuget_packages_dir() / "jellyfin.model" / "12.4.0").is_dir():
            self.skipTest("the solution is not restored here")
        package.check_required_sources(set(), set(), package.nuget_packages_dir())

    def test_a_release_reads_its_license_documents_from_its_commit(self):
        head = package.git("rev-parse", "HEAD")
        self.assertEqual(package.committed_file(head, "README.md"), package.git("show", "HEAD:README.md").encode() + b"\n")
        seen = []
        entries = package.license_entries(package.JELLYFIN, self.COMMIT, True, read=lambda path: seen.append(path) or b"x")
        self.assertEqual(sorted(seen), ["LICENSE", "THIRD-PARTY-NOTICES.md", "licenses/GPL-3.0.txt"])
        self.assertEqual(entries["LICENSE"], b"x")

    def test_a_development_source_notice_says_so(self):
        source = package.license_entries(package.JELLYFIN, self.COMMIT, release=False)["SOURCE.md"].decode()
        self.assertIn("not for distribution", source)

    def test_the_emby_package_carries_the_mit_license_and_the_notices_only(self):
        entries = package.license_entries(package.EMBY, self.COMMIT, release=True)
        self.assertEqual(set(entries), {"LICENSE", "THIRD-PARTY-NOTICES.md"})

    def test_a_short_or_odd_commit_is_refused(self):
        for commit in ("0123456", "", self.COMMIT.upper(), self.COMMIT + "\n"):
            with self.assertRaises(package.PackageError):
                package.source_notice(commit, release=True)

    def test_no_license_document_collides_with_a_shipped_file(self):
        for host in package.HOSTS:
            self.assertFalse(set(package.license_entries(host, self.COMMIT, True)) & set(host.allowlist))


class SourceChain(unittest.TestCase):
    """The source directions cover everything the Jellyfin build restores (check_source_chain)."""

    FRAMEWORK = {"System.Runtime", "System.Text.Json", "Microsoft.Extensions.Logging"}

    def listed(self) -> dict:
        """The smallest graph that passes: every listed package, and the build-only ones bringing nothing."""
        graph = {found: {"Some.Assembly"} for r in package.JELLYFIN_REQUIRED_SOURCES for found in r.packages}
        graph.update({found: set() for found in package.BUILD_ONLY_PACKAGES})
        return graph

    def test_the_listed_packages_alone_pass(self):
        package.check_source_chain(self.listed(), self.FRAMEWORK)

    def test_framework_packages_need_no_entry(self):
        graph = self.listed()
        graph[("system.text.json", "8.0.5")] = {"System.Text.Json"}
        graph[("microsoft.extensions.logging", "10.0.14")] = {"Microsoft.Extensions.Logging"}
        package.check_source_chain(graph, self.FRAMEWORK)

    def test_a_package_that_brings_no_assembly_is_not_taken_for_build_tooling(self):
        graph = self.listed()
        graph[("quiet.package", "1.0.0")] = set()
        with self.assertRaisesRegex(package.PackageError, r"restores \['quiet.package 1.0.0'\]"):
            package.check_source_chain(graph, self.FRAMEWORK)
        # Nor is a framework-named assembly enough when the package also brings something native.
        graph = self.listed()
        graph[("native.carrier", "1.0.0")] = {"System.Text.Json", "libcarrier.so"}
        with self.assertRaisesRegex(package.PackageError, r"restores \['native.carrier 1.0.0'\]"):
            package.check_source_chain(graph, self.FRAMEWORK)

    def test_a_build_only_package_must_bring_nothing_and_still_be_restored(self):
        graph = self.listed()
        graph[("netstandard.library", "2.0.3")] = {"Surprise"}
        with self.assertRaisesRegex(package.PackageError, r"restores \['netstandard.library 2.0.3'\]"):
            package.check_source_chain(graph, self.FRAMEWORK)
        graph = self.listed()
        del graph[("microsoft.netcore.platforms", "1.1.0")]
        with self.assertRaisesRegex(package.PackageError, r"names \['microsoft.netcore.platforms 1.1.0'\], which"):
            package.check_source_chain(graph, self.FRAMEWORK)

    def test_an_unlisted_library_is_refused_by_name(self):
        graph = self.listed()
        graph[("newtonsoft.json", "13.0.4")] = {"Newtonsoft.Json"}
        # One assembly outside the frameworks is enough, whatever else the package brings.
        graph[("mixed.package", "1.0.0")] = {"System.Text.Json", "Mixed.Extra"}
        with self.assertRaisesRegex(package.PackageError, r"restores \['mixed.package 1.0.0', 'newtonsoft.json 13.0.4'\]"):
            package.check_source_chain(graph, self.FRAMEWORK)

    def test_another_version_of_a_listed_library_is_refused_both_ways(self):
        graph = self.listed()
        graph[("polly", "8.8.0")] = graph.pop(("polly", "8.7.0"))
        with self.assertRaisesRegex(package.PackageError, r"restores \['polly 8.8.0'\]"):
            package.check_source_chain(graph, self.FRAMEWORK)

    def test_an_entry_the_build_no_longer_restores_is_refused(self):
        graph = self.listed()
        del graph[("nebml", "1.1.0.5")]
        with self.assertRaisesRegex(package.PackageError, r"names \['nebml 1.1.0.5'\], which the Jellyfin build no longer"):
            package.check_source_chain(graph, self.FRAMEWORK)

    def assets(self, folder: Path, libraries: dict, targets: dict) -> Path:
        path = folder / "obj" / "project.assets.json"
        path.parent.mkdir(parents=True)
        path.write_text(json.dumps({"targets": targets, "libraries": libraries}))
        return path

    def test_the_graph_is_read_from_the_host_and_from_the_projects_it_references(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            # The adapter keeps one package private: only its own restore names it.
            self.assets(root / "Adapter", {}, {".NETStandard,Version=v2.0": {
                "Private.Package/1.0.0": {"type": "package", "compile": {"lib/netstandard2.0/Private.dll": {}}},
                "Tooling.Only/2.0.0": {"type": "package", "compile": {"lib/netstandard2.0/_._": {}}},
                "Native.Carrier/4.0.0": {"type": "package", "native": {"runtimes/linux-x64/native/libcarrier.so": {}},
                                         "runtimeTargets": {"runtimes/win/lib/net10.0/Carrier.Windows.dll": {"rid": "win"}}},
            }})
            host = self.assets(root / "Host", {"Adapter/1.0.0": {"type": "project", "path": "../Adapter/Adapter.csproj"}}, {
                "net10.0": {
                    "Adapter/1.0.0": {"type": "project"},
                    "Some.Sdk/3.1.0": {"type": "package", "compile": {"lib/net10.0/Some.Sdk.dll": {}},
                                       "runtime": {"lib/net10.0/Some.Sdk.dll": {}, "lib/net10.0/Some.Extra.dll": {}}},
                },
                # A second target of the same project adds to the same package's assemblies.
                "net10.0/linux-x64": {"Some.Sdk/3.1.0": {"type": "package", "runtime": {"lib/net10.0/Some.Native.Shim.dll": {}}}},
            })
            self.assertEqual(package.restored_packages(host), {
                ("some.sdk", "3.1.0"): {"Some.Sdk", "Some.Extra", "Some.Native.Shim"},
                ("private.package", "1.0.0"): {"Private"},
                ("tooling.only", "2.0.0"): set(),
                ("native.carrier", "4.0.0"): {"libcarrier.so", "Carrier.Windows"},
            })

    def test_a_project_that_was_not_restored_is_refused(self):
        with tempfile.TemporaryDirectory() as tmp:
            host = self.assets(Path(tmp) / "Host", {"Gone/1.0.0": {"type": "project", "path": "../Gone/Gone.csproj"}},
                               {"net10.0": {"Gone/1.0.0": {"type": "project"}}})
            with self.assertRaisesRegex(package.PackageError, "Gone/obj/project.assets.json is missing"):
                package.restored_packages(host)

    def test_the_restored_solution_is_covered(self):
        host = package.ROOT / Path(package.JELLYFIN.project).parent / "obj" / "project.assets.json"
        if not host.is_file():
            self.skipTest("the solution is not restored here")
        graph = package.restored_packages(host)
        # The adapter's private SQLite reference is in the graph: reading the host's file alone would miss it.
        self.assertIn(("microsoft.data.sqlite.core", "10.0.14"), graph)
        self.assertIn(("sqlitepclraw.core", "2.1.13"), graph)
        package.check_source_chain(graph, package.shared_framework_assemblies())

    def test_the_named_sqlite_check_in_is_the_one_inside_sqlitepclraw_lib_e_sqlite3_2_1_13(self):
        library = (package.nuget_packages_dir() / "sqlitepclraw.lib.e_sqlite3" / "2.1.13" / "runtimes" / "linux-x64" /
                   "native" / "libe_sqlite3.so")
        if not library.is_file():
            self.skipTest("SQLitePCLRaw.lib.e_sqlite3 2.1.13 is not restored here")
        data = library.read_bytes()
        # SQLite's own source id: "<date> <time> <check-in>".
        self.assertIn(b"2026-06-26 20:14:12 " + package.SQLITE_CHECKIN.encode(), data)
        self.assertIn(b"3.53.3\0", data)


class CheckDescriptors(unittest.TestCase):
    EMPTY = {"v": 1, "plugins": {}}

    def test_equal_files_agree(self):
        self.assertEqual(package.check_descriptors(self.EMPTY, dict(self.EMPTY), None), [])

    def test_different_files_disagree(self):
        published = package.client_descriptors(BASE)
        self.assertTrue(package.check_descriptors(self.EMPTY, published, None))

    def test_the_release_must_match(self):
        published = package.client_descriptors(BASE)
        self.assertEqual(package.check_descriptors(published, published, published), [])
        self.assertTrue(package.check_descriptors(self.EMPTY, self.EMPTY, published))


class CompareBuilds(unittest.TestCase):
    def test_identical_builds_pass_and_any_difference_fails(self):
        package.compare_builds({"a": b"1"}, {"a": b"1"}, "jellyfin")
        with self.assertRaisesRegex(package.PackageError, "not reproducible"):
            package.compare_builds({"a": b"1"}, {"a": b"2"}, "jellyfin")
        with self.assertRaisesRegex(package.PackageError, "different files"):
            package.compare_builds({"a": b"1"}, {"b": b"1"}, "jellyfin")


class Arguments(unittest.TestCase):
    def test_release_only_flags_are_refused_on_a_development_build(self):
        self.assertEqual(package.main(["build", "--base-url", BASE, "--out", "/nonexistent/never"]), 2)

    def test_a_smoke_url_is_refused_on_a_release(self):
        self.assertEqual(
            package.main(
                [
                    "build", "--release", "--jellyfin-client-id", CLIENT, "--emby-client-id", CLIENT,
                    "--base-url", BASE, "--timestamp", "2026-11-01T00:00:00Z", "--notes", __file__,
                    "--smoke-base-url", "http://127.0.0.1:8088",
                ]
            ),
            2,
        )


if __name__ == "__main__":
    unittest.main()
