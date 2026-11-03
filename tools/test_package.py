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
            where = f"{required.repository}/tree/{required.commit}" if required.commit else required.repository
            self.assertIn(where, source)
            self.assertIn(required.license, source)
        self.assertIn("https://github.com/jellyfin/jellyfin/tree/83d0d0e7f76e23e2e085c8ff67d28b772d35967d", source)
        self.assertIn("https://github.com/dotnet/dotnet/tree/0427b9abbead3fa64c6655eb4290c537397131fa", source)
        self.assertIn("System", source)

    NUSPEC = '<package><metadata><repository type="git" url="https://example.org/x" commit="{}" /></metadata></package>'

    def restored(self, root: Path, overrides: dict | None = None) -> None:
        for required in package.JELLYFIN_REQUIRED_SOURCES:
            for package_id, version in required.packages:
                folder = root / package_id / version
                folder.mkdir(parents=True, exist_ok=True)
                commit = (overrides or {}).get(package_id, required.commit)
                (folder / f"{package_id}.nuspec").write_text(self.NUSPEC.format(commit))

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
        self.assertEqual(package.sdk_source_commit(self.NUSPEC.format("a" * 40)), "a" * 40)
        self.assertIsNone(package.sdk_source_commit("<package />"))
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.restored(root, {"jellyfin.data": "f" * 40})
            with self.assertRaisesRegex(package.PackageError, "jellyfin.data"):
                package.check_required_sources(set(), set(), root)
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            self.restored(root)
            (root / "microsoft.data.sqlite.core" / "10.0.14" / "microsoft.data.sqlite.core.nuspec").unlink()
            with self.assertRaisesRegex(package.PackageError, "missing"):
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
    def test_a_release_build_is_blocked_until_the_source_list_is_complete(self):
        with tempfile.TemporaryDirectory() as tmp:
            notes = Path(tmp) / "notes.md"
            notes.write_text("notes\n")
            args = ["build", "--release", "--jellyfin-client-id", CLIENT, "--emby-client-id", CLIENT, "--base-url", BASE,
                    "--timestamp", "2026-11-01T00:00:00Z", "--notes", str(notes), "--out", str(Path(tmp) / "out")]
            stderr = io.StringIO()
            with contextlib.redirect_stderr(stderr):
                self.assertEqual(package.main(args), 2)
            self.assertIn("binary releases are blocked", stderr.getvalue())
            self.assertFalse((Path(tmp) / "out").exists())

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
