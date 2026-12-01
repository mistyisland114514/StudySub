"""Fail-closed payload validation and reproducible ZIP verification for StudySub captions."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
from pathlib import Path, PurePosixPath
import re
import stat
import tempfile
import zipfile
import shutil


PRIVATE_SUFFIXES = {".pfx", ".p12", ".key", ".p7b", ".p7c"}
AUDIO_SUFFIXES = {".wav", ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".pcm", ".wma"}
BLOCKED_DIRS = {"data", "config", "history", "历史", "已删除", "test", "tests", "testresults", "smoke", "evidence", "coverage"}
BLOCKED_NAMES = {
    "com.studysub.captions.json", "native-messaging-host.json", "translation.json",
    ".env", ".env.local", "id_rsa", "id_ed25519", "secrets.json", "credentials.json",
    "installed-mode.flag",
}


def _sha256_bytes(value: bytes) -> str:
    return hashlib.sha256(value).hexdigest()


def _is_reparse(path: Path) -> bool:
    info = path.lstat()
    reparse = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
    return stat.S_ISLNK(info.st_mode) or bool(getattr(info, "st_file_attributes", 0) & reparse)


def validate_relative(name: str) -> PurePosixPath:
    if "\\" in name or name.startswith("/") or (len(name) >= 2 and name[1] == ":"):
        raise ValueError(f"unsafe absolute or platform-specific path: {name}")
    raw_parts = name.split("/")
    if any(part in {"", ".", ".."} for part in raw_parts):
        raise ValueError(f"unsafe relative path: {name}")
    if any(":" in part or part.endswith((".", " ")) for part in raw_parts):
        raise ValueError(f"unsafe Windows path component: {name}")
    path = PurePosixPath(name)
    return path


def validate_payload_name(name: str) -> None:
    path = validate_relative(name)
    folded_parts = [part.casefold() for part in path.parts]
    folded_name = path.name.casefold()
    if any(part in BLOCKED_DIRS for part in folded_parts[:-1]):
        raise ValueError(f"private, test, or generated directory in payload: {name}")
    if folded_name in BLOCKED_NAMES:
        raise ValueError(f"private or machine-specific file in payload: {name}")
    suffix = path.suffix.casefold()
    if suffix in PRIVATE_SUFFIXES:
        raise ValueError(f"private certificate/key in payload: {name}")
    if suffix == ".pem" and not (folded_parts[-2:] == ["certifi", "cacert.pem"]):
        raise ValueError(f"unexpected PEM file in payload: {name}")
    if suffix in AUDIO_SUFFIXES or folded_name.endswith(".session.json"):
        raise ValueError(f"recorded audio or user history in payload: {name}")
    if folded_name.endswith((".trx", ".coverage")) or folded_name.startswith(("test-", "smoke-", "evidence-")):
        raise ValueError(f"test output in payload: {name}")
    if folded_name in {"result.json", "setup-smoke.json", "test-report.json", "package-evidence.json"}:
        raise ValueError(f"test report in payload: {name}")


def validate_payload_bytes(name: str, data: bytes) -> None:
    if re.search(rb"-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----", data):
        raise ValueError(f"private key material in payload: {name}")
    if re.search(rb"(?i)(?:OPENAI_API_KEY|GOOGLE_API_KEY|API_KEY)\s*[=:]\s*['\"]?[^\s'\"]{12,}", data):
        raise ValueError(f"configured API credential in payload: {name}")


def validate_tree(root: Path) -> dict[str, str]:
    root = root.absolute()
    if _is_reparse(root) or not root.is_dir():
        raise ValueError(f"payload root is not a regular directory: {root}")
    root = root.resolve(strict=True)
    hashes: dict[str, str] = {}
    for current, dirs, files in os.walk(root, topdown=True, followlinks=False):
        parent = Path(current)
        for name in list(dirs):
            path = parent / name
            rel = path.relative_to(root).as_posix()
            validate_payload_name(rel + "/placeholder")
            if _is_reparse(path):
                raise ValueError(f"reparse directory in payload: {rel}")
        for name in files:
            path = parent / name
            rel = path.relative_to(root).as_posix()
            validate_payload_name(rel)
            if _is_reparse(path) or not path.is_file():
                raise ValueError(f"reparse or non-file payload entry: {rel}")
            data = path.read_bytes()
            validate_payload_bytes(rel, data)
            hashes[rel] = _sha256_bytes(data)
    if not hashes:
        raise ValueError("payload is empty")
    return dict(sorted(hashes.items()))


def write_evidence(root: Path, target: Path) -> dict[str, str]:
    hashes = validate_tree(root)
    target.parent.mkdir(parents=True, exist_ok=True)
    target.write_text(json.dumps({"files": hashes}, indent=2), encoding="utf-8")
    return hashes


def create_zip(root: Path, archive: Path, package_name: str, evidence: Path) -> str:
    hashes = write_evidence(root, evidence)
    archive.parent.mkdir(parents=True, exist_ok=True)
    fd, temp_name = tempfile.mkstemp(prefix=archive.name + ".", suffix=".tmp", dir=archive.parent)
    os.close(fd)
    temp = Path(temp_name)
    try:
        with zipfile.ZipFile(temp, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as output:
            for rel in hashes:
                source = root / Path(rel)
                output.write(source, (PurePosixPath(package_name) / PurePosixPath(rel)).as_posix())
        verify_zip(temp, package_name, hashes)
        temp.replace(archive)
    finally:
        temp.unlink(missing_ok=True)
    return hashlib.sha256(archive.read_bytes()).hexdigest()


def verify_zip(archive: Path, package_name: str, expected: dict[str, str] | None = None) -> dict[str, str]:
    actual: dict[str, str] = {}
    seen: set[str] = set()
    with zipfile.ZipFile(archive, "r") as source:
        bad_entry = source.testzip()
        if bad_entry is not None:
            raise ValueError(f"ZIP CRC failure: {bad_entry}")
        for info in source.infolist():
            if info.is_dir():
                continue
            filename = info.filename
            if (info.external_attr >> 16) & 0o170000 == stat.S_IFLNK:
                raise ValueError(f"ZIP contains a symbolic link: {filename}")
            safe = validate_relative(filename)
            if not safe.parts or safe.parts[0] != package_name or len(safe.parts) < 2:
                raise ValueError(f"ZIP entry is outside the expected package root: {filename}")
            rel = PurePosixPath(*safe.parts[1:]).as_posix()
            validate_payload_name(rel)
            folded = filename.casefold()
            if folded in seen:
                raise ValueError(f"duplicate ZIP path: {filename}")
            seen.add(folded)
            data = source.read(info)
            validate_payload_bytes(rel, data)
            actual[rel] = _sha256_bytes(data)
    actual = dict(sorted(actual.items()))
    if expected is not None and actual != dict(sorted(expected.items())):
        raise ValueError("ZIP file list or SHA-256 values differ from the validated payload")
    return actual


def extract_verify(archive: Path, destination: Path, package_name: str, evidence: Path) -> dict[str, str]:
    """Extract a verified archive into a fresh directory and verify the extracted tree."""
    record = json.loads(evidence.read_text(encoding="utf-8"))
    expected = record.get("files")
    if not isinstance(expected, dict) or not expected:
        raise ValueError("evidence must contain a non-empty files map")
    actual = verify_zip(archive, package_name, expected)
    destination = destination.absolute()
    package_root = destination / package_name
    if package_root.exists() or destination.exists() and any(destination.iterdir()):
        raise ValueError(f"extraction destination must be fresh: {destination}")
    package_root.mkdir(parents=True, exist_ok=True)
    with zipfile.ZipFile(archive, "r") as source:
        for info in source.infolist():
            if info.is_dir():
                continue
            safe = validate_relative(info.filename)
            target = destination.joinpath(*safe.parts)
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(source.read(info))
    extracted = validate_tree(package_root)
    if extracted != actual:
        raise ValueError("extracted file list or SHA-256 values differ from ZIP evidence")
    return extracted


def copy_helper_from_manifest(source: Path, target: Path, manifest_path: Path) -> dict[str, object]:
    """Copy a frozen helper tree only if every source and copied file matches its manifest."""
    raw_manifest = manifest_path.read_bytes()
    manifest = json.loads(raw_manifest.decode("utf-8"))
    entries = manifest.get("files")
    if not isinstance(entries, list) or not entries:
        raise ValueError("helper manifest must contain a non-empty files list")
    embedded = manifest.get("embeddedScript")
    embedded_digest = embedded.get("sha256") if isinstance(embedded, dict) else None
    if not isinstance(embedded_digest, str) or not re.fullmatch(r"[0-9a-f]{64}", embedded_digest):
        raise ValueError("helper manifest must include an embeddedScript SHA-256")
    expected_hashes: dict[str, str] = {}
    expected_sizes: dict[str, int] = {}
    seen: set[str] = set()
    for entry in entries:
        if not isinstance(entry, dict) or not isinstance(entry.get("path"), str):
            raise ValueError("malformed helper manifest entry")
        rel = validate_relative(entry["path"]).as_posix()
        folded = rel.casefold()
        digest = entry.get("sha256")
        size = entry.get("size")
        if folded in seen or not isinstance(digest, str) or not re.fullmatch(r"[0-9a-f]{64}", digest):
            raise ValueError(f"duplicate path or invalid SHA-256 in helper manifest: {rel}")
        if isinstance(size, bool) or not isinstance(size, int) or size < 0:
            raise ValueError(f"invalid size in helper manifest: {rel}")
        validate_payload_name(rel)
        seen.add(folded)
        expected_hashes[rel] = digest
        expected_sizes[rel] = size
    if manifest.get("fileCount") != len(entries):
        raise ValueError("helper manifest fileCount does not match its entries")

    source = source.absolute()
    if _is_reparse(source) or not source.is_dir():
        raise ValueError(f"helper source is not a regular directory: {source}")
    source = source.resolve(strict=True)
    actual_hashes = validate_tree(source)
    actual_sizes = {rel: (source / Path(rel)).stat().st_size for rel in actual_hashes}
    if actual_hashes != dict(sorted(expected_hashes.items())) or actual_sizes != dict(sorted(expected_sizes.items())):
        raise ValueError("helper source file set, sizes, or SHA-256 values differ from the fixed manifest")

    target = target.absolute()
    if target.exists() or target.is_symlink():
        raise ValueError(f"helper destination already exists: {target}")
    target.parent.mkdir(parents=True, exist_ok=True)
    shutil.copytree(source, target, copy_function=shutil.copy2)
    copied_hashes = validate_tree(target)
    copied_sizes = {rel: (target / Path(rel)).stat().st_size for rel in copied_hashes}
    if copied_hashes != actual_hashes or copied_sizes != actual_sizes:
        raise ValueError("copied helper file set, sizes, or SHA-256 values differ from the validated source")
    return {
        "fileCount": len(entries),
        "manifestSha256": _sha256_bytes(raw_manifest),
        "source": str(source),
        "target": str(target),
        "embeddedScriptSha256": embedded_digest,
    }


def validate_helper_source_pair(repo_root: Path, source: Path, manifest_path: Path) -> str:
    """Accept only explicitly pinned helper source and manifest pairs."""
    root = repo_root.resolve()
    allowed = {
        (root / "dist/StudySub-ExtensionCompanion-0.3.7-preview-r1-win-x64/audio-helper").resolve():
            (root / "packaging/audio-helper-037-source.json").resolve(),
        (root / "build/audio-routing/helper-render-init-release/audio-helper").resolve():
            (root / "packaging/audio-helper-038-source.json").resolve(),
        (root / "build/audio-helper-049/audio-helper").resolve():
            (root / "packaging/audio-helper-049-source.json").resolve(),
    }
    source_full = source.resolve()
    manifest_full = manifest_path.resolve()
    expected_manifest = allowed.get(source_full)
    if expected_manifest is None or manifest_full != expected_manifest:
        raise ValueError("helper source and manifest must be one of the explicitly pinned release pairs")
    if not source_full.is_dir() or not manifest_full.is_file():
        raise ValueError("pinned helper source or manifest is missing")
    return next(family for family in ("037", "038", "049") if family in expected_manifest.name)


def main() -> None:
    parser = argparse.ArgumentParser()
    commands = parser.add_subparsers(dest="command", required=True)
    tree = commands.add_parser("validate")
    tree.add_argument("--root", type=Path, required=True)
    tree.add_argument("--evidence", type=Path, required=True)
    bundle = commands.add_parser("zip")
    bundle.add_argument("--root", type=Path, required=True)
    bundle.add_argument("--archive", type=Path, required=True)
    bundle.add_argument("--package-name", required=True)
    bundle.add_argument("--evidence", type=Path, required=True)
    extraction = commands.add_parser("extract-verify")
    extraction.add_argument("--archive", type=Path, required=True)
    extraction.add_argument("--destination", type=Path, required=True)
    extraction.add_argument("--package-name", required=True)
    extraction.add_argument("--evidence", type=Path, required=True)
    helper = commands.add_parser("copy-helper")
    helper.add_argument("--source", type=Path, required=True)
    helper.add_argument("--target", type=Path, required=True)
    helper.add_argument("--manifest", type=Path, required=True)
    pair = commands.add_parser("validate-helper-pair")
    pair.add_argument("--repo-root", type=Path, required=True)
    pair.add_argument("--source", type=Path, required=True)
    pair.add_argument("--manifest", type=Path, required=True)
    args = parser.parse_args()
    if args.command == "validate":
        hashes = write_evidence(args.root, args.evidence)
        print(json.dumps({"fileCount": len(hashes), "evidence": str(args.evidence)}, indent=2))
    elif args.command == "zip":
        digest = create_zip(args.root, args.archive, args.package_name, args.evidence)
        print(json.dumps({"archive": str(args.archive), "sha256": digest}, indent=2))
    elif args.command == "extract-verify":
            hashes = extract_verify(args.archive, args.destination, args.package_name, args.evidence)
            print(json.dumps({"fileCount": len(hashes), "extractedTo": str(args.destination)}, indent=2))
    elif args.command == "copy-helper":
        print(json.dumps(copy_helper_from_manifest(args.source, args.target, args.manifest), indent=2))
    else:
        print(validate_helper_source_pair(args.repo_root, args.source, args.manifest))


if __name__ == "__main__":
    main()
