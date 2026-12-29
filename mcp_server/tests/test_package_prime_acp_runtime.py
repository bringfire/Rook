from __future__ import annotations

import hashlib
import importlib.util
import io
import json
import shutil
import stat
import tarfile
import subprocess
import zipfile
from pathlib import Path

import pytest

from .test_prime_runtime_artifact import PAYLOAD, PAYLOAD_V2, digest


REPO = Path(__file__).resolve().parents[2]


def load_packager(argv=None, monkeypatch=None):
    spec = importlib.util.spec_from_file_location("rook_prime_packager", REPO / "scripts/package-prime-acp-runtime.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    if argv is not None:
        # Only this imported test instance admits synthetic uv bytes. The
        # production CLI has no expected-hash override or testing mode.
        from rook.agent.chat import prime_runtime_artifact as artifact
        monkeypatch.setitem(artifact.UV, "sourceArchiveSha256", digest(value(argv, "--uv-zip").read_bytes()))
        monkeypatch.setattr(module, "UV_LICENSE_APACHE_SHA256", digest(value(argv, "--uv-license-apache").read_bytes()), raising=False)
        monkeypatch.setattr(module, "UV_LICENSE_MIT_SHA256", digest(value(argv, "--uv-license-mit").read_bytes()), raising=False)
    return module


def zip_bytes(path, files):
    with zipfile.ZipFile(path, "w") as archive:
        for name, data in files.items(): archive.writestr(name, data)


def inputs(tmp_path):
    prime = tmp_path / "prime.zip"
    files = {name: data for name, data in PAYLOAD.items()
             if not name.startswith(("tools/uv/", "notices/", "skills/rook-full/"))}
    zip_bytes(prime, files)
    skill = tmp_path / "rook-full"
    (skill / "references").mkdir(parents=True)
    (skill / "SKILL.md").write_bytes(b"# Rook\n")
    for name in ("grasshopper", "receipts-and-evidence", "speckle"):
        (skill / f"references/{name}.md").write_bytes(b"reference\n")
    uv = tmp_path / "uv.zip"
    zip_bytes(uv, {"uv.exe": b"synthetic uv", "uvx.exe": b"not installed"})
    apache, mit = tmp_path / "LICENSE-APACHE", tmp_path / "LICENSE-MIT"
    apache.write_bytes(b"Apache fixture\n")
    mit.write_bytes(b"MIT fixture\n")
    return [
        "--prime-zip", str(prime), "--expected-prime-zip-sha256", digest(prime.read_bytes()),
        "--rook-skill", str(skill), "--uv-zip", str(uv), "--uv-license-apache", str(apache),
        "--uv-license-mit", str(mit), "--prime-license", str(REPO / "third_party/prime-agent/LICENSE"),
        "--output-runtimes-root", str(tmp_path / "runtimes"),
    ]


def value(argv, key): return Path(argv[argv.index(key) + 1])
def runtime_dirs(tmp_path): return list((tmp_path / "runtimes").glob("[A-F0-9]" * 64))


def test_packager_complete_zip_public_cli_and_identical_reuse(tmp_path, monkeypatch):
    argv = inputs(tmp_path)
    packager = load_packager(argv, monkeypatch)
    assert packager.main(argv) == 0
    roots = runtime_dirs(tmp_path)
    assert len(roots) == 1
    root = roots[0]
    with zipfile.ZipFile(value(argv, "--prime-zip")) as source:
        for item in source.infolist(): assert (root / item.filename).read_bytes() == source.read(item)
    assert (root / "skills/rook-full/references/grasshopper.md").read_bytes() == b"reference\n"
    assert (root / "tools/uv/uv.exe").read_bytes() == b"synthetic uv"
    import json
    assert json.loads((root / "runtime-manifest.json").read_bytes())["uv"]["sourceArchiveSha256"] == digest(value(argv, "--uv-zip").read_bytes())
    assert not (root / "tools/uv/uvx.exe").exists()
    before = {p.relative_to(root): p.read_bytes() for p in root.rglob("*") if p.is_file()}
    assert packager.main(argv) == 0
    assert before == {p.relative_to(root): p.read_bytes() for p in root.rglob("*") if p.is_file()}


def test_wrong_archive_hash_refuses_before_extraction(tmp_path, monkeypatch):
    argv = inputs(tmp_path)
    argv[argv.index("--expected-prime-zip-sha256") + 1] = "A" * 64
    assert load_packager(argv, monkeypatch).main(argv) != 0
    assert not (tmp_path / "runtimes").exists()


@pytest.mark.parametrize("name", ["../escape", "/rooted", "C:/rooted", "a//b", "./file", "a/../file", "bad\\file", "NUL.txt"])
@pytest.mark.parametrize("which", ["--prime-zip", "--uv-zip"])
def test_archive_path_refusal(tmp_path, monkeypatch, name, which):
    argv = inputs(tmp_path)
    info = zipfile.ZipInfo("placeholder")
    info.filename = name
    with zipfile.ZipFile(value(argv, which), "a") as archive: archive.writestr(info, b"escape")
    argv[argv.index("--expected-prime-zip-sha256") + 1] = digest(value(argv, "--prime-zip").read_bytes())
    assert load_packager(argv, monkeypatch).main(argv) != 0
    assert not runtime_dirs(tmp_path)
    assert not (tmp_path / "escape").exists()


@pytest.mark.parametrize("which", ["--prime-zip", "--uv-zip"])
@pytest.mark.parametrize("damage", ["empty", "link", "case"])
def test_archive_shape_refusal(tmp_path, monkeypatch, which, damage):
    argv = inputs(tmp_path)
    path = value(argv, which)
    if damage == "empty": zip_bytes(path, {})
    else:
        with zipfile.ZipFile(path, "a") as archive:
            if damage == "case": archive.writestr("PI.EXE" if which == "--prime-zip" else "UV.EXE", b"other")
            else:
                link = zipfile.ZipInfo("linked")
                link.create_system = 3
                link.external_attr = (stat.S_IFLNK | 0o777) << 16
                archive.writestr(link, b"pi.exe")
    argv[argv.index("--expected-prime-zip-sha256") + 1] = digest(value(argv, "--prime-zip").read_bytes())
    assert load_packager(argv, monkeypatch).main(argv) != 0
    assert not runtime_dirs(tmp_path)


@pytest.mark.parametrize("reserved", ["runtime-manifest.json", "skills/rook-full/SKILL.md", "tools/uv/existing", "notices/prime-agent/LICENSE"])
def test_reserved_collision_preserves_extracted_prime_without_additions(tmp_path, monkeypatch, reserved):
    argv = inputs(tmp_path)
    prime = value(argv, "--prime-zip")
    with zipfile.ZipFile(prime, "a") as archive: archive.writestr(reserved, b"upstream owns this")
    argv[argv.index("--expected-prime-zip-sha256") + 1] = digest(prime.read_bytes())
    assert load_packager(argv, monkeypatch).main(argv) != 0
    assert not runtime_dirs(tmp_path)
    staged = list((tmp_path / "runtimes").glob(".incoming-*"))
    assert len(staged) == 1
    with zipfile.ZipFile(prime) as source:
        assert {p.relative_to(staged[0]).as_posix(): p.read_bytes() for p in staged[0].rglob("*") if p.is_file()} == {
            name: source.read(name) for name in source.namelist()
        }


def test_changed_published_runtime_is_never_repaired(tmp_path, monkeypatch):
    argv = inputs(tmp_path)
    packager = load_packager(argv, monkeypatch)
    assert packager.main(argv) == 0
    root = runtime_dirs(tmp_path)[0]
    (root / "pi.exe").write_bytes(b"tamper")
    assert packager.main(argv) != 0
    assert (root / "pi.exe").read_bytes() == b"tamper"


@pytest.mark.parametrize("which", ["--uv-zip", "--uv-license-apache", "--uv-license-mit"])
def test_wrong_uv_input_hash_refuses_before_any_output(tmp_path, monkeypatch, capsys, which):
    argv = inputs(tmp_path)
    packager = load_packager(argv, monkeypatch)
    path = value(argv, which)
    if which == "--uv-zip":
        zip_bytes(path, {"uv.exe": b"different, still well-formed executable"})
    else:
        path.write_bytes(b"different license, still a regular bounded file\n")
    assert packager.main(argv) == 1
    assert "SHA-256 differs" in capsys.readouterr().err
    assert not (tmp_path / "runtimes").exists()


def test_production_packager_does_not_admit_synthetic_uv_provenance(tmp_path, capsys):
    argv = inputs(tmp_path)
    assert load_packager().main(argv) == 1
    assert "SHA-256 differs" in capsys.readouterr().err
    assert not (tmp_path / "runtimes").exists()


def test_packager_consumes_retained_verified_uv_inputs(tmp_path, monkeypatch):
    argv = inputs(tmp_path)
    packager = load_packager(argv, monkeypatch)
    make_stage = packager.tempfile.mkdtemp

    def substitute_after_admission(*args, **kwargs):
        result = make_stage(*args, **kwargs)
        zip_bytes(value(argv, "--uv-zip"), {"uv.exe": b"late uv substitution"})
        value(argv, "--uv-license-apache").write_bytes(b"late Apache substitution")
        value(argv, "--uv-license-mit").write_bytes(b"late MIT substitution")
        return result

    monkeypatch.setattr(packager.tempfile, "mkdtemp", substitute_after_admission)
    assert packager.main(argv) == 0
    root = runtime_dirs(tmp_path)[0]
    assert (root / "tools/uv/uv.exe").read_bytes() == b"synthetic uv"
    assert (root / "tools/uv/LICENSE-APACHE").read_bytes() == b"Apache fixture\n"
    assert (root / "tools/uv/LICENSE-MIT").read_bytes() == b"MIT fixture\n"


@pytest.mark.parametrize("skill_bytes,error", [(b"\xff", "root_skill_invalid_utf8"), (b"x" * 16385, "root_skill_too_large")], ids=["invalid-utf8", "over-limit"])
def test_invalid_root_skill_cannot_be_packaged(tmp_path, monkeypatch, capsys, skill_bytes, error):
    argv = inputs(tmp_path)
    (value(argv, "--rook-skill") / "SKILL.md").write_bytes(skill_bytes)
    assert load_packager(argv, monkeypatch).main(argv) == 1
    assert error in capsys.readouterr().err
    assert not runtime_dirs(tmp_path)
    assert not list((tmp_path / "runtimes").rglob("runtime-manifest.json"))


def test_tracked_prime_notice_identity():
    data = (REPO / "third_party/prime-agent/LICENSE").read_bytes()
    assert len(data) == 1105
    assert hashlib.sha256(data).hexdigest().upper() == "B288615FB31DC504623582FB790A28E6D86BC2F5C1396845AF555E43386DA5A0"


def targz_bytes(path: Path, files: dict[str, bytes]) -> None:
    with tarfile.open(path, "w:gz") as archive:
        for name, data in files.items():
            info = tarfile.TarInfo(name)
            info.size = len(data)
            info.mode = 0o644
            archive.addfile(info, io.BytesIO(data))


def inputs_v2(
    tmp_path: Path,
    *,
    as_zip: bool = False,
    wrap_dir: str | None = None,
    monkeypatch=None,
) -> tuple[list[str], object]:
    files = {
        name: data
        for name, data in PAYLOAD_V2.items()
        if not name.startswith(("notices/", "skills/rook-full/"))
    }
    if wrap_dir:
        files = {f"{wrap_dir}/{name}": data for name, data in files.items()}
    archive = tmp_path / ("prime-v2.zip" if as_zip else "prime-v2.tar.gz")
    if as_zip:
        zip_bytes(archive, files)
    else:
        targz_bytes(archive, files)
    skill = tmp_path / "rook-full"
    (skill / "references").mkdir(parents=True, exist_ok=True)
    (skill / "SKILL.md").write_bytes(b"# Rook\n")
    for name in ("grasshopper", "receipts-and-evidence", "speckle"):
        (skill / f"references/{name}.md").write_bytes(b"reference\n")
    gh = tmp_path / "gh"
    (gh / "src/gh").mkdir(parents=True, exist_ok=True)
    (gh / "SKILL.md").write_bytes(b"# GH\n")
    (gh / "src/gh/__init__.py").write_bytes(b"# gh\n")
    (gh / "src/gh/inrhino.py").write_bytes(b"# in Rhino\n")
    (gh / "pyproject.toml").write_bytes(b"[project]\n")
    packager = load_packager()
    if monkeypatch is not None:
        monkeypatch.setattr(packager, "PRIME_LICENSE_V2_SHA256", digest(PAYLOAD_V2["LICENSE"]))
    argv = [
        "--schema-version", "2",
        "--prime-archive", str(archive),
        "--expected-prime-sha256", digest(archive.read_bytes()),
        "--rook-skill", str(skill),
        "--grasshopper-skill", str(gh),
        "--kernel-env-id", "D" * 64,
        "--kernel-lock-sha256", "E" * 64,
        "--output-runtimes-root", str(tmp_path / "runtimes"),
    ]
    return argv, packager


@pytest.mark.parametrize("as_zip,wrap_dir", [(False, None), (False, "prime-agent-0.10.8-win32-x64"), (True, None)])
def test_packager_v2_targz_wrapped_and_zip_and_identical_reuse(tmp_path, monkeypatch, as_zip, wrap_dir):
    argv, packager = inputs_v2(tmp_path, as_zip=as_zip, wrap_dir=wrap_dir, monkeypatch=monkeypatch)
    assert packager.main(argv) == 0
    roots = runtime_dirs(tmp_path)
    assert len(roots) == 1
    root = roots[0]
    manifest = json.loads((root / "runtime-manifest.json").read_bytes())
    assert manifest["schemaVersion"] == 2
    assert manifest["executable"] == "prime-agent.exe"
    assert manifest["kernelPythonVersion"] == "3.11.9"
    assert manifest["kernelEnv"] == {
        "kernelEnvId": "D" * 64,
        "kernelLockSha256": "E" * 64,
        "kernelPythonVersion": "3.11.9",
    }
    assert (root / "notices/prime-agent/LICENSE").read_bytes() == PAYLOAD_V2["LICENSE"]
    assert (root / "notices/prime-agent/THIRD-PARTY-NOTICES.txt").read_bytes() == PAYLOAD_V2["THIRD-PARTY-NOTICES.txt"]
    assert (root / "skills/rook-full/references/grasshopper.md").read_bytes() == b"reference\n"
    assert (root / "skills/gh/SKILL.md").read_bytes() == b"# GH\n"
    assert (root / "skills/gh/src/gh/__init__.py").read_bytes() == b"# gh\n"
    assert not (root / "tools/uv").exists()
    assert packager.main(argv) == 0


def test_packager_v2_takes_only_the_files_that_belong_to_the_grasshopper_skill(tmp_path, monkeypatch):
    """Git ignores local settings and Python's caches, so a clean checkout can still hold them."""
    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    gh = value(argv, "--grasshopper-skill")
    (gh / ".env").write_bytes(b"SECRET=1")
    (gh / "src/gh/__pycache__").mkdir()
    (gh / "src/gh/__pycache__/inrhino.pyc").write_bytes(b"cache")
    assert packager.main(argv) == 0
    packaged = runtime_dirs(tmp_path)[0] / "skills/gh"
    assert {p.relative_to(packaged).as_posix() for p in packaged.rglob("*") if p.is_file()} == {
        "SKILL.md", "pyproject.toml", "src/gh/__init__.py", "src/gh/inrhino.py"
    }


@pytest.mark.parametrize("schema", [1, 2])
def test_packager_takes_only_the_files_that_belong_to_the_rook_skill(tmp_path, monkeypatch, schema):
    if schema == 1:
        argv = inputs(tmp_path)
        packager = load_packager(argv, monkeypatch)
    else:
        argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    skill = value(argv, "--rook-skill")
    (skill / ".env").write_bytes(b"SECRET=1")
    (skill / "Thumbs.db").write_bytes(b"cache")
    assert packager.main(argv) == 0
    packaged = runtime_dirs(tmp_path)[0] / "skills/rook-full"
    assert {p.relative_to(packaged).as_posix() for p in packaged.rglob("*") if p.is_file()} == {
        "SKILL.md", "references/grasshopper.md", "references/receipts-and-evidence.md", "references/speckle.md"
    }


@pytest.mark.parametrize("skill,constant", [("gh", "GRASSHOPPER_SKILL_FILES"), ("rook-full", "ROOK_SKILL_FILES")])
def test_the_packaged_file_list_is_the_whole_skill(skill, constant):
    """A file added to a skill but not to its list would be missing from every release."""
    from rook.agent.chat import prime_runtime_artifact

    repo = Path(__file__).resolve().parents[2]
    folder = f"installer/agent-assets/prime-skills/{skill}"
    tracked = subprocess.run(
        ["git", "-C", str(repo), "ls-files", "--", folder], capture_output=True, text=True, check=True
    ).stdout.split()
    assert {name.removeprefix(folder + "/") for name in tracked} == set(getattr(prime_runtime_artifact, constant))


@pytest.mark.parametrize("damage", ["omitted", "SKILL.md", "pyproject.toml", "src/gh/__init__.py", "src/gh/inrhino.py"])
def test_packager_v2_needs_the_grasshopper_skill(tmp_path, monkeypatch, capsys, damage):
    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    if damage == "omitted":
        at = argv.index("--grasshopper-skill")
        del argv[at:at + 2]
    else:
        (value(argv, "--grasshopper-skill") / damage).unlink()
    assert packager.main(argv) == 1
    assert "Grasshopper skill" in capsys.readouterr().err
    assert not runtime_dirs(tmp_path)


def _verify_skills(tmp_path: Path) -> int:
    from rook.agent.chat import prime_runtime_artifact

    root = runtime_dirs(tmp_path)[0]
    return prime_runtime_artifact.main([
        "verify", "--runtime-root", str(root), "--expected-runtime-id", root.name, "--skills-source", str(tmp_path),
    ])


def test_verify_accepts_a_runtime_packed_with_the_current_skills(tmp_path, monkeypatch):
    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    cache = tmp_path / "gh/src/gh/__pycache__"
    cache.mkdir()
    (cache / "inrhino.pyc").write_bytes(b"cache")
    assert packager.main(argv) == 0
    (tmp_path / "rook-full/Thumbs.db").write_bytes(b"cache")
    assert _verify_skills(tmp_path) == 0


@pytest.mark.parametrize("name,expected", [
    ("gh/SKILL.md", "changed skills/gh/SKILL.md"),
    ("rook-full/SKILL.md", "changed skills/rook-full/SKILL.md"),
    ("gh/src/gh/inrhino.py", "changed skills/gh/src/gh/inrhino.py"),
    ("rook-full/references/speckle.md", "changed skills/rook-full/references/speckle.md"),
])
def test_verify_refuses_a_runtime_packed_with_other_skills(tmp_path, monkeypatch, capsys, name, expected):
    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    assert packager.main(argv) == 0
    (tmp_path / name).write_bytes(b"newer\n")
    capsys.readouterr()
    assert _verify_skills(tmp_path) == 1
    error = capsys.readouterr().err
    assert expected in error
    assert "package-prime-acp-runtime.py" in error


@pytest.mark.parametrize("listed_then,listed_now,expected", [
    ((), ("references/speckle.md",), "missing skills/rook-full/references/speckle.md"),
    (("references/old.md",), (), "no longer in the source skills/rook-full/references/old.md"),
], ids=["file added since", "file removed since"])
def test_verify_refuses_a_runtime_packed_with_another_file_list(
    tmp_path, monkeypatch, capsys, listed_then, listed_now, expected
):
    from rook.agent.chat import prime_runtime_artifact as artifact

    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    for name in listed_then:
        (tmp_path / "rook-full" / name).write_bytes(b"old\n")
    current = artifact.ROOK_SKILL_FILES
    monkeypatch.setattr(artifact, "ROOK_SKILL_FILES", tuple(n for n in current if n not in listed_now) + listed_then)
    assert packager.main(argv) == 0
    monkeypatch.setattr(artifact, "ROOK_SKILL_FILES", current)
    capsys.readouterr()
    assert _verify_skills(tmp_path) == 1
    assert expected in capsys.readouterr().err


@pytest.mark.parametrize("packed,expected", [
    ({}, None),
    ({"SKILL.md": b"# GH\n", "pyproject.toml": b"[project]\n", "src/gh/__init__.py": b"# gh\n",
      "src/gh/inrhino.py": b"# in Rhino\n"}, None),
    ({"SKILL.md": b"# GH\n", "pyproject.toml": b"[project]\n", "src/gh/__init__.py": b"# gh\n",
      "src/gh/inrhino.py": b"# old\n"}, "changed skills/gh/src/gh/inrhino.py"),
    ({"SKILL.md": b"# GH\n", "pyproject.toml": b"[project]\n", "src/gh/__init__.py": b"# gh\n",
      "src/gh/inrhino.py": b"# in Rhino\n", "src/gh/extra.py": b""}, "no longer in the source skills/gh/src/gh/extra.py"),
], ids=["absent", "matching", "stale", "extra"])
def test_verify_compares_a_grasshopper_skill_in_an_older_runtime(tmp_path, monkeypatch, capsys, packed, expected):
    """Schema 1 runtimes may lack the skill, but one that has it must have the current one."""
    inputs_v2(tmp_path)  # writes the skill sources
    shutil.rmtree(tmp_path / "rook-full")
    argv = inputs(tmp_path)
    prime = value(argv, "--prime-zip")
    with zipfile.ZipFile(prime, "a") as archive:
        for name, data in packed.items():
            archive.writestr(f"skills/gh/{name}", data)
    argv[argv.index("--expected-prime-zip-sha256") + 1] = digest(prime.read_bytes())
    assert load_packager(argv, monkeypatch).main(argv) == 0
    capsys.readouterr()
    assert _verify_skills(tmp_path) == (0 if expected is None else 1)
    if expected:
        assert expected in capsys.readouterr().err


def test_verify_compares_the_manifest_it_verified(tmp_path, monkeypatch):
    """Reading the manifest a second time could compare the skills of another runtime."""
    from rook.agent.chat import prime_runtime_artifact as artifact

    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    assert packager.main(argv) == 0
    (tmp_path / "gh/SKILL.md").write_bytes(b"newer\n")
    verify = artifact.verify_runtime_payload

    def verify_then_lose_the_manifest(root, runtime_id):
        verified = verify(root, runtime_id)
        (root / "runtime-manifest.json").unlink()
        return verified

    monkeypatch.setattr(artifact, "verify_runtime_payload", verify_then_lose_the_manifest)
    with pytest.raises(artifact.RuntimeUnavailable, match="changed skills/gh/SKILL.md"):
        root = runtime_dirs(tmp_path)[0]
        artifact.require_current_skills(artifact.verify_runtime_payload(root, root.name).manifest, tmp_path)


def test_verify_refuses_a_runtime_packed_before_the_grasshopper_skill_existed(tmp_path, monkeypatch, capsys):
    """Such a runtime still works, so without this check a release would ship without the skill."""
    from rook.agent.chat import prime_runtime_artifact as artifact

    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    assert packager.main(argv) == 0
    old = runtime_dirs(tmp_path)[0]
    shutil.rmtree(old / "skills/gh")
    (old / "runtime-manifest.json").unlink()
    rows = artifact.payload_rows(old)
    runtime_id = artifact.create_runtime_manifest_v2(
        old,
        artifact.RuntimeManifestMetadata(1, "0.12.1", artifact.subtree_sha256(rows, "skills/rook-full/")),
        kernel_env_id="D" * 64,
        kernel_lock_sha256="E" * 64,
    )
    old.rename(old.with_name(runtime_id))
    assert artifact.verify_runtime_payload(old.with_name(runtime_id), runtime_id).grasshopper_skill_system_prompt is None
    capsys.readouterr()
    assert _verify_skills(tmp_path) == 1
    assert "missing skills/gh/SKILL.md" in capsys.readouterr().err


def test_packager_v2_refuses_an_archive_that_already_has_a_gh_skill(tmp_path, monkeypatch, capsys):
    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    archive = value(argv, "--prime-archive")
    files = {n: d for n, d in PAYLOAD_V2.items() if not n.startswith(("notices/", "skills/rook-full/"))}
    targz_bytes(archive, {**files, "skills/gh/SKILL.md": b"not ours"})
    argv[argv.index("--expected-prime-sha256") + 1] = digest(archive.read_bytes())
    assert packager.main(argv) == 1
    assert "reserved assembly destination" in capsys.readouterr().err


@pytest.mark.parametrize("bad_name", ["../escape", "/rooted", "a/../file", "bad\\file"])
def test_packager_v2_targz_path_escape_refused(tmp_path, monkeypatch, bad_name):
    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    archive = value(argv, "--prime-archive")
    files = {
        name: data
        for name, data in PAYLOAD_V2.items()
        if not name.startswith(("notices/", "skills/rook-full/"))
    }
    files[bad_name] = b"bad"
    targz_bytes(archive, files)
    argv[argv.index("--expected-prime-sha256") + 1] = digest(archive.read_bytes())
    assert packager.main(argv) == 1
    assert not runtime_dirs(tmp_path)
    assert not (tmp_path / "escape").exists()


def test_packager_v2_targz_symlink_refused(tmp_path, monkeypatch):
    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    archive = value(argv, "--prime-archive")
    with tarfile.open(archive, "w:gz") as tar:
        for name, data in PAYLOAD_V2.items():
            if not name.startswith(("notices/", "skills/rook-full/")):
                info = tarfile.TarInfo(name)
                info.size = len(data)
                tar.addfile(info, io.BytesIO(data))
        sym = tarfile.TarInfo("evil-link")
        sym.type = tarfile.SYMTYPE
        sym.linkname = "prime-agent.exe"
        tar.addfile(sym)
    argv[argv.index("--expected-prime-sha256") + 1] = digest(archive.read_bytes())
    assert packager.main(argv) == 1
    assert not runtime_dirs(tmp_path)


def test_packager_v2_rejects_bad_kernel_id_and_unverified_license(tmp_path, monkeypatch, capsys):
    argv, packager = inputs_v2(tmp_path, monkeypatch=monkeypatch)
    bad_kernel = list(argv)
    bad_kernel[bad_kernel.index("--kernel-env-id") + 1] = "not-a-sha"
    assert packager.main(bad_kernel) == 1
    assert "kernelEnvId" in capsys.readouterr().err

    unpatched = load_packager()
    assert unpatched.main(argv) == 1
    assert "legal notice" in capsys.readouterr().err
    assert not runtime_dirs(tmp_path)
