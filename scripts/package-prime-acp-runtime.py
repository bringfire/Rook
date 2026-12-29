"""Assemble one verified Prime runtime archive (schema v1 or v2) using preadmitted local inputs."""

from __future__ import annotations

import argparse
import hashlib
import io
import shutil
import stat
import sys
import tarfile
import tempfile
import zipfile
from collections.abc import Iterable, Sequence
from pathlib import Path

from rook.agent.chat.prime_runtime_artifact import (
    ID_PATTERN,
    UV,
    RuntimeManifestMetadata,
    RuntimeUnavailable,
    create_runtime_manifest,
    create_runtime_manifest_v2,
    grasshopper_skill_source_rows,
    payload_rows,
    publish_runtime_directory,
    require_direct_path,
    rook_skill_source_rows,
    safe_relative_path,
    subtree_sha256,
    verify_runtime_payload,
)


MAX_PRIME_ZIP_BYTES = 2 * 1024**3
MAX_EXTRACTED_BYTES = 8 * 1024**3
MAX_ARCHIVE_ENTRIES = 100_000
MAX_UV_ZIP_BYTES = 128 * 1024**2
MAX_LICENSE_BYTES = 1024**2
PRIME_LICENSE_SHA256 = "B288615FB31DC504623582FB790A28E6D86BC2F5C1396845AF555E43386DA5A0"
PRIME_LICENSE_V2_SHA256 = "CAFCE18C9774A282B03EA824236BACE778F35726399EF1965F89B92F99E9D18E"
UV_LICENSE_APACHE_SHA256 = "C71D239DF91726FC519C6EB72D318EC65820627232B2F796219E87DCF35D0AB4"
UV_LICENSE_MIT_SHA256 = "860E3D7A86B84E6A7012C7A635FC64DF475CEBC6CCE34DFEB73A5982EC58176C"
RESERVED = ("runtime-manifest.json", "skills/rook-full", "tools/uv", "notices/prime-agent")
RESERVED_V2 = ("runtime-manifest.json", "skills/rook-full", "skills/gh", "notices/prime-agent")
REQUIRED_FILES_V2_ARCHIVE = {
    "prime-agent.exe",
    "package.json",
    "README.md",
    "LICENSE",
    "models.bundled.json",
    "mcp-services.bundled.json",
    "skills/goal/SKILL.md",
    "skills/goal/pyproject.toml",
    "prime-agent-runtime/pyproject.toml",
    "prime-agent-runtime/src/rlm/__init__.py",
    "prime-agent-runtime/src/rlm/repl.py",
}


def bounded_file(path: Path, limit: int) -> Path:
    path = require_direct_path(path)
    if not 0 < path.stat().st_size <= limit:
        raise RuntimeUnavailable("assembly input exceeds byte limit or is empty")
    return path


def verified_input_bytes(path: Path, limit: int, expected_sha256: str) -> bytes:
    with bounded_file(path, limit).open("rb") as stream:
        data = stream.read(limit + 1)
    if not 0 < len(data) <= limit:
        raise RuntimeUnavailable("assembly input exceeds byte limit or is empty")
    if hashlib.sha256(data).hexdigest().upper() != expected_sha256:
        raise RuntimeUnavailable(f"{path.name} SHA-256 differs")
    return data


def _validate_archive_records(
    records: Iterable[tuple[str, bool, int]], label: str
) -> None:
    """Enforce entry bounds, path safety, case-insensitive uniqueness, and byte ceiling."""
    seen: dict[str, str] = {}
    explicit: set[str] = set()
    files: set[str] = set()
    total = 0
    for raw_name, is_dir, size in records:
        name = safe_relative_path(raw_name)
        if name.casefold() in explicit:
            raise RuntimeUnavailable(f"{label} contains duplicate paths")
        explicit.add(name.casefold())
        parts = name.split("/")
        for index in range(1, len(parts) + 1):
            prefix = "/".join(parts[:index])
            folded = prefix.casefold()
            if folded in seen and seen[folded] != prefix:
                raise RuntimeUnavailable(f"{label} contains case-colliding paths")
            if folded in files and index < len(parts):
                raise RuntimeUnavailable(f"{label} file collides with a directory")
            seen[folded] = prefix
        if not is_dir:
            if any(key.startswith(name.casefold() + "/") for key in seen):
                raise RuntimeUnavailable(f"{label} file collides with a directory")
            files.add(name.casefold())
        total += size
        if size < 0 or total > MAX_EXTRACTED_BYTES:
            raise RuntimeUnavailable(f"{label} expanded byte ceiling exceeded")


def admitted_entries(archive: zipfile.ZipFile) -> list[zipfile.ZipInfo]:
    entries = archive.infolist()
    if not 0 < len(entries) <= MAX_ARCHIVE_ENTRIES:
        raise RuntimeUnavailable("ZIP entry count is invalid")
    records: list[tuple[str, bool, int]] = []
    for item in entries:
        if item.orig_filename != item.filename:
            raise RuntimeUnavailable("ZIP path was normalized by the reader")
        mode = item.external_attr >> 16
        if (stat.S_IFMT(mode) not in {0, stat.S_IFREG, stat.S_IFDIR}
                or bool(item.external_attr & 0x400) or item.flag_bits & 1):
            raise RuntimeUnavailable("ZIP contains a link, special file, or encryption")
        rel = item.filename[:-1] if item.is_dir() else item.filename
        records.append((rel, item.is_dir(), item.file_size))
    _validate_archive_records(records, "ZIP")
    return entries


def _strip_single_wrapper(
    members: list[tuple[tarfile.TarInfo, str]],
) -> list[tuple[tarfile.TarInfo, str]]:
    """Strip a single common top-level wrapper directory when it wraps prime-agent.exe."""
    roots = {rel.split("/", 1)[0] for _, rel in members}
    if len(roots) != 1:
        return members
    top = next(iter(roots))
    has_root_exe = any(not item.isdir() and rel == "prime-agent.exe" for item, rel in members)
    has_nested_exe = any(not item.isdir() and rel == f"{top}/prime-agent.exe" for item, rel in members)
    if has_root_exe or not has_nested_exe:
        return members
    stripped: list[tuple[tarfile.TarInfo, str]] = []
    for item, rel in members:
        if rel == top:
            continue
        stripped.append((item, rel[len(top) + 1:]))
    return stripped


def admitted_tar_members(archive: tarfile.TarFile) -> list[tuple[tarfile.TarInfo, str]]:
    members = archive.getmembers()
    if not 0 < len(members) <= MAX_ARCHIVE_ENTRIES:
        raise RuntimeUnavailable("tar archive entry count is invalid")
    normalized: list[tuple[tarfile.TarInfo, str]] = []
    for item in members:
        if item.issym() or item.islnk() or item.type not in (
            tarfile.REGTYPE,
            tarfile.AREGTYPE,
            tarfile.DIRTYPE,
        ):
            raise RuntimeUnavailable("tar archive contains a link or non-regular entry")
        raw = item.name.rstrip("/") if item.isdir() else item.name
        if not raw or raw == ".":
            raise RuntimeUnavailable("tar archive contains an empty or root dot path")
        normalized.append((item, safe_relative_path(raw)))
    unwrapped = _strip_single_wrapper(normalized)
    if not unwrapped:
        raise RuntimeUnavailable("tar archive entry count is invalid")
    _validate_archive_records(
        [(rel, item.isdir(), item.size) for item, rel in unwrapped],
        "tar archive",
    )
    return unwrapped


def copy_stream(source, target: Path, limit: int) -> None:
    count = 0
    with target.open("xb") as output:
        while block := source.read(1024 * 1024):
            count += len(block)
            if count > limit:
                raise RuntimeUnavailable("expanded input exceeds byte limit")
            output.write(block)


def extract_complete(archive: zipfile.ZipFile, entries, root: Path) -> None:
    for item in entries:
        target = root / item.filename
        if item.is_dir():
            target.mkdir(parents=True, exist_ok=True)
        else:
            target.parent.mkdir(parents=True, exist_ok=True)
            with archive.open(item) as source:
                copy_stream(source, target, item.file_size)


def extract_tar_complete(
    archive: tarfile.TarFile,
    members: list[tuple[tarfile.TarInfo, str]],
    root: Path,
) -> None:
    for item, rel in members:
        target = root / rel
        if item.isdir():
            target.mkdir(parents=True, exist_ok=True)
        else:
            target.parent.mkdir(parents=True, exist_ok=True)
            source = archive.extractfile(item)
            if source is None:
                raise RuntimeUnavailable(f"tar entry is unreadable: {rel}")
            with source:
                copy_stream(source, target, item.size)


def copy_skill(source: Path, names: Sequence[str], destination: Path) -> None:
    """Copy only a skill's own files, so nothing local beside them is shipped."""
    for name in names:
        target = destination / name
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source / name, target)


def _write_exact_or_match(destination: Path, data: bytes, label: str) -> None:
    """Create destination with data, or verify existing extracted file matches identically."""
    if destination.exists():
        require_direct_path(destination)
        if destination.read_bytes() != data:
            raise RuntimeUnavailable(f"{label} differs from archive contents")
        return
    destination.parent.mkdir(parents=True, exist_ok=True)
    with destination.open("xb") as stream:
        stream.write(data)


def _prepare_stage(output_root: Path) -> tuple[Path, Path]:
    output = output_root.absolute()
    output.mkdir(parents=True, exist_ok=True)
    require_direct_path(output, directory=True)
    stage = Path(tempfile.mkdtemp(prefix=".incoming-", dir=output))
    return output, stage


def _extract_prime_archive(
    stream, archive_path: Path, output_root: Path, *, allow_tar: bool
) -> tuple[Path, Path, set[str]]:
    """Admit and extract a ZIP (v1/v2) or tar.gz (v2) archive from an already-hashed stream."""
    magic = stream.read(4)
    stream.seek(0)
    suffix = archive_path.name.lower()
    if magic == b"PK\x03\x04" or suffix.endswith(".zip"):
        with zipfile.ZipFile(stream) as prime:
            entries = admitted_entries(prime)
            output, stage = _prepare_stage(output_root)
            extract_complete(prime, entries, stage)
            return output, stage, {safe_relative_path(item.filename) for item in entries if not item.is_dir()}
    if allow_tar and (magic[:2] == b"\x1f\x8b" or suffix.endswith((".tar.gz", ".tgz"))):
        with tarfile.open(fileobj=stream, mode="r:gz") as prime:
            members = admitted_tar_members(prime)
            output, stage = _prepare_stage(output_root)
            extract_tar_complete(prime, members, stage)
            return output, stage, {rel for item, rel in members if not item.isdir()}
    raise RuntimeUnavailable("unsupported Prime archive format")


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--schema-version", type=int, choices=(1, 2), default=1)
    parser.add_argument(
        "--prime-zip", "--prime-archive", dest="prime_archive", required=True, type=Path
    )
    parser.add_argument(
        "--expected-prime-zip-sha256",
        "--expected-prime-sha256",
        dest="expected_prime_sha256",
        required=True,
    )
    parser.add_argument("--rook-skill", required=True, type=Path)
    parser.add_argument("--grasshopper-skill", type=Path, default=None)
    parser.add_argument("--output-runtimes-root", required=True, type=Path)
    parser.add_argument("--uv-zip", type=Path, default=None)
    parser.add_argument("--uv-license-apache", type=Path, default=None)
    parser.add_argument("--uv-license-mit", type=Path, default=None)
    parser.add_argument("--prime-license", type=Path, default=None)
    parser.add_argument("--prime-notices", type=Path, default=None)
    parser.add_argument("--kernel-env-id", default=None)
    parser.add_argument("--kernel-lock-sha256", default=None)
    args = parser.parse_args(argv)
    try:
        if not ID_PATTERN.fullmatch(args.expected_prime_sha256):
            raise RuntimeUnavailable("archive SHA-256 is invalid")
        if args.schema_version == 1:
            missing_v1 = [
                flag
                for flag, val in (
                    ("--uv-zip", args.uv_zip),
                    ("--uv-license-apache", args.uv_license_apache),
                    ("--uv-license-mit", args.uv_license_mit),
                    ("--prime-license", args.prime_license),
                )
                if val is None
            ]
            if missing_v1:
                raise RuntimeUnavailable(f"schemaVersion 1 requires {', '.join(missing_v1)}")
            expected_license_sha = PRIME_LICENSE_SHA256
        else:
            if not args.kernel_env_id or not ID_PATTERN.fullmatch(args.kernel_env_id):
                raise RuntimeUnavailable("kernelEnvId is invalid or missing")
            if not args.kernel_lock_sha256 or not ID_PATTERN.fullmatch(args.kernel_lock_sha256):
                raise RuntimeUnavailable("kernelLockSha256 is invalid or missing")
            if args.grasshopper_skill is None:
                raise RuntimeUnavailable("schemaVersion 2 requires --grasshopper-skill (the Grasshopper skill)")
            grasshopper_skill = require_direct_path(args.grasshopper_skill, directory=True)
            grasshopper_files = [str(row["path"]) for row in grasshopper_skill_source_rows(grasshopper_skill)]
            expected_license_sha = PRIME_LICENSE_V2_SHA256

        prime_archive = bounded_file(args.prime_archive, MAX_PRIME_ZIP_BYTES)
        if args.schema_version == 1:
            uv_bytes = verified_input_bytes(args.uv_zip, MAX_UV_ZIP_BYTES, UV["sourceArchiveSha256"])
            apache = verified_input_bytes(args.uv_license_apache, MAX_LICENSE_BYTES, UV_LICENSE_APACHE_SHA256)
            mit = verified_input_bytes(args.uv_license_mit, MAX_LICENSE_BYTES, UV_LICENSE_MIT_SHA256)
        else:
            uv_bytes = apache = mit = None

        notice_data: bytes | None = None
        if args.prime_license is not None:
            notice = bounded_file(args.prime_license, MAX_LICENSE_BYTES)
            notice_data = notice.read_bytes()
            if (args.schema_version == 1 and len(notice_data) != 1105) or (
                hashlib.sha256(notice_data).hexdigest().upper() != expected_license_sha
            ):
                raise RuntimeUnavailable("Prime legal notice identity differs")

        notices_txt_data: bytes | None = None
        if args.prime_notices is not None:
            notices_txt_data = bounded_file(args.prime_notices, 8 * MAX_LICENSE_BYTES).read_bytes()

        skill = require_direct_path(args.rook_skill, directory=True)
        rook_files = [str(row["path"]) for row in rook_skill_source_rows(skill)]

        # The file handle hashed here is also the archive input used for extraction.
        with prime_archive.open("rb") as stream:
            archive_hash = hashlib.file_digest(stream, "sha256").hexdigest().upper()
            if archive_hash != args.expected_prime_sha256:
                raise RuntimeUnavailable("upstream archive hash differs before extraction")
            stream.seek(0)
            if args.schema_version == 1:
                with zipfile.ZipFile(stream) as prime, zipfile.ZipFile(io.BytesIO(uv_bytes)) as uv:
                    entries = admitted_entries(prime)
                    uv_entries = admitted_entries(uv)
                    uv_exe = [item for item in uv_entries if item.filename == "uv.exe" and not item.is_dir()]
                    if len(uv_exe) != 1 or uv_exe[0].file_size > MAX_UV_ZIP_BYTES:
                        raise RuntimeUnavailable("uv archive lacks bounded Windows uv.exe")
                    output, stage = _prepare_stage(args.output_runtimes_root)
                    extract_complete(prime, entries, stage)
                    if any((stage / path).exists() for path in RESERVED):
                        raise RuntimeUnavailable("reserved assembly destination already exists")
                    names = {item.filename for item in entries if not item.is_dir()}
                    if not {"pi.exe", "package.json", "README.md", "CHANGELOG.md", "skills/goal/SKILL.md"} <= names:
                        raise RuntimeUnavailable("upstream artifact shape is incomplete")
                    for prefix in ("assets/", "docs/", "examples/", "dist/prime-agent-runtime/"):
                        if not any(name.startswith(prefix) for name in names):
                            raise RuntimeUnavailable("upstream artifact subtree is absent")
                    copy_skill(skill, rook_files, stage / "skills/rook-full")
                    tools = stage / "tools/uv"
                    tools.mkdir(parents=True)
                    with uv.open(uv_exe[0]) as source:
                        copy_stream(source, tools / "uv.exe", MAX_UV_ZIP_BYTES)
                    for data, destination in ((apache, tools / "LICENSE-APACHE"), (mit, tools / "LICENSE-MIT")):
                        with destination.open("xb") as output_stream:
                            output_stream.write(data)
                    legal = stage / "notices/prime-agent"
                    legal.mkdir(parents=True)
                    with (legal / "LICENSE").open("xb") as output_stream:
                        output_stream.write(notice_data)
            else:
                output, stage, names = _extract_prime_archive(
                    stream, prime_archive, args.output_runtimes_root, allow_tar=True
                )
                if any((stage / path).exists() for path in RESERVED_V2):
                    raise RuntimeUnavailable("reserved assembly destination already exists")
                if not REQUIRED_FILES_V2_ARCHIVE <= names:
                    raise RuntimeUnavailable("v2 artifact shape is incomplete")
                if not (stage / "THIRD-PARTY-NOTICES.txt").is_file() and notices_txt_data is None:
                    raise RuntimeUnavailable("Prime third-party notices are absent")
                copy_skill(skill, rook_files, stage / "skills/rook-full")
                copy_skill(grasshopper_skill, grasshopper_files, stage / "skills/gh")
                if notice_data is not None:
                    _write_exact_or_match(stage / "LICENSE", notice_data, "Prime LICENSE")
                else:
                    license_bytes = require_direct_path(stage / "LICENSE").read_bytes()
                    if hashlib.sha256(license_bytes).hexdigest().upper() != PRIME_LICENSE_V2_SHA256:
                        raise RuntimeUnavailable("Prime legal notice identity differs")
                    notice_data = license_bytes
                if notices_txt_data is not None:
                    _write_exact_or_match(
                        stage / "THIRD-PARTY-NOTICES.txt",
                        notices_txt_data,
                        "Prime THIRD-PARTY-NOTICES.txt",
                    )
                else:
                    notices_txt_data = require_direct_path(stage / "THIRD-PARTY-NOTICES.txt").read_bytes()
                legal = stage / "notices/prime-agent"
                legal.mkdir(parents=True)
                with (legal / "LICENSE").open("xb") as output_stream:
                    output_stream.write(notice_data)
                with (legal / "THIRD-PARTY-NOTICES.txt").open("xb") as output_stream:
                    output_stream.write(notices_txt_data)

        rows = payload_rows(stage)
        meta = RuntimeManifestMetadata(1, "0.12.1", subtree_sha256(rows, "skills/rook-full/"))
        if args.schema_version == 1:
            runtime_id = create_runtime_manifest(stage, meta)
        else:
            runtime_id = create_runtime_manifest_v2(
                stage,
                meta,
                kernel_env_id=args.kernel_env_id,
                kernel_lock_sha256=args.kernel_lock_sha256,
            )
        verify_runtime_payload(stage, runtime_id)
        destination = publish_runtime_directory(stage, output, runtime_id)
        print(destination)
        return 0
    except (OSError, RuntimeUnavailable, ValueError, zipfile.BadZipFile, tarfile.TarError, RuntimeError) as exc:
        print(f"runtime_unavailable: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
