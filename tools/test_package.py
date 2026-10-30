"""Unit tests for tools/package.py's pure parts (7.0.0 Phase D1). Run: python3 -m unittest tools/test_package.py"""

import hashlib
import io
import json
import sys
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
