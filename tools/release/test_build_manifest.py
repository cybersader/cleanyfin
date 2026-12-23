import argparse
import hashlib
import json
import subprocess
import sys
import tempfile
import unittest
from datetime import datetime, timedelta
from pathlib import Path
from unittest.mock import patch
from zipfile import ZipFile

import build_manifest as manifest


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name)
        self.packages = self.root / "packages"
        for dll in manifest.DLLS:
            (self.root / dll).write_bytes(dll.encode())
        (self.root / "unused.dll").write_bytes(b"server-provided dependency")

    def build(self, version="0.2.0", previous=None, changelog=""):
        for target in manifest.TARGETS:
            manifest.package(version, target, self.root, self.packages)
        return manifest.catalog(version, "owner/project", self.packages, previous or [], changelog)

    def test_cli_package_and_catalog_round_trip(self):
        def run(*args):
            return subprocess.check_output([sys.executable, "-I", manifest.__file__, *args], text=True)

        version = run("version", "v0.2.0").strip()
        self.assertEqual(version, "0.2.0")
        for target in ("10.11", "12.4"):
            run("package", "--version", version, "--target", target,
                "--binaries", self.root, "--output-dir", self.packages)
        output = self.root / "manifest.json"
        run("catalog", "--version", version, "--repository", "owner/project",
            "--packages", self.packages, "--previous", manifest.TEMPLATE, "--output", output,
            "--changelog", "  Updated playback.\r\n\n  Fixed   timing.  ")
        plugin, = json.loads(output.read_text())
        self.assertEqual([v["targetAbi"] for v in plugin["versions"]], ["12.4.0.0", "10.11.0.0"])
        for entry in plugin["versions"]:
            target = entry["targetAbi"].removesuffix(".0.0")
            name = f"cleanyfin-plugin-0.2.0-jf{target}.zip"
            path = self.packages / name
            self.assertEqual(entry["sourceUrl"], f"https://github.com/owner/project/releases/download/v0.2.0/{name}")
            self.assertEqual(entry["version"], "0.2.0.0")
            self.assertEqual(entry["changelog"], "Updated playback. Fixed timing.")
            self.assertEqual(entry["checksum"], hashlib.md5(path.read_bytes(), usedforsecurity=False).hexdigest())
            self.assertEqual(datetime.fromisoformat(entry["timestamp"].replace("Z", "+00:00")).utcoffset(), timedelta(0))
            with ZipFile(path) as archive:
                self.assertCountEqual(archive.namelist(), ["Jellyfin.Plugin.Cleanyfin.dll", "Cleanyfin.Marking.dll",
                                                          "Cleanyfin.Delivery.dll", "meta.json"])
                meta = json.loads(archive.read("meta.json"))
            for key in ("name", "guid", "category", "description", "overview", "owner"):
                self.assertEqual(meta[key], plugin[key])
            for key in ("targetAbi", "version", "timestamp"):
                self.assertEqual(meta[key], entry[key])
            self.assertEqual(meta["status"], "Active")
            self.assertIs(meta["autoUpdate"], True)

    def test_merge_numeric_order_and_replace_both_abis_without_duplicates(self):
        old = self.build("0.9.0")
        old_rows = old[0]["versions"].copy()
        old[0]["versions"].append(old_rows[0])
        other = {"guid": "another-plugin", "versions": []}
        current = self.build("0.10.0", [other, *old])
        (self.root / manifest.DLLS[0]).write_bytes(b"rebuilt")
        updated = self.build("0.10.0", current, "New notes")
        self.assertEqual(updated[1], other)
        rows = updated[0]["versions"]
        self.assertEqual(rows[2:], old_rows)
        for i, abi in enumerate(("12.4.0.0", "10.11.0.0")):
            self.assertEqual((rows[i]["version"], rows[i]["targetAbi"]), ("0.10.0.0", abi))
            self.assertEqual(rows[i]["changelog"], "New notes")
            self.assertNotEqual(rows[i]["checksum"], current[0]["versions"][i]["checksum"])

    def test_missing_or_mislabeled_packages_are_rejected(self):
        package = manifest.package("1.0.0", "12.4", self.root, self.packages)
        with self.assertRaises(FileNotFoundError):
            manifest.catalog("1.0.0", "owner/project", self.packages, [], "")
        wrong = self.packages / manifest.filename("1.0.0", "10.11")
        wrong.write_bytes(package.read_bytes())
        with self.assertRaisesRegex(ValueError, "metadata"):
            manifest.catalog("1.0.0", "owner/project", self.packages, [], "")
        with ZipFile(wrong, "a") as archive:
            archive.writestr("unexpected.dll", b"unexpected")
        with self.assertRaisesRegex(ValueError, "Invalid plugin package"):
            manifest.catalog("1.0.0", "owner/project", self.packages, [], "")

    def test_invalid_versions_are_rejected(self):
        for value in ("v1.2", "0.2.0-rc1", "1.2.3.4", "1.2.03", "1.2.65535", "v1.2.3\nextra=1", "../1.2.3"):
            with self.subTest(value=value), self.assertRaises(argparse.ArgumentTypeError):
                manifest.release_version(value)

    @patch("build_manifest.subprocess.check_output", return_value=b"[[]]")
    def test_first_deployment_never_advertises_template_downloads(self, _gh):
        plugin, = manifest.latest()
        self.assertEqual(plugin["name"], "Cleanyfin")
        self.assertEqual(plugin["versions"], [])

    @patch("build_manifest.subprocess.check_output")
    def test_fetch_latest_stable_catalog_across_pages(self, gh):
        expected = self.build()
        release = {"draft": False, "prerelease": False, "published_at": "2026-01-02T00:00:00Z",
                   "assets": [{"name": "manifest.json", "id": 42}]}
        pages = [[dict(release, draft=True, published_at=None), dict(release, prerelease=True),
                  dict(release, assets=[]), dict(release, published_at="2026-01-01T00:00:00Z",
                                                assets=[{"name": "manifest.json", "id": 7}])], [release]]
        gh.side_effect = [json.dumps(pages), json.dumps(expected)]
        self.assertEqual(manifest.latest(), expected)
        self.assertTrue(gh.call_args.args[0][-1].endswith("/assets/42"))

    @patch("build_manifest.subprocess.check_output", side_effect=subprocess.CalledProcessError(1, "gh"))
    def test_fetch_failure_cannot_reset_catalog_history(self, _gh):
        with self.assertRaises(subprocess.CalledProcessError):
            manifest.latest()


if __name__ == "__main__":
    unittest.main()
