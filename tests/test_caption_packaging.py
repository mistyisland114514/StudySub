from __future__ import annotations

import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

ROOT = Path(__file__).resolve().parents[1]
PACKAGING = ROOT / "packaging"
sys.path.insert(0, str(PACKAGING))
import caption_package_guard as guard


class CaptionPackageGuardTests(unittest.TestCase):
    def setUp(self) -> None:
        self.validation_root = ROOT / "build" / "installer-validation"
        self.validation_root.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(prefix="package-guard-", dir=self.validation_root)
        self.root = Path(self.temp.name)

    def tearDown(self) -> None:
        self.temp.cleanup()

    def test_allows_runtime_metadata_and_public_certifi_bundle(self) -> None:
        (self.root / "StudySub.Captions.exe").write_bytes(b"app")
        (self.root / "StudySub.Captions.deps.json").write_text("{}", encoding="utf-8")
        cert = self.root / "audio-helper" / "certifi" / "cacert.pem"
        cert.parent.mkdir(parents=True)
        cert.write_text("public CA bundle", encoding="ascii")
        hashes = guard.validate_tree(self.root)
        self.assertEqual(set(hashes), {"StudySub.Captions.exe", "StudySub.Captions.deps.json", "audio-helper/certifi/cacert.pem"})

    def test_rejects_user_data_private_keys_recordings_machine_manifest_and_reports(self) -> None:
        cases = [
            "data/one.session.json", "config/translation.json", "history/old.json",
            "audio-helper/recording.wav", "identity.pfx", "private.key",
            "com.studysub.captions.json", "test-report.json", "installed-mode.flag",
        ]
        for relative in cases:
            with self.subTest(relative=relative):
                with self.assertRaises(ValueError):
                    guard.validate_payload_name(relative)
        with self.assertRaisesRegex(ValueError, "private key material"):
            guard.validate_payload_bytes("opaque.bin", b"-----BEGIN RSA PRIVATE KEY-----")

    def test_rejects_ambiguous_windows_and_archive_paths(self) -> None:
        for relative in ("../outside", "a//b", "a/./b", "a/../b", "a/name:stream", "a/trailing.", "a/trailing ", r"C:\outside"):
            with self.subTest(relative=relative):
                with self.assertRaises(ValueError):
                    guard.validate_relative(relative)

    def test_zip_crc_safe_paths_and_hashes_match_payload(self) -> None:
        payload = self.root / "payload"
        payload.mkdir()
        (payload / "bin").mkdir()
        (payload / "bin" / "app.dll").write_bytes(b"assembly")
        (payload / "app.deps.json").write_text("{}", encoding="utf-8")
        archive = self.root / "release.zip"
        evidence = self.root / "hashes.json"
        expected = guard.validate_tree(payload)
        actual = guard.create_zip(payload, archive, "StudySub", evidence)
        self.assertEqual(len(actual), 64)
        self.assertEqual(guard.verify_zip(archive, "StudySub", expected), expected)
        with zipfile.ZipFile(archive, "r") as bundle:
            self.assertIsNone(bundle.testzip())
            self.assertTrue(all(name.startswith("StudySub/") for name in bundle.namelist()))
        relocated = self.root / "中文 空格 解压"
        extracted = guard.extract_verify(archive, relocated, "StudySub", evidence)
        self.assertEqual(extracted, expected)
        self.assertEqual((relocated / "StudySub" / "bin" / "app.dll").read_bytes(), b"assembly")

    def test_payload_root_reparse_point_is_rejected_before_resolution(self) -> None:
        with patch.object(guard, "_is_reparse", return_value=True):
            with self.assertRaisesRegex(ValueError, "regular directory"):
                guard.validate_tree(self.root)

    def test_zip_rejects_traversal(self) -> None:
        archive = self.root / "bad.zip"
        with zipfile.ZipFile(archive, "w") as bundle:
            bundle.writestr("StudySub/../outside.txt", "bad")
        with self.assertRaises(ValueError):
            guard.verify_zip(archive, "StudySub")

    def test_frozen_audio_helper_copy_checks_source_and_copy_hashes(self) -> None:
        source = self.root / "source-helper"
        source.mkdir()
        (source / "StudySub.AudioRelay.exe").write_bytes(b"helper-executable")
        internal = source / "_internal"
        internal.mkdir()
        (internal / "python312.dll").write_bytes(b"runtime")
        entries = []
        for path in sorted(source.rglob("*")):
            if path.is_file():
                data = path.read_bytes()
                entries.append({"path": path.relative_to(source).as_posix(), "size": len(data), "sha256": hashlib.sha256(data).hexdigest()})
        manifest = self.root / "manifest.json"
        manifest.write_text(json.dumps({"fileCount": len(entries), "embeddedScript": {"sha256": "a" * 64}, "files": entries}), encoding="utf-8")
        target = self.root / "copied-helper"
        result = guard.copy_helper_from_manifest(source, target, manifest)
        self.assertEqual(result["fileCount"], 2)
        self.assertEqual(result["embeddedScriptSha256"], "a" * 64)
        self.assertEqual(guard.validate_tree(source), guard.validate_tree(target))

    def test_frozen_audio_helper_rejects_missing_extra_or_changed_files(self) -> None:
        source = self.root / "source-helper"
        source.mkdir()
        binary = source / "StudySub.AudioRelay.exe"
        binary.write_bytes(b"helper")
        digest = hashlib.sha256(binary.read_bytes()).hexdigest()
        manifest = self.root / "manifest.json"
        manifest.write_text(json.dumps({"fileCount": 1, "embeddedScript": {"sha256": "b" * 64}, "files": [{"path": binary.name, "size": 6, "sha256": digest}]}), encoding="utf-8")
        binary.write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "differ from the fixed manifest"):
            guard.copy_helper_from_manifest(source, self.root / "changed-copy", manifest)
        binary.write_bytes(b"helper")
        (source / "extra.dll").write_bytes(b"extra")
        with self.assertRaisesRegex(ValueError, "differ from the fixed manifest"):
            guard.copy_helper_from_manifest(source, self.root / "extra-copy", manifest)

    def test_helper_source_must_use_exact_pinned_source_manifest_pair(self) -> None:
        helper_037 = self.root / "dist" / "StudySub-ExtensionCompanion-0.3.7-preview-r1-win-x64" / "audio-helper"
        helper_038 = self.root / "build" / "audio-routing" / "helper-render-init-release" / "audio-helper"
        helper_049 = self.root / "build" / "audio-helper-049" / "audio-helper"
        manifest_037 = self.root / "packaging" / "audio-helper-037-source.json"
        manifest_038 = self.root / "packaging" / "audio-helper-038-source.json"
        manifest_049 = self.root / "packaging" / "audio-helper-049-source.json"
        for path in (helper_037, helper_038, helper_049):
            path.mkdir(parents=True)
        manifest_037.parent.mkdir(parents=True)
        manifest_037.write_text("{}", encoding="utf-8")
        manifest_038.write_text("{}", encoding="utf-8")
        manifest_049.write_text("{}", encoding="utf-8")
        self.assertEqual(guard.validate_helper_source_pair(self.root, helper_037, manifest_037), "037")
        self.assertEqual(guard.validate_helper_source_pair(self.root, helper_038, manifest_038), "038")
        self.assertEqual(guard.validate_helper_source_pair(self.root, helper_049, manifest_049), "049")
        with self.assertRaisesRegex(ValueError, "pinned release pairs"):
            guard.validate_helper_source_pair(self.root, helper_049, manifest_038)
        with self.assertRaisesRegex(ValueError, "pinned release pairs"):
            guard.validate_helper_source_pair(self.root, helper_038, manifest_037)
        arbitrary = self.root / "other-helper"
        arbitrary.mkdir()
        with self.assertRaisesRegex(ValueError, "pinned release pairs"):
            guard.validate_helper_source_pair(self.root, arbitrary, manifest_038)


@unittest.skipUnless(shutil.which("powershell.exe"), "Windows PowerShell 5.1 is required for CheckOnly predicate test")
class CaptionRegistrationOwnershipTests(unittest.TestCase):
    def setUp(self) -> None:
        self.validation_root = ROOT / "build" / "installer-validation"
        self.validation_root.mkdir(parents=True, exist_ok=True)
        self.temp = tempfile.TemporaryDirectory(prefix="registration-check-", dir=self.validation_root)
        self.root = Path(self.temp.name)
        self.app = self.root / "installed app"
        self.app.mkdir()
        (self.app / "StudySub.ExtensionHost.exe").write_bytes(b"host")
        self.manifest = self.app / "com.studysub.captions.json"

    def tearDown(self) -> None:
        self.temp.cleanup()

    def run_check(self, registry_path: Path, manifest_host: Path | None = None) -> dict:
        self.manifest.write_text(json.dumps({
            "name": "com.studysub.captions",
            "path": str(manifest_host or (self.app / "StudySub.ExtensionHost.exe")),
        }), encoding="utf-8")
        command = [
            "powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
            str(PACKAGING / "caption-registration-ownership.ps1"),
            "-CheckOnly", "-InstallDirectory", str(self.app),
            "-CheckRegisteredManifestPath", str(registry_path),
        ]
        result = subprocess.run(command, check=True, capture_output=True, text=True, timeout=15)
        return json.loads(result.stdout.strip().splitlines()[-1])

    def test_checkonly_accepts_owned_path_and_case_variation_without_registry_writes(self) -> None:
        result = self.run_check(self.manifest)
        self.assertTrue(result["Owned"])
        self.assertFalse(result["RegistryWrites"])
        content = json.loads(self.manifest.read_text(encoding="utf-8"))
        content["path"] = content["path"].lower()
        self.manifest.write_text(json.dumps(content), encoding="utf-8")
        result = self.run_check(self.manifest)
        self.assertTrue(result["Owned"])
        self.assertFalse(result["RegistryWrites"])

    def test_checkonly_rejects_other_installation_and_path_outside_install(self) -> None:
        other = self.root / "other" / "com.studysub.captions.json"
        other.parent.mkdir()
        other.write_text("{}", encoding="utf-8")
        result = self.run_check(other)
        self.assertFalse(result["Owned"])
        self.assertFalse(result["RegistryWrites"])
        result = self.run_check(self.manifest, other.parent / "StudySub.ExtensionHost.exe")
        self.assertFalse(result["Owned"])
        self.assertFalse(result["RegistryWrites"])


@unittest.skipUnless(shutil.which("powershell.exe"), "Windows PowerShell 5.1 is required for script encoding check")
class CaptionRegistrationScriptEncodingTests(unittest.TestCase):
    def test_windows_powershell_parses_installed_registration_script(self) -> None:
        command = (
            "$path=Join-Path (Get-Location) 'packaging\\register-caption-extension.ps1'; "
            "$tokens=$null; $errors=$null; "
            "[System.Management.Automation.Language.Parser]::ParseFile($path,[ref]$tokens,[ref]$errors) | Out-Null; "
            "if($errors.Count -gt 0){$errors | ForEach-Object {Write-Output $_.Message}; exit 1}"
        )
        result = subprocess.run(
            ["powershell.exe", "-NoProfile", "-Command", command],
            cwd=ROOT, capture_output=True, text=True, timeout=15,
        )
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
