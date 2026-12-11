"""Release smoke: verify the licence and notice files an installation actually carries (#598).

Reads installer/THIRD_PARTY_NOTICES.txt (the installed index) and installer/RookSetup.iss.
Every directly installed notice ("every installation") must exist at its installed location
with exactly the bytes of the repository file the .iss packages.
"when installed" entries (Rhino 8 plugins, Rhino 9 plugins, Prime runtime payload,
private Python runtime) are gated strictly per installed host/payload and verified by
exact SHA-256 or required existence. Writes a JSON evidence record; exits 1 on any failure.

Stdlib only; run with the staged private Python: python -I scripts/verify_installed_notices.py
"""

from __future__ import annotations

import argparse
import hashlib
import json
import os
import re
import sys
from datetime import datetime, timezone
from pathlib import Path, PureWindowsPath

REPO_ROOT = Path(__file__).resolve().parents[1]

_PACKAGE_VERSION_RE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")
_CONTROL_FILENAMES = {"manifest", "manifest.txt", "manifest.yml"}
_RESERVED_DEVICE_NAMES = (
    {"con", "prn", "aux", "nul"}
    | {f"com{i}" for i in range(1, 10)}
    | {f"lpt{i}" for i in range(1, 10)}
)


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest().upper()


_STAGED_TO_LIVE_PREFIXES = (
    (
        r"{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\.rook-stage\RookNative",
        r"{userappdata}\McNeel\Rhinoceros\8.0\Plug-ins\RookNative",
    ),
    (
        r"{userappdata}\McNeel\Rhinoceros\packages\9.0\.rook-stage\{#MyAppVersion}",
        r"{userappdata}\McNeel\Rhinoceros\packages\9.0\Rook\{#MyAppVersion}",
    ),
    (
        r"{userappdata}\Grasshopper\Libraries\.rook-stage\Rook.GhMedia",
        r"{userappdata}\Grasshopper\Libraries\Rook.GhMedia",
    ),
)

_RHINO8_HUMAN_PREFIX = "%APPDATA%\\McNeel\\Rhinoceros\\8.0\\Plug-ins\\RookNative\\"
_RHINO9_HUMAN_PREFIX = "%APPDATA%\\McNeel\\Rhinoceros\\packages\\9.0\\Rook\\<version>\\"
_RHINO9_ISS_LIVE_PREFIX = "{userappdata}\\McNeel\\Rhinoceros\\packages\\9.0\\Rook\\{#MyAppVersion}\\"


def _normalize_staged_destdir(destdir: str) -> str:
    for staged_prefix, live_prefix in _STAGED_TO_LIVE_PREFIXES:
        if destdir == staged_prefix or destdir.startswith(staged_prefix + "\\"):
            return live_prefix + destdir[len(staged_prefix):]
    return destdir


def _validate_package_version_segment(ver: str, *, container_root: Path | None = None) -> str:
    """Validate a Rhino 9 Yak package version directory segment for Windows safety."""
    if not isinstance(ver, str) or not ver:
        raise ValueError("Package version segment must be a non-empty string.")
    if ver.endswith((".", " ")):
        raise ValueError(f"Package version segment cannot end with a dot or space: {ver!r}")
    if not _PACKAGE_VERSION_RE.match(ver):
        raise ValueError(f"Package version segment contains invalid characters: {ver!r}")
    low = ver.lower()
    if low in _CONTROL_FILENAMES or low.split(".", 1)[0] in _RESERVED_DEVICE_NAMES:
        raise ValueError(f"Package version segment uses a reserved name: {ver!r}")
    if container_root is not None:
        base_resolved = container_root.resolve(strict=False)
        target_resolved = (base_resolved / ver).resolve(strict=False)
        if target_resolved.parent != base_resolved or not target_resolved.is_relative_to(base_resolved):
            raise ValueError(f"Package version segment escapes container root: {ver!r}")
    return ver


def _read_rhino9_manifest_version(manifest_txt: Path, *, container_root: Path) -> str:
    """Read Rhino 9 manifest.txt strictly: UTF-8, strip <=1 BOM and trailing CR/LF only."""
    if not manifest_txt.is_file():
        raise ValueError(f"Rhino 9 manifest.txt is not a regular file: {manifest_txt}")
    raw = manifest_txt.read_bytes().decode("utf-8", "strict")
    if raw.startswith("\ufeff"):
        raw = raw[1:]
    ver = raw.rstrip("\r\n")
    return _validate_package_version_segment(ver, container_root=container_root)


def iss_sources(iss_text: str) -> dict[str, str]:
    """installed location ({app}\\LICENSE, ...) -> .iss Source for single-file entries."""
    sources = {}
    for line in iss_text.splitlines():
        match = re.match(r'Source:\s*"([^"]+)";\s*DestDir:\s*"([^"]+)"', line.strip())
        if match and "*" not in match.group(1):
            live_dest = _normalize_staged_destdir(match.group(2))
            sources[live_dest + "\\" + PureWindowsPath(match.group(1)).name] = match.group(1)
    return sources


def index_notices(index_text: str) -> list[tuple[str, str]]:
    return [
        (m.group(1), m.group(2))
        for m in (re.fullmatch(r"\s+Notice:\s+(\S.*?)\s+\[(.+)\]", line) for line in index_text.splitlines())
        if m
    ]


def _prime_runtime_schema(runtime_dir: Path) -> int | None:
    manifest_path = runtime_dir / "runtime-manifest.json"
    if not manifest_path.is_file():
        return None
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8", errors="strict"))
    except (OSError, UnicodeError, json.JSONDecodeError):
        return None
    if not isinstance(manifest, dict):
        return None
    schema = manifest.get("schemaVersion")
    return schema if type(schema) is int and schema in (1, 2) else None


def verify(repo_root: Path, appdata: Path, localappdata: Path) -> dict:
    iss_text = (repo_root / "installer" / "RookSetup.iss").read_text(encoding="utf-8-sig")
    index_text = (repo_root / "installer" / "THIRD_PARTY_NOTICES.txt").read_text(encoding="utf-8")
    sources = iss_sources(iss_text)
    roots = {"{#RepoRoot}": repo_root, "{#FfmpegDir}": repo_root / "third_party" / "ffmpeg"}
    human_to_iss = [
        ("%LOCALAPPDATA%\\Rook\\app\\", "{app}\\"),
        ("%LOCALAPPDATA%\\", "{localappdata}\\"),
        ("%APPDATA%\\", "{userappdata}\\"),
    ]
    human_to_disk = [("%LOCALAPPDATA%\\", localappdata), ("%APPDATA%\\", appdata)]

    def on_disk(human: str) -> Path:
        for prefix, base in human_to_disk:
            if human.startswith(prefix):
                return base.joinpath(*PureWindowsPath(human[len(prefix):]).parts)
        raise ValueError(f"unknown installed root: {human}")

    def resolve_iss_expected(iss_location: str | None) -> tuple[str | None, Path | None, str | None]:
        source = sources.get(iss_location or "")
        if source is None:
            return None, None, None
        constant, relative = source.split("\\", 1)
        expected = roots[constant].joinpath(*PureWindowsPath(relative).parts)
        return source, expected, sha256(expected)

    rhino8_present = (
        appdata / "McNeel" / "Rhinoceros" / "8.0" / "Plug-ins" / "RookNative" / "RookNative.rhp"
    ).is_file()

    rook9_root = appdata / "McNeel" / "Rhinoceros" / "packages" / "9.0" / "Rook"
    rook9_manifest = rook9_root / "manifest.txt"
    rhino9_version: str | None = None
    rhino9_manifest_error: str | None = None
    rhino9_present = False
    if rook9_manifest.exists():
        try:
            rhino9_version = _read_rhino9_manifest_version(rook9_manifest, container_root=rook9_root)
            rhino9_present = (rook9_root / rhino9_version / "RookNative.rhp").is_file()
        except (OSError, UnicodeError, ValueError) as exc:
            rhino9_manifest_error = str(exc)

    results = []
    # The index itself is installed too; check it like any other direct notice.
    entries = [("%LOCALAPPDATA%\\Rook\\app\\THIRD_PARTY_NOTICES.txt", "every installation"), *index_notices(index_text)]
    for human, label in entries:
        record = {"installed": human, "label": label}
        if label.startswith("when installed"):
            mechanism = label.split(":", 1)[1].strip()
            if mechanism in {"Prime runtime payload", "Prime runtime payload v1", "Prime runtime payload v2"}:
                runtimes = on_disk(human.split("<runtime-id>")[0].rstrip("\\"))
                suffix = human.split("<runtime-id>\\", 1)[1]
                suffix_parts = PureWindowsPath(suffix).parts
                present = sorted(d for d in runtimes.iterdir() if d.is_dir()) if runtimes.is_dir() else []
                schemas = {d: _prime_runtime_schema(d) for d in present}
                invalid_manifests = [str(d) for d, schema in schemas.items() if schema is None]
                target_schema = {"Prime runtime payload v1": 1, "Prime runtime payload v2": 2}.get(mechanism)
                matching = [d for d in present if target_schema is None or schemas[d] == target_schema]
                found = [str(d.joinpath(*suffix_parts)) for d in matching if d.joinpath(*suffix_parts).is_file()]
                missing = [str(d.joinpath(*suffix_parts)) for d in matching if not d.joinpath(*suffix_parts).is_file()]
                if invalid_manifests and mechanism == "Prime runtime payload":
                    status = "invalid-manifest"
                elif missing:
                    status = "missing"
                else:
                    status = "ok"
                record.update(
                    payload_present=bool(matching),
                    found=found,
                    missing=missing,
                    invalid_manifests=invalid_manifests if mechanism == "Prime runtime payload" else [],
                    status=status,
                )
            elif mechanism == "private Python runtime":
                # Keyed on the runtime itself: the manifest's folder ({app}) exists even
                # on a plugins-only install, which has no Python runtime at all.
                path = on_disk(human)
                present = on_disk("%LOCALAPPDATA%\\Rook\\python\\cpython-3.11.9\\python.exe").is_file()
                record.update(payload_present=present,
                              status="ok" if path.is_file() or not present else "missing")
            elif mechanism == "Rhino 8 plugins":
                iss_location = (
                    "{userappdata}\\" + human[len("%APPDATA%\\"):]
                    if human.startswith(_RHINO8_HUMAN_PREFIX)
                    else None
                )
                source, expected, expected_hash = resolve_iss_expected(iss_location)
                if source is None or expected is None or expected_hash is None:
                    results.append({**record, "status": "not-in-iss"})
                    continue
                record.update(source=str(expected), expected_sha256=expected_hash, payload_present=rhino8_present)
                if not rhino8_present:
                    record["status"] = "ok"
                else:
                    installed = on_disk(human)
                    record["resolved_installed"] = str(installed)
                    if not installed.is_file():
                        record["status"] = "missing"
                    else:
                        record["installed_sha256"] = sha256(installed)
                        record["status"] = "ok" if record["installed_sha256"] == expected_hash else "differs"
            elif mechanism == "Rhino 9 plugins":
                iss_location = (
                    _RHINO9_ISS_LIVE_PREFIX + human[len(_RHINO9_HUMAN_PREFIX):]
                    if human.startswith(_RHINO9_HUMAN_PREFIX)
                    else None
                )
                source, expected, expected_hash = resolve_iss_expected(iss_location)
                if source is None or expected is None or expected_hash is None:
                    results.append({**record, "status": "not-in-iss"})
                    continue
                record.update(source=str(expected), expected_sha256=expected_hash)
                if rhino9_version is not None:
                    record["active_version"] = rhino9_version
                if rhino9_manifest_error is not None:
                    record.update(payload_present=True, status="invalid-manifest", detail=rhino9_manifest_error)
                elif not rhino9_present or rhino9_version is None:
                    record.update(payload_present=False, status="ok")
                else:
                    resolved_human = human.replace("<version>", rhino9_version, 1)
                    installed = on_disk(resolved_human)
                    record.update(payload_present=True, resolved_installed=str(installed))
                    if not installed.is_file():
                        record["status"] = "missing"
                    else:
                        record["installed_sha256"] = sha256(installed)
                        record["status"] = "ok" if record["installed_sha256"] == expected_hash else "differs"
            else:
                record["status"] = f"unknown mechanism: {mechanism}"
            results.append(record)
            continue

        iss_location = next(
            (iss + human[len(h):] for h, iss in human_to_iss if human.startswith(h)), None)
        source, expected, expected_hash = resolve_iss_expected(iss_location)
        if source is None or expected is None or expected_hash is None:
            results.append({**record, "status": "not-in-iss"})
            continue
        installed = on_disk(human)
        record.update(source=str(expected), expected_sha256=expected_hash)
        if not installed.is_file():
            record["status"] = "missing"
        else:
            record["installed_sha256"] = sha256(installed)
            record["status"] = "ok" if record["installed_sha256"] == expected_hash else "differs"
        results.append(record)

    return {
        "schema_version": 1,
        "checked_at": datetime.now(timezone.utc).isoformat(),
        "appdata": str(appdata),
        "localappdata": str(localappdata),
        "ok": all(r["status"] == "ok" for r in results),
        "results": results,
    }


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--output", type=Path, required=True, help="evidence JSON, kept with the release smoke")
    parser.add_argument("--repo-root", type=Path, default=REPO_ROOT)
    parser.add_argument("--appdata", type=Path, default=Path(os.environ.get("APPDATA", "")))
    parser.add_argument("--localappdata", type=Path, default=Path(os.environ.get("LOCALAPPDATA", "")))
    args = parser.parse_args(argv)
    evidence = verify(args.repo_root, args.appdata, args.localappdata)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(evidence, indent=2) + "\n", encoding="utf-8")
    for result in evidence["results"]:
        if result["status"] != "ok":
            print(f"installed notice {result['status']}: {result['installed']}", file=sys.stderr)
    print(f"installed notices {'verified' if evidence['ok'] else 'FAILED'}: {args.output}")
    return 0 if evidence["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())
