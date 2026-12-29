"""Closed Prime payload verification and Rook-owned runtime publication.

This module uses only the standard library. Incoming runtime code is data,
never part of verification or promotion.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import stat
import sys
import uuid
from collections.abc import Mapping, Sequence
from dataclasses import dataclass
from pathlib import Path, PurePosixPath


UPSTREAM_COMMIT = "c718bf3c30fd8da206ed551837cbb54f7ad15948"
PRIME_COMMIT = "08c2610b4822af1b37350c8f03f3281a19311b59"
UPSTREAM_COMMIT_V2 = "821925f705ce9f20ac8a9d5a0ff1ec834d89d01c"
PRIME_COMMIT_V2 = "6ddc30e21680fe34a53099b0b7fbb13535242c27"
KERNEL_PYTHON_VERSION = "3.11.9"
KERNEL_MANIFEST_FILENAME = "prime-kernel-manifest.json"
UV_SOURCE = "https://github.com/astral-sh/uv/releases/download/0.12.3/uv-x86_64-pc-windows-msvc.zip"
UV_ARCHIVE_SHA256 = "B23350C79E8AD0192B8124AF13A0F17E8D4E4549524785E1AEF389AE5A06990E"
MAX_MANIFEST_BYTES = 16 * 1024 * 1024
MAX_ROOT_SKILL_UTF8_BYTES = 16 * 1024
ROOK_SKILL_FILES = (
    "SKILL.md", "references/grasshopper.md", "references/receipts-and-evidence.md", "references/speckle.md"
)
GRASSHOPPER_SKILL_FILES = ("SKILL.md", "pyproject.toml", "src/gh/__init__.py", "src/gh/inrhino.py")
MAX_FILE_ROWS = 100_000
ID_PATTERN = re.compile(r"[A-F0-9]{64}\Z")
COMMIT_PATTERN = re.compile(r"[a-f0-9]{40}\Z")
# Compatibility constraints are independent of the pins used for new assembly.
FIXED_FIELDS = {
    "schemaVersion": 1, "platform": "windows", "architecture": "amd64",
    "acpProtocolVersion": 1, "pythonAcpSdkVersion": "0.12.1", "executable": "pi.exe",
    "goalSkill": "skills/goal", "rookSkill": "skills/rook-full", "claimKeyVersion": 1,
}
FIXED_FIELDS_V2 = {
    "schemaVersion": 2, "platform": "windows", "architecture": "amd64",
    "acpProtocolVersion": 1, "pythonAcpSdkVersion": "0.12.1", "executable": "prime-agent.exe",
    "goalSkill": "skills/goal", "rookSkill": "skills/rook-full", "claimKeyVersion": 1,
    "kernelPythonVersion": KERNEL_PYTHON_VERSION,
}
REQUIRED_FILES_V2 = {
    "prime-agent.exe",
    "package.json",
    "README.md",
    "LICENSE",
    "THIRD-PARTY-NOTICES.txt",
    "models.bundled.json",
    "mcp-services.bundled.json",
    "skills/goal/SKILL.md",
    "skills/goal/pyproject.toml",
    "skills/rook-full/SKILL.md",
    "prime-agent-runtime/pyproject.toml",
    "prime-agent-runtime/src/rlm/__init__.py",
    "prime-agent-runtime/src/rlm/repl.py",
    "notices/prime-agent/LICENSE",
    "notices/prime-agent/THIRD-PARTY-NOTICES.txt",
}
UV = {
    "version": "0.12.3", "executable": "tools/uv/uv.exe", "source": UV_SOURCE,
    "sourceArchiveSha256": UV_ARCHIVE_SHA256,
    "licenses": ["tools/uv/LICENSE-APACHE", "tools/uv/LICENSE-MIT"],
}


class RuntimeUnavailable(RuntimeError):
    code = "runtime_unavailable"

    def __init__(self, detail: str):
        super().__init__(f"{self.code}: {detail}")


@dataclass(frozen=True)
class RuntimeManifestMetadata:
    acp_protocol_version: int
    python_acp_sdk_version: str
    rook_skill_manifest_sha256: str


@dataclass(frozen=True)
class VerifiedRuntimePayload:
    root: Path
    runtime_id: str
    manifest: Mapping[str, object]
    rook_skill_system_prompt: str
    grasshopper_skill_system_prompt: str | None = None


def canonical_json_bytes(value: object) -> bytes:
    return (json.dumps(value, ensure_ascii=False, allow_nan=False, sort_keys=True, separators=(",", ":")) + "\n").encode("utf-8", "strict")


def sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest().upper()


def safe_relative_path(value: object) -> str:
    if type(value) is not str or not value or "\\" in value or ":" in value:
        raise RuntimeUnavailable("manifest path is invalid")
    path = PurePosixPath(value)
    if path.is_absolute() or path.as_posix() != value:
        raise RuntimeUnavailable("manifest path is not canonical")
    for part in path.parts:
        if (part in {".", ".."} or part.rstrip(" .") != part
                or any(ord(c) < 32 or c in '<>"|?*' for c in part)
                or re.fullmatch(r"(?i:con|prn|aux|nul|com[1-9]|lpt[1-9])", part.split(".")[0])):
            raise RuntimeUnavailable("manifest path is invalid on Windows")
    try:
        value.encode("utf-8", "strict")
    except UnicodeError as exc:
        raise RuntimeUnavailable("manifest path contains invalid Unicode") from exc
    return value


def require_direct_path(path: Path, *, directory: bool = False) -> Path:
    path = Path(os.path.abspath(path))
    try:
        for item in (*reversed(path.parents), path):
            info = item.lstat()
            if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                raise RuntimeUnavailable("runtime path is linked or a reparse point")
        mode = path.stat().st_mode
        if not (stat.S_ISDIR(mode) if directory else stat.S_ISREG(mode)):
            raise RuntimeUnavailable("runtime path has wrong file type")
    except OSError as exc:
        raise RuntimeUnavailable("runtime path is unavailable") from exc
    return path


def file_row(path: Path, relative: str) -> dict[str, object]:
    require_direct_path(path)
    digest = hashlib.sha256()
    length = 0
    with path.open("rb") as stream:
        for block in iter(lambda: stream.read(1024 * 1024), b""):
            length += len(block)
            digest.update(block)
    return {"path": safe_relative_path(relative), "bytes": length, "sha256": digest.hexdigest().upper()}


def payload_rows(root: Path) -> list[dict[str, object]]:
    root = require_direct_path(root, directory=True)
    rows = []
    seen: set[str] = set()
    for item in root.rglob("*"):
        relative = safe_relative_path(item.relative_to(root).as_posix())
        folded = relative.casefold()
        if folded in seen:
            raise RuntimeUnavailable("duplicate-normalized runtime path")
        seen.add(folded)
        require_direct_path(item, directory=item.is_dir())
        if item.is_dir() or relative == "runtime-manifest.json":
            continue
        rows.append(file_row(item, relative))
        if len(rows) > MAX_FILE_ROWS:
            raise RuntimeUnavailable("runtime file count exceeds limit")
    return sorted(rows, key=lambda row: row["path"])


def subtree_sha256(rows: Sequence[Mapping[str, object]], prefix: str) -> str:
    subtree = [{**row, "path": str(row["path"])[len(prefix):]} for row in rows if str(row["path"]).startswith(prefix)]
    if not subtree:
        raise RuntimeUnavailable("required runtime subtree is empty")
    return sha256_bytes(canonical_json_bytes({"files": subtree}))


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise RuntimeUnavailable("duplicate JSON key")
        result[key] = value
    return result


def _read_canonical(path: Path, limit: int) -> tuple[dict, bytes]:
    require_direct_path(path)
    try:
        with path.open("rb") as stream:
            data = stream.read(limit + 1)
        if len(data) > limit:
            raise RuntimeUnavailable("JSON exceeds byte limit")
        value = json.loads(data.decode("utf-8", "strict"), object_pairs_hook=_unique_object)
        if type(value) is not dict or canonical_json_bytes(value) != data:
            raise RuntimeUnavailable("JSON is not canonical")
        return value, data
    except (OSError, ValueError, UnicodeError, RecursionError) as exc:
        raise RuntimeUnavailable("JSON is unreadable or noncanonical") from exc


def _validate_commits(manifest: Mapping) -> tuple[str, str | None]:
    upstream, patch = manifest["upstreamCommit"], manifest["compatibilityPatchCommit"]
    if type(upstream) is not str or not COMMIT_PATTERN.fullmatch(upstream):
        raise RuntimeUnavailable("runtime upstreamCommit is invalid")
    if patch is not None and (type(patch) is not str or not COMMIT_PATTERN.fullmatch(patch)):
        raise RuntimeUnavailable("runtime compatibilityPatchCommit is invalid")
    return upstream, patch


def _validate_fixed_fields(manifest: Mapping, fixed_fields: Mapping[str, object]) -> None:
    for key, expected in fixed_fields.items():
        if type(manifest[key]) is not type(expected) or manifest[key] != expected:
            raise RuntimeUnavailable(f"runtime field {key} is unsupported")


def _validate_canonical_files(listed: object, rows: list[dict[str, object]]) -> None:
    if type(listed) is not list or not 0 < len(listed) <= MAX_FILE_ROWS:
        raise RuntimeUnavailable("manifest file list is invalid")
    previous = ""
    folded = set()
    for row in listed:
        if type(row) is not dict or set(row) != {"path", "bytes", "sha256"}:
            raise RuntimeUnavailable("manifest entry is invalid")
        path = safe_relative_path(row["path"])
        if (path <= previous or path.casefold() in folded or type(row["bytes"]) is not int or row["bytes"] < 0
                or type(row["sha256"]) is not str or not ID_PATTERN.fullmatch(row["sha256"])):
            raise RuntimeUnavailable("manifest entry is not canonical")
        previous = path
        folded.add(path.casefold())
    if listed != rows:
        raise RuntimeUnavailable("manifest file set or bytes differ")


def _validate_manifest_v1(manifest: Mapping, rows: list[dict[str, object]]) -> None:
    if set(manifest) != set(FIXED_FIELDS) | {"upstreamCommit", "compatibilityPatchCommit", "rookSkillManifestSha256", "uv", "pythonRuntime", "files"}:
        raise RuntimeUnavailable("runtime manifest keys are invalid")
    _validate_fixed_fields(manifest, FIXED_FIELDS)
    upstream, patch = _validate_commits(manifest)
    uv = manifest["uv"]
    if type(uv) is not dict or set(uv) != {"version", "executable", "source", "sourceArchiveSha256", "licenses"}:
        raise RuntimeUnavailable("runtime uv keys are invalid")
    if (type(uv["version"]) is not str or not re.fullmatch(r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)", uv["version"])
            or uv["executable"] != "tools/uv/uv.exe"
            or uv["licenses"] != ["tools/uv/LICENSE-APACHE", "tools/uv/LICENSE-MIT"]
            or uv["source"] != f"https://github.com/astral-sh/uv/releases/download/{uv['version']}/uv-x86_64-pc-windows-msvc.zip"
            or type(uv["sourceArchiveSha256"]) is not str or not ID_PATTERN.fullmatch(uv["sourceArchiveSha256"])):
        raise RuntimeUnavailable("runtime uv contract differs")
    python_runtime = manifest["pythonRuntime"]
    if type(python_runtime) is not dict or set(python_runtime) != {"root", "sourceCommit", "manifestSha256"}:
        raise RuntimeUnavailable("runtime pythonRuntime keys are invalid")
    if python_runtime != {
        "root": "dist/prime-agent-runtime", "sourceCommit": patch or upstream,
        "manifestSha256": subtree_sha256(rows, "dist/prime-agent-runtime/"),
    }:
        raise RuntimeUnavailable("runtime Python subtree identity differs")
    if manifest["rookSkillManifestSha256"] != subtree_sha256(rows, "skills/rook-full/"):
        raise RuntimeUnavailable("Rook skill manifest identity differs")
    _validate_canonical_files(manifest["files"], rows)
    names = {row["path"] for row in rows}
    required = {"pi.exe", "package.json", "README.md", "CHANGELOG.md", "skills/goal/SKILL.md",
                "skills/rook-full/SKILL.md", "tools/uv/uv.exe", "tools/uv/LICENSE-APACHE",
                "tools/uv/LICENSE-MIT", "notices/prime-agent/LICENSE"}
    if not required <= names or any(not any(str(n).startswith(p) for n in names) for p in ("assets/", "docs/", "examples/")):
        raise RuntimeUnavailable("required runtime artifact file is missing")


def _validate_manifest_v2(manifest: Mapping, rows: list[dict[str, object]]) -> None:
    if set(manifest) != set(FIXED_FIELDS_V2) | {
        "upstreamCommit", "compatibilityPatchCommit", "rookSkillManifestSha256",
        "pythonRuntime", "kernelEnv", "files",
    }:
        raise RuntimeUnavailable("runtime manifest keys are invalid")
    _validate_fixed_fields(manifest, FIXED_FIELDS_V2)
    upstream, patch = _validate_commits(manifest)
    python_runtime = manifest["pythonRuntime"]
    if type(python_runtime) is not dict or set(python_runtime) != {"root", "sourceCommit", "manifestSha256"}:
        raise RuntimeUnavailable("runtime pythonRuntime keys are invalid")
    if python_runtime != {
        "root": "prime-agent-runtime",
        "sourceCommit": patch or upstream,
        "manifestSha256": subtree_sha256(rows, "prime-agent-runtime/"),
    }:
        raise RuntimeUnavailable("runtime Python subtree identity differs")
    kernel_env = manifest["kernelEnv"]
    if type(kernel_env) is not dict or set(kernel_env) != {"kernelEnvId", "kernelLockSha256", "kernelPythonVersion"}:
        raise RuntimeUnavailable("runtime kernelEnv keys are invalid")
    if (type(kernel_env["kernelEnvId"]) is not str or not ID_PATTERN.fullmatch(kernel_env["kernelEnvId"])
            or type(kernel_env["kernelLockSha256"]) is not str or not ID_PATTERN.fullmatch(kernel_env["kernelLockSha256"])
            or type(kernel_env["kernelPythonVersion"]) is not str or kernel_env["kernelPythonVersion"] != KERNEL_PYTHON_VERSION):
        raise RuntimeUnavailable("runtime kernelEnv identity is invalid")
    if manifest["rookSkillManifestSha256"] != subtree_sha256(rows, "skills/rook-full/"):
        raise RuntimeUnavailable("Rook skill manifest identity differs")
    _validate_canonical_files(manifest["files"], rows)
    names = {row["path"] for row in rows}
    if not REQUIRED_FILES_V2 <= names:
        raise RuntimeUnavailable("required runtime artifact file is missing")


def _validate_manifest(manifest: Mapping, rows: list[dict[str, object]]) -> None:
    schema_version = manifest.get("schemaVersion")
    if type(schema_version) is not int:
        raise RuntimeUnavailable("runtime field schemaVersion is unsupported")
    if schema_version == 1:
        _validate_manifest_v1(manifest, rows)
    elif schema_version == 2:
        _validate_manifest_v2(manifest, rows)
    else:
        raise RuntimeUnavailable("runtime field schemaVersion is unsupported")


def _verified_skill_text(root: Path, rows: Sequence[Mapping[str, object]], relative: str) -> str:
    try:
        path = require_direct_path(root / relative)
        with path.open("rb") as stream:
            data = stream.read(MAX_ROOT_SKILL_UTF8_BYTES + 1)
        if len(data) > MAX_ROOT_SKILL_UTF8_BYTES:
            raise RuntimeUnavailable("root_skill_too_large")
        row = next(row for row in rows if row["path"] == relative)
        if len(data) != row["bytes"] or sha256_bytes(data) != row["sha256"]:
            raise RuntimeUnavailable("root Rook skill changed after verification")
        return data.decode("utf-8", "strict")
    except UnicodeDecodeError as exc:
        raise RuntimeUnavailable("root_skill_invalid_utf8") from exc
    except OSError as exc:
        raise RuntimeUnavailable("root Rook skill is unavailable") from exc


def _verified_root_skill(root: Path, rows: Sequence[Mapping[str, object]]) -> str:
    return _verified_skill_text(root, rows, "skills/rook-full/SKILL.md")


def _verified_grasshopper_skill(root: Path, rows: Sequence[Mapping[str, object]]) -> str | None:
    """Text of the `gh` skill, or None for a payload packaged before it existed."""
    present = {str(row["path"]) for row in rows if str(row["path"]).startswith("skills/gh/")}
    if not present:
        return None
    if not {f"skills/gh/{name}" for name in GRASSHOPPER_SKILL_FILES} <= present:
        raise RuntimeUnavailable("Grasshopper skill is incomplete")
    return _verified_skill_text(root, rows, "skills/gh/SKILL.md")


def rook_skill_source_rows(source: Path) -> list[dict[str, object]]:
    """The files of the `rook-full` skill in a source folder, ignoring local files beside them."""
    try:
        return [file_row(source / name, name) for name in sorted(ROOK_SKILL_FILES)]
    except (OSError, RuntimeUnavailable) as exc:
        raise RuntimeUnavailable("root Rook skill is incomplete") from exc


def grasshopper_skill_source_rows(source: Path) -> list[dict[str, object]]:
    """The files of the `gh` skill in a source folder, ignoring caches and local files beside them."""
    try:
        return [file_row(source / name, name) for name in sorted(GRASSHOPPER_SKILL_FILES)]
    except (OSError, RuntimeUnavailable) as exc:
        raise RuntimeUnavailable("Grasshopper skill is incomplete") from exc


def require_current_skills(manifest: Mapping[str, object], skills_source: Path) -> None:
    """Refuse a verified payload whose packed RookChat skills are not the ones in the source checkout.

    The payload is packed separately from a release, and RookChat still starts on one with old
    skills or without the `gh` skill, so nothing else notices.
    """
    packed_files = {str(row["path"]): row["sha256"] for row in manifest["files"]}
    prefixes = ["skills/rook-full/"]
    expected = {prefixes[0] + str(row["path"]): row["sha256"] for row in rook_skill_source_rows(skills_source / "rook-full")}
    # Schema 1 payloads may predate this skill; one that has it must have the current one.
    if manifest["schemaVersion"] == 2 or any(path.startswith("skills/gh/") for path in packed_files):
        prefixes.append("skills/gh/")
        expected |= {
            prefixes[1] + str(row["path"]): row["sha256"]
            for row in grasshopper_skill_source_rows(skills_source / "gh")
        }
    packed = {path: sha256 for path, sha256 in packed_files.items() if path.startswith(tuple(prefixes))}
    differences = [
        *(f"missing {path}" for path in sorted(expected.keys() - packed.keys())),
        *(f"changed {path}" for path in sorted(expected.keys() & packed.keys()) if expected[path] != packed[path]),
        *(f"no longer in the source {path}" for path in sorted(packed.keys() - expected.keys())),
    ]
    if differences:
        raise RuntimeUnavailable(
            f"packed RookChat skills differ from {skills_source}: {'; '.join(differences)}. "
            "Pack a new runtime with scripts/package-prime-acp-runtime.py."
        )


def _write_manifest_file(root: Path, manifest: Mapping[str, object], rows: list[dict[str, object]]) -> str:
    _validate_manifest(manifest, rows)
    _verified_root_skill(root, rows)
    _verified_grasshopper_skill(root, rows)
    data = canonical_json_bytes(manifest)
    if len(data) > MAX_MANIFEST_BYTES:
        raise RuntimeUnavailable("runtime manifest exceeds byte limit")
    try:
        with (root / "runtime-manifest.json").open("xb") as stream:
            stream.write(data)
    except OSError as exc:
        raise RuntimeUnavailable("runtime manifest create-only publication failed") from exc
    return sha256_bytes(data)


def create_runtime_manifest(payload_root: Path, metadata: RuntimeManifestMetadata) -> str:
    root = require_direct_path(payload_root, directory=True)
    rows = payload_rows(root)
    manifest = {
        **FIXED_FIELDS, "upstreamCommit": UPSTREAM_COMMIT, "compatibilityPatchCommit": PRIME_COMMIT,
        "acpProtocolVersion": metadata.acp_protocol_version,
        "pythonAcpSdkVersion": metadata.python_acp_sdk_version,
        "rookSkillManifestSha256": metadata.rook_skill_manifest_sha256, "uv": UV,
        "pythonRuntime": {"root": "dist/prime-agent-runtime", "sourceCommit": PRIME_COMMIT or UPSTREAM_COMMIT,
                          "manifestSha256": subtree_sha256(rows, "dist/prime-agent-runtime/")},
        "files": rows,
    }
    return _write_manifest_file(root, manifest, rows)


def create_runtime_manifest_v2(
    payload_root: Path,
    metadata: RuntimeManifestMetadata,
    *,
    kernel_env_id: str,
    kernel_lock_sha256: str,
    upstream_commit: str = UPSTREAM_COMMIT_V2,
    compatibility_patch_commit: str | None = PRIME_COMMIT_V2,
) -> str:
    root = require_direct_path(payload_root, directory=True)
    rows = payload_rows(root)
    manifest = {
        **FIXED_FIELDS_V2,
        "upstreamCommit": upstream_commit,
        "compatibilityPatchCommit": compatibility_patch_commit,
        "acpProtocolVersion": metadata.acp_protocol_version,
        "pythonAcpSdkVersion": metadata.python_acp_sdk_version,
        "rookSkillManifestSha256": metadata.rook_skill_manifest_sha256,
        "pythonRuntime": {
            "root": "prime-agent-runtime",
            "sourceCommit": compatibility_patch_commit or upstream_commit,
            "manifestSha256": subtree_sha256(rows, "prime-agent-runtime/"),
        },
        "kernelEnv": {
            "kernelEnvId": kernel_env_id,
            "kernelLockSha256": kernel_lock_sha256,
            "kernelPythonVersion": KERNEL_PYTHON_VERSION,
        },
        "files": rows,
    }
    return _write_manifest_file(root, manifest, rows)


def write_kernel_env_manifest(
    kernel_venv_root: Path,
    *,
    kernel_env_id: str,
    kernel_lock_sha256: str,
    kernel_python_version: str = KERNEL_PYTHON_VERSION,
) -> Path:
    if (type(kernel_env_id) is not str or not ID_PATTERN.fullmatch(kernel_env_id)
            or type(kernel_lock_sha256) is not str or not ID_PATTERN.fullmatch(kernel_lock_sha256)
            or type(kernel_python_version) is not str or kernel_python_version != KERNEL_PYTHON_VERSION):
        raise RuntimeUnavailable("kernel environment manifest fields are invalid")
    root = require_direct_path(kernel_venv_root, directory=True)
    pointer = root / KERNEL_MANIFEST_FILENAME
    if pointer.exists() or pointer.is_symlink():
        require_direct_path(pointer)
    data = canonical_json_bytes({
        "schemaVersion": 1,
        "kernelEnvId": kernel_env_id,
        "kernelLockSha256": kernel_lock_sha256,
        "kernelPythonVersion": kernel_python_version,
    })
    temporary = root / f".{KERNEL_MANIFEST_FILENAME}-{uuid.uuid4().hex}.tmp"
    try:
        with temporary.open("xb") as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, pointer)
    finally:
        temporary.unlink(missing_ok=True)
    return pointer


def verify_kernel_env_manifest(
    kernel_venv_root: Path,
    expected_kernel_env_id: str,
    expected_kernel_lock_sha256: str,
) -> Mapping[str, object]:
    if (type(expected_kernel_env_id) is not str or not ID_PATTERN.fullmatch(expected_kernel_env_id)
            or type(expected_kernel_lock_sha256) is not str or not ID_PATTERN.fullmatch(expected_kernel_lock_sha256)):
        raise RuntimeUnavailable("expected kernel environment identity is invalid")
    try:
        root = require_direct_path(kernel_venv_root, directory=True)
        require_direct_path(root / "Scripts/python.exe")
        manifest, _ = _read_canonical(root / KERNEL_MANIFEST_FILENAME, 4096)
    except OSError as exc:
        raise RuntimeUnavailable("kernel environment cannot be read") from exc
    if set(manifest) != {"schemaVersion", "kernelEnvId", "kernelLockSha256", "kernelPythonVersion"}:
        raise RuntimeUnavailable("kernel environment manifest keys are invalid")
    if type(manifest["schemaVersion"]) is not int or manifest["schemaVersion"] != 1:
        raise RuntimeUnavailable("kernel environment schemaVersion is unsupported")
    if (type(manifest["kernelEnvId"]) is not str or manifest["kernelEnvId"] != expected_kernel_env_id
            or type(manifest["kernelLockSha256"]) is not str or manifest["kernelLockSha256"] != expected_kernel_lock_sha256
            or type(manifest["kernelPythonVersion"]) is not str or manifest["kernelPythonVersion"] != KERNEL_PYTHON_VERSION):
        raise RuntimeUnavailable("kernel environment identity differs")
    return manifest


def verify_runtime_payload(runtime_root: Path, expected_runtime_id: str | None = None) -> VerifiedRuntimePayload:
    try:
        root = require_direct_path(runtime_root, directory=True)
        manifest, data = _read_canonical(root / "runtime-manifest.json", MAX_MANIFEST_BYTES)
        runtime_id = sha256_bytes(data)
        if expected_runtime_id is not None and (type(expected_runtime_id) is not str
                or not ID_PATTERN.fullmatch(expected_runtime_id) or expected_runtime_id != runtime_id):
            raise RuntimeUnavailable("runtime_id differs from manifest")
        rows = payload_rows(root)
        _validate_manifest(manifest, rows)
        return VerifiedRuntimePayload(
            root, runtime_id, manifest, _verified_root_skill(root, rows), _verified_grasshopper_skill(root, rows)
        )
    except OSError as exc:
        raise RuntimeUnavailable("runtime payload cannot be read") from exc


def read_current_runtime_id(prime_root: Path) -> str:
    value, _ = _read_canonical(prime_root / "current.json", 256)
    if set(value) != {"runtimeId"} or type(value["runtimeId"]) is not str or not ID_PATTERN.fullmatch(value["runtimeId"]):
        raise RuntimeUnavailable("current runtime pointer is invalid")
    return value["runtimeId"]


def publish_runtime_directory(incoming: Path, runtimes: Path, runtime_id: str) -> Path:
    """Windows directory rename is create-only; an existing sibling must verify."""
    verify_runtime_payload(incoming, runtime_id)
    runtimes.mkdir(parents=True, exist_ok=True)
    require_direct_path(runtimes, directory=True)
    if incoming.stat().st_dev != runtimes.stat().st_dev:
        raise RuntimeUnavailable("runtime publication must be same-volume")
    destination = runtimes / runtime_id
    if not destination.exists():
        try:
            incoming.rename(destination)
        except FileExistsError:
            pass
    verify_runtime_payload(destination, runtime_id)
    return destination


def promote_incoming_runtime(incoming_root: Path, prime_root: Path) -> str:
    prime = require_direct_path(prime_root, directory=True)
    incoming = require_direct_path(incoming_root, directory=True)
    if incoming.parent != prime / ".incoming":
        raise RuntimeUnavailable("incoming runtime is not a direct staging generation")
    verified = verify_runtime_payload(incoming)
    if incoming.stat().st_dev != prime.stat().st_dev:
        raise RuntimeUnavailable("runtime publication must be same-volume")
    runtime_id = verified.runtime_id
    publish_runtime_directory(incoming, prime / "runtimes", runtime_id)
    pointer = prime / "current.json"
    if pointer.exists() or pointer.is_symlink():
        require_direct_path(pointer)
    temporary = prime / f".current-{uuid.uuid4().hex}.tmp"
    try:
        with temporary.open("xb") as stream:
            stream.write(canonical_json_bytes({"runtimeId": runtime_id}))
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, pointer)
    finally:
        temporary.unlink(missing_ok=True)
    return runtime_id


def main(argv: Sequence[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    commands = parser.add_subparsers(dest="command", required=True)
    verify = commands.add_parser("verify", allow_abbrev=False)
    verify.add_argument("--runtime-root", type=Path, required=True)
    verify.add_argument("--expected-runtime-id", required=True)
    verify.add_argument(
        "--skills-source", type=Path, help="also require the packed skills to match this prime-skills folder"
    )
    promote = commands.add_parser("promote", allow_abbrev=False)
    promote.add_argument("--incoming-root", type=Path, required=True)
    promote.add_argument("--prime-root", type=Path, required=True)
    args = parser.parse_args(argv)
    try:
        if args.command == "verify":
            verified = verify_runtime_payload(args.runtime_root, args.expected_runtime_id)
            if args.skills_source is not None:
                require_current_skills(verified.manifest, args.skills_source)
            print(verified.runtime_id)
        else:
            print(promote_incoming_runtime(args.incoming_root, args.prime_root))
        return 0
    except (RuntimeUnavailable, OSError, ValueError) as exc:
        print(f"runtime_unavailable: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
