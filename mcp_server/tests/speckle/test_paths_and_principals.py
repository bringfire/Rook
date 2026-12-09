"""Unit tests for Speckle path containment, Windows junctions, origins, and revocation tombstones."""

from __future__ import annotations

import subprocess
from pathlib import Path

import pytest

from rook.speckle.paths import (
    SpecklePathError,
    atomic_write_json,
    assert_contained_path,
    make_exclusive_temp_file,
    opaque_key,
    read_json_file,
    validate_operation_id,
)
from rook.speckle.principals import (
    OriginError,
    PrincipalStorage,
    clear_revocation,
    compute_principal_key,
    get_revocation,
    normalize_origin,
    record_revocation,
)
from rook.speckle.reader import load_cached_bundle_manifest


def test_validate_operation_id_grammar() -> None:
    assert validate_operation_id("op-123_ABC") == "op-123_ABC"
    assert validate_operation_id("a" * 64) == "a" * 64
    for bad in ("", "../escape", "a/b", "a\\b", "-leading", "_leading", "a" * 65, "op id"):
        with pytest.raises(SpecklePathError):
            validate_operation_id(bad)


def test_opaque_key_and_containment(tmp_path: Path) -> None:
    root = tmp_path / "speckle"
    root.mkdir()
    key = opaque_key("../evil/op")
    assert "/" not in key and "\\" not in key and len(key) == 24

    inside = root / "principals" / "p1" / f"{key}.json"
    atomic_write_json(inside, {"ok": True}, root)
    assert read_json_file(inside, root) == {"ok": True}

    fd, tmp_file = make_exclusive_temp_file(inside.parent, root)
    try:
        assert tmp_file.parent == inside.parent.resolve()
    finally:
        import os

        os.close(fd)
        tmp_file.unlink(missing_ok=True)

    escaped = tmp_path / "outside.json"
    with pytest.raises(SpecklePathError):
        assert_contained_path(escaped, root)
    with pytest.raises(SpecklePathError):
        atomic_write_json(root / ".." / "outside.json", {"bad": 1}, root)


def test_windows_junction_in_root_and_under_root_rejected(tmp_path: Path) -> None:
    outside = tmp_path / "outside_target"
    outside.mkdir()
    (outside / "secret.json").write_text('{"secret": 1}', encoding="utf-8")

    # Case 1: junction inside root pointing outside
    root = tmp_path / "speckle_root"
    root.mkdir()
    inner_junc = root / "escape_link"
    proc1 = subprocess.run(
        ["cmd", "/c", "mklink", "/J", str(inner_junc), str(outside)],
        capture_output=True,
        text=True,
    )
    if proc1.returncode != 0:
        pytest.skip(f"mklink /J unavailable: {proc1.stderr}")

    with pytest.raises(SpecklePathError):
        assert_contained_path(inner_junc / "secret.json", root)

    # Case 2: root itself is a junction
    junc_root = tmp_path / "root_is_junction"
    proc2 = subprocess.run(
        ["cmd", "/c", "mklink", "/J", str(junc_root), str(outside)],
        capture_output=True,
        text=True,
    )
    assert proc2.returncode == 0
    with pytest.raises(SpecklePathError):
        assert_contained_path(junc_root / "secret.json", junc_root)


def test_normalize_origin_enforces_https_and_strips_default_ports() -> None:
    assert normalize_origin("HTTPS://App.Speckle.Systems:443/") == "https://app.speckle.systems"
    assert normalize_origin("speckle.mycorp.com:8443") == "https://speckle.mycorp.com:8443"

    with pytest.raises(OriginError):
        normalize_origin("http://app.speckle.systems")
    with pytest.raises(OriginError):
        normalize_origin("http://localhost:3000")
    assert (
        normalize_origin(
            "http://localhost:3000/",
            env={"ROOK_SPECKLE_ALLOW_INSECURE_HTTP": "1"},
        )
        == "http://localhost:3000"
    )
    with pytest.raises(OriginError):
        normalize_origin(
            "http://localhost:3000/",
            env={
                "ROOK_SPECKLE_ALLOW_INSECURE_HTTP": "1",
                "ROOK_MCP_TARGET_MODE": "panel_locked",
            },
        )
    with pytest.raises(OriginError):
        normalize_origin("https://user:pass@app.speckle.systems")
    with pytest.raises(OriginError):
        normalize_origin("https://app.speckle.systems/extra/path")


def test_principal_isolation_and_revocation_tombstones(tmp_path: Path) -> None:
    s_a = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="user-a",
        data_root=tmp_path,
    )
    s_b = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="user-b",
        data_root=tmp_path,
    )
    assert s_a.principal_key != s_b.principal_key
    assert compute_principal_key("https://app.speckle.systems", "user-a") == s_a.principal_key

    record_revocation(s_a, project_id="proj-1", reason="forbidden", status_code=403)
    assert get_revocation(s_a, project_id="proj-1") is not None
    assert get_revocation(s_a, project_id="proj-2") is None
    assert get_revocation(s_b, project_id="proj-1") is None

    assert clear_revocation(s_a, project_id="proj-1") is True
    assert get_revocation(s_a, project_id="proj-1") is None


def test_ancestor_junction_rejected_by_manifest_and_clear_revocation(tmp_path: Path) -> None:
    outside = tmp_path / "outside"
    outside.mkdir()
    (outside / "secret.json").write_text('{"secret": true}', encoding="utf-8")

    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-junc",
        data_root=tmp_path,
    )
    storage.speckle_root.mkdir(parents=True, exist_ok=True)
    cache_junc = storage.cache_dir
    cache_junc.parent.mkdir(parents=True, exist_ok=True)
    proc = subprocess.run(
        ["cmd", "/c", "mklink", "/J", str(cache_junc), str(outside)],
        capture_output=True,
        text=True,
    )
    if proc.returncode != 0:
        pytest.skip(f"mklink /J unavailable: {proc.stderr}")

    with pytest.raises(SpecklePathError):
        load_cached_bundle_manifest(
            storage, project_id="p1", model_id="m1", version_id="v1"
        )

    # clear_revocation refuses non-regular/junction tombstone or revoked_dir junction
    rev_dir = storage.revoked_dir
    rev_dir.parent.mkdir(parents=True, exist_ok=True)
    proc2 = subprocess.run(
        ["cmd", "/c", "mklink", "/J", str(rev_dir), str(outside)],
        capture_output=True,
        text=True,
    )
    if proc2.returncode == 0:
        with pytest.raises(SpecklePathError):
            clear_revocation(storage)
        assert (outside / "secret.json").exists()


def test_get_revocation_fails_closed_on_lstat_permission_error(
    monkeypatch: pytest.MonkeyPatch, tmp_path: Path
) -> None:
    storage = PrincipalStorage.for_principal(
        canonical_origin="https://app.speckle.systems",
        user_id="uid-perm",
        data_root=tmp_path,
    )
    record_revocation(storage, project_id="p1", reason="revoked", status_code=403)

    real_lstat = __import__("os").lstat

    def _deny_revoked_lstat(p, *args, **kwargs):
        if "revoked" in str(p):
            raise PermissionError("Access denied")
        return real_lstat(p, *args, **kwargs)

    monkeypatch.setattr("rook.speckle.paths.os.lstat", _deny_revoked_lstat)
    tomb = get_revocation(storage, project_id="p1")
    assert tomb is not None
    assert tomb["reason"] == "unreadable_revocation_tombstone"
