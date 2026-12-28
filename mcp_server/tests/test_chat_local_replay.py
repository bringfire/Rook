"""Local model servers must never be sent an assistant message with null content."""

from __future__ import annotations

import json
import os
import threading
import time
from pathlib import Path

import pytest

from rook.agent.chat.configuration_storage import admit_configuration_storage
from rook.agent.chat import local_replay
from rook.agent.chat.local_replay import config_lock_path, ensure_local_replay

FLAG = "requiresAssistantAfterToolResult"


def _config(tmp_path: Path, providers: dict) -> tuple[Path, Path]:
    config = tmp_path / "prime-config"
    admit_configuration_storage(config)
    config.mkdir(exist_ok=True)
    (config / "models.json").write_text(json.dumps({"providers": providers}), encoding="utf-8")
    return config, tmp_path / "locks"


def _provider(url: str, **extra) -> dict:
    return {"baseUrl": url, "api": "openai-completions", "models": [{"id": "m"}], **extra}


def _saved(config: Path) -> dict:
    return json.loads((config / "models.json").read_text(encoding="utf-8"))["providers"]


@pytest.mark.parametrize(
    "url",
    [
        "http://127.0.0.1:11434/v1",
        "http://localhost:1234/v1",
        "http://[::1]:8080/v1",
        "http://192.168.1.20:11434/v1",
        "http://studio.local:8000/v1",
        "http://macbook:11434/v1",
    ],
)
def test_local_servers_get_the_setting_and_keep_everything_else(tmp_path, url):
    entry = _provider(url, headers={"X-Test": "kept"}, compat={"supportsReasoningEffort": True})
    config, locks = _config(tmp_path, {"p": entry})

    assert ensure_local_replay(config, locks) is True

    saved = _saved(config)["p"]
    assert saved.pop("compat") == {"supportsReasoningEffort": True, FLAG: True}
    assert saved == {k: v for k, v in entry.items() if k != "compat"}
    admit_configuration_storage(config)
    assert [p.name for p in config.iterdir()] == ["models.json"]
    assert list(locks.iterdir()) == []


@pytest.mark.parametrize(
    "entry",
    [
        _provider("https://openrouter.ai/api/v1"),
        _provider("https://api.example.com/v1"),
        {**_provider("http://127.0.0.1:9/v1"), "api": "anthropic-messages"},
        _provider("http://127.0.0.1:11434/v1", compat={FLAG: False}),
        _provider("http://127.0.0.1:11434/v1", compat={FLAG: True}),
        _provider("http://127.0.0.1:11434/v1", compat=False),
        {"models": [{"id": "m"}]},
        "not an object",
    ],
)
def test_everything_else_is_left_byte_for_byte(tmp_path, entry):
    config, locks = _config(tmp_path, {"p": entry})
    before = (config / "models.json").read_bytes()

    assert ensure_local_replay(config, locks) is False
    assert (config / "models.json").read_bytes() == before


# Saving this again would silently drop the first "a".
TWICE = '{"providers": {"a": {"models": []}, "a": {"api": "openai-completions", "baseUrl": "http://localhost:1/v1"}}}'
# Python would write this number as Infinity, which is not JSON.
HUGE = '{"x": 1e400, "providers": {"a": {"api": "openai-completions", "baseUrl": "http://localhost:1/v1"}}}'


@pytest.mark.parametrize("text", [None, "", "{broken", "[]", '{"providers": []}', TWICE, HUGE, HUGE.replace("1e400", "1e-400"), HUGE.replace("1e400", "1.5e" + "9" * 23)])
def test_missing_or_unreadable_settings_are_left_to_prime(tmp_path, text):
    config, locks = _config(tmp_path, {})
    path = config / "models.json"
    path.unlink()
    if text is not None:
        path.write_text(text, encoding="utf-8")

    assert ensure_local_replay(config, locks) is False
    assert (path.read_text(encoding="utf-8") if path.exists() else None) == text


def test_a_save_in_progress_is_never_overwritten(tmp_path):
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    before = (config / "models.json").read_bytes()
    held = config_lock_path(config / "models.json", locks)
    held.mkdir(parents=True)

    assert ensure_local_replay(config, locks, wait_seconds=0.1) is False
    assert (config / "models.json").read_bytes() == before
    assert held.is_dir()


def test_a_lock_left_by_a_crash_does_not_block_forever(tmp_path):
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    held = config_lock_path(config / "models.json", locks)
    held.mkdir(parents=True)
    old = time.time() - 60
    os.utime(held, (old, old))

    assert ensure_local_replay(config, locks, wait_seconds=0.1) is True
    assert _saved(config)["p"]["compat"][FLAG] is True
    assert not held.exists()


def _during_the_write(monkeypatch, action):
    """Run `action` after the new text is written but before it replaces models.json."""
    fsync = os.fsync

    def hook(descriptor):
        fsync(descriptor)
        action()

    monkeypatch.setattr(local_replay.os, "fsync", hook)


def test_a_save_made_meanwhile_is_kept(tmp_path, monkeypatch):
    """An editor that ignores Prime's lock can save at any moment."""
    local = _provider("http://127.0.0.1:11434/v1")
    config, locks = _config(tmp_path, {"p": local})
    saves = [json.dumps({"providers": {"p": local, "added": _provider("https://api.example.com/v1")}})]
    _during_the_write(
        monkeypatch, lambda: saves and (config / "models.json").write_text(saves.pop(), encoding="utf-8")
    )

    assert ensure_local_replay(config, locks) is True
    assert _saved(config)["added"] == _provider("https://api.example.com/v1")
    assert _saved(config)["p"]["compat"][FLAG] is True


def test_a_file_that_keeps_changing_is_left_alone(tmp_path, monkeypatch):
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    count = iter(range(100))

    def save():
        providers = {"p": _provider("http://127.0.0.1:11434/v1"), "n": next(count)}
        (config / "models.json").write_text(json.dumps({"providers": providers}), encoding="utf-8")

    _during_the_write(monkeypatch, save)
    assert ensure_local_replay(config, locks) is False
    assert "compat" not in _saved(config)["p"]
    assert next(count) < 5
    assert [p.name for p in config.iterdir()] == ["models.json"]
    assert list(locks.iterdir()) == []


def test_a_lock_someone_else_took_over_is_respected(tmp_path, monkeypatch):
    """Prime takes over a lock it finds older than ten seconds, for example after the computer slept."""
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    before = (config / "models.json").read_bytes()
    held, late, clock = config_lock_path(config / "models.json", locks), [0.0], time.monotonic

    def taken_over():
        late[0] = 11.0
        held.rmdir()
        held.mkdir()

    monkeypatch.setattr(local_replay.time, "monotonic", lambda: clock() + late[0])
    _during_the_write(monkeypatch, taken_over)
    assert ensure_local_replay(config, locks) is False
    assert (config / "models.json").read_bytes() == before
    assert held.is_dir()


def test_a_fresh_lock_is_not_removed_as_a_stale_one(tmp_path, monkeypatch):
    """Two processes can see the same old lock. The slower one must not remove the lock the faster one just took."""
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    before = (config / "models.json").read_bytes()
    held = config_lock_path(config / "models.json", locks)
    held.mkdir(parents=True)
    old = time.time() - 60
    os.utime(held, (old, old))
    seen, stat = [], Path.stat

    def faster_process_first(self, **kwargs):
        result = stat(self, **kwargs)
        if self == held and not seen:
            seen.append(True)
            held.rmdir()
            held.mkdir()
        return result

    monkeypatch.setattr(Path, "stat", faster_process_first)
    assert ensure_local_replay(config, locks, wait_seconds=0.1) is False
    assert (config / "models.json").read_bytes() == before
    assert [p for p in locks.iterdir()] == [held]


def test_a_lock_is_released_only_by_its_owner(tmp_path, monkeypatch):
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    before = (config / "models.json").read_bytes()
    held = config_lock_path(config / "models.json", locks)
    _during_the_write(monkeypatch, lambda: (held.rmdir(), (tmp_path / "x").mkdir(), held.mkdir()))
    assert ensure_local_replay(config, locks) is False
    assert (config / "models.json").read_bytes() == before
    assert held.is_dir()


@pytest.mark.parametrize("atomic", [True, False])
def test_a_save_in_the_last_instant_is_put_back(tmp_path, monkeypatch, atomic):
    """After the last comparison, right before the file is replaced."""
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    path, theirs, swap, saved = config / "models.json", _provider("http://127.0.0.1:1234/v1"), local_replay._swap, []

    def save_first(*args):
        if not saved:
            saved.append(True)
            text = json.dumps({"providers": {"p": theirs, "added": theirs}})
            if atomic:
                (tmp_path / "new").write_text(text, encoding="utf-8")
                os.replace(tmp_path / "new", path)
            else:
                path.write_text(text, encoding="utf-8")
        return swap(*args)

    monkeypatch.setattr(local_replay, "_swap", save_first)
    assert ensure_local_replay(config, locks) is True
    providers = json.loads(path.read_text(encoding="utf-8"))["providers"]
    assert set(providers) == {"p", "added"}
    assert all(p["baseUrl"].endswith(":1234/v1") and p["compat"][FLAG] for p in providers.values())
    assert [p.name for p in config.iterdir()] == ["models.json"]


def test_a_swap_that_fails_half_way_leaves_the_file_in_place(tmp_path, monkeypatch):
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    before = (config / "models.json").read_bytes()

    def half(path, _new, kept):
        os.rename(path, kept)
        raise OSError("moved away, and no further")

    monkeypatch.setattr(local_replay, "_swap", half)
    assert ensure_local_replay(config, locks) is False
    assert (config / "models.json").read_bytes() == before
    assert [p.name for p in config.iterdir()] == ["models.json"]


def test_two_saves_in_a_row_leave_the_newest(tmp_path, monkeypatch):
    """The second one lands while the first is being put back."""
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    path, swap, calls = config / "models.json", local_replay._swap, []

    def save_first(*args):
        calls.append(True)
        if len(calls) <= 2:
            path.write_text(json.dumps({"providers": {f"save{len(calls)}": _provider("https://x.example")}}), encoding="utf-8")
        return swap(*args)

    monkeypatch.setattr(local_replay, "_swap", save_first)
    ensure_local_replay(config, locks)
    assert list(json.loads(path.read_text(encoding="utf-8"))["providers"]) == ["save2"]
    assert [p.name for p in config.iterdir()] == ["models.json"]


def test_a_save_that_cannot_be_put_back_is_never_deleted(tmp_path, monkeypatch, caplog):
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    path, swap, calls = config / "models.json", local_replay._swap, []

    def once(*args):
        calls.append(True)
        if len(calls) > 1:
            raise PermissionError("in use")
        path.write_text(json.dumps({"providers": {"secret-name": _provider("https://x.example")}}), encoding="utf-8")
        return swap(*args)

    monkeypatch.setattr(local_replay, "_swap", once)
    assert ensure_local_replay(config, locks) is False
    kept = [p for p in config.iterdir() if p.name != "models.json"]
    assert len(kept) == 1 and "secret-name" in kept[0].read_text(encoding="utf-8")
    assert kept[0].name in caplog.text and "secret-name" not in caplog.text


def _set_aside(tmp_path, monkeypatch) -> tuple[Path, Path, Path]:
    """The real failure: a newer save (port 1234) was displaced and could not be put back."""
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    path, swap, calls = config / "models.json", local_replay._swap, []

    def once(*args):
        calls.append(True)
        if len(calls) > 1:
            raise PermissionError("in use")
        newer = _provider("http://127.0.0.1:1234/v1", headers={"X-Key": "secret-value"})
        path.write_text(json.dumps({"providers": {"p": newer}}), encoding="utf-8")
        return swap(*args)

    with monkeypatch.context() as patch:
        patch.setattr(local_replay, "_swap", once)
        assert ensure_local_replay(config, locks) is False
    (kept,) = config.glob("*.old")
    return config, locks, kept


def test_newer_settings_that_were_set_aside_are_reported_until_the_user_decides(tmp_path, monkeypatch):
    config, locks, kept = _set_aside(tmp_path, monkeypatch)
    for _ in range(2):  # not only once: the next conversation would use the older settings too
        ensure_local_replay(config, locks)
        with pytest.raises(local_replay.SettingsSetAside) as refused:
            local_replay.refuse_set_aside_settings(config, locks)
        assert kept.name in str(refused.value) and str(config) in str(refused.value)
        assert "secret-value" not in str(refused.value) and "127.0.0.1:1234" not in str(refused.value)
        assert len(str(refused.value).encode("utf-8")) <= 1024  # longer messages lose their end in the panel
    assert "secret-value" in kept.read_text(encoding="utf-8")


@pytest.mark.parametrize("choice", ["rename", "copy", "delete"])
def test_each_way_the_user_can_decide_ends_the_report(tmp_path, monkeypatch, choice):
    config, locks, kept = _set_aside(tmp_path, monkeypatch)
    if choice == "rename":
        os.replace(kept, config / "models.json")
    elif choice == "copy":
        (config / "models.json").write_bytes(kept.read_bytes())
    else:
        kept.unlink()

    ensure_local_replay(config, locks)
    local_replay.refuse_set_aside_settings(config, locks)
    assert _saved(config)["p"]["baseUrl"].endswith(":11434/v1" if choice == "delete" else ":1234/v1")
    assert [p.name for p in config.iterdir()] == ["models.json"]


def test_an_old_version_that_could_not_be_deleted_is_not_reported(tmp_path, monkeypatch):
    """A virus scanner can hold the replaced file for a moment. It holds nothing models.json lacks."""
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    unlink = Path.unlink

    def in_use(self, **kwargs):
        if self.suffix == ".old":
            raise PermissionError("in use")
        return unlink(self, **kwargs)

    with monkeypatch.context() as patch:
        patch.setattr(Path, "unlink", in_use)
        ensure_local_replay(config, locks)
        assert len(list(config.glob("*.old"))) == 1
        local_replay.refuse_set_aside_settings(config, locks)
    local_replay.refuse_set_aside_settings(config, locks)
    assert [p.name for p in config.iterdir()] == ["models.json"]
    assert _saved(config)["p"]["compat"][FLAG] is True


def test_a_difference_in_type_only_is_still_a_difference(tmp_path):
    config, locks = _config(tmp_path, {"p": {"reasoning": True}})
    kept = config / f".models-{'a' * 32}.0.old"
    kept.write_text(json.dumps({"providers": {"p": {"reasoning": 1}}}), encoding="utf-8")
    with pytest.raises(local_replay.SettingsSetAside):
        local_replay.refuse_set_aside_settings(config, locks)
    assert kept.exists()


def test_a_replacement_in_progress_elsewhere_is_not_reported(tmp_path):
    """Another conversation has the lock, and its .old file exists only for an instant."""
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    held = config_lock_path(config / "models.json", locks)
    held.mkdir(parents=True)
    passing = config / f".models-{'b' * 32}.0.old"
    passing.write_text('{"providers": {}}', encoding="utf-8")
    finish = threading.Timer(0.2, lambda: (passing.unlink(), held.rmdir()))
    finish.start()
    try:
        local_replay.refuse_set_aside_settings(config, locks, wait_seconds=5)
    finally:
        finish.join()


def test_a_busy_lock_asks_the_user_to_try_again(tmp_path, monkeypatch):
    """Someone else may still be replacing the file, so nothing is known about the kept version yet."""
    config, locks, kept = _set_aside(tmp_path, monkeypatch)
    config_lock_path(config / "models.json", locks).mkdir(parents=True, exist_ok=True)
    with pytest.raises(local_replay.SettingsNotChecked, match="[Tt]ry again") as refused:
        local_replay.refuse_set_aside_settings(config, locks, wait_seconds=0.1)
    assert "secret-value" not in str(refused.value) and kept.exists()


def test_a_lock_that_cannot_be_cleared_is_named(tmp_path, monkeypatch):
    """It is old enough to be removed, but may not be: then trying again never helps."""
    config, locks, kept = _set_aside(tmp_path, monkeypatch)
    held, rename = config_lock_path(config / "models.json", locks), os.rename
    held.mkdir(parents=True, exist_ok=True)
    old = time.time() - 60
    os.utime(held, (old, old))

    def denied(source, target):
        if Path(source) == held:
            raise PermissionError(13, "denied", str(source))
        return rename(source, target)

    monkeypatch.setattr(os, "rename", denied)
    with pytest.raises(local_replay.SettingsNotChecked) as refused:
        local_replay.refuse_set_aside_settings(config, locks, wait_seconds=0.1)
    message = str(refused.value)
    assert str(held) in message and "If that does not help" in message and "access" in message
    assert "delete" not in message and held.is_dir() and kept.exists()


def test_nothing_is_deleted_without_the_lock(tmp_path):
    config, locks = _config(tmp_path, {})
    kept = config / f".models-{'a' * 32}.0.old"
    kept.write_bytes((config / "models.json").read_bytes())
    held = config_lock_path(config / "models.json", locks)
    held.mkdir(parents=True)
    local_replay.refuse_set_aside_settings(config, locks, wait_seconds=0.1)  # the same settings either way
    assert kept.exists() and held.is_dir()
    held.rmdir()
    local_replay.refuse_set_aside_settings(config, locks)
    assert not kept.exists()


def test_the_kept_version_can_be_the_older_one(tmp_path, monkeypatch):
    """A save by another program was put back, and then our own older copy could not be deleted."""
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    path, swap, unlink, calls = config / "models.json", local_replay._swap, Path.unlink, []

    def save_first(*args):
        calls.append(True)
        if len(calls) == 1:
            path.write_text(json.dumps({"providers": {"p": _provider("http://127.0.0.1:1234/v1")}}), encoding="utf-8")
        return swap(*args)

    def in_use(self, **kwargs):
        if self.name.endswith(".1.old"):
            raise PermissionError("in use")
        return unlink(self, **kwargs)

    with monkeypatch.context() as patch:
        patch.setattr(local_replay, "_swap", save_first)
        patch.setattr(Path, "unlink", in_use)
        ensure_local_replay(config, locks)
    (kept,) = config.glob("*.old")
    assert _saved(config)["p"]["baseUrl"].endswith(":1234/v1") and "11434" in kept.read_text(encoding="utf-8")

    with pytest.raises(local_replay.SettingsSetAside) as refused:
        local_replay.refuse_set_aside_settings(config, locks)
    message = str(refused.value)
    assert "cannot tell which is newer" in message and "newer version" not in message
    assert "ompare" in message and "copy" in message and kept.name in message
    assert "delete these .models-*.old files" in message  # and no other .old file, such as models.json.old


@pytest.mark.parametrize("folder", ["plain", "\u8a2d" * 60])
@pytest.mark.parametrize("count", [2, 8, 30])
def test_no_kept_version_is_left_out_silently(tmp_path, count, folder):
    (tmp_path / folder).mkdir()
    config, locks = _config(tmp_path / folder, {})
    names = [f".models-{number:032x}.0.old" for number in range(count)]
    for number, name in enumerate(names):
        (config / name).write_text(json.dumps({"providers": {"p": number}}), encoding="utf-8")
    with pytest.raises(local_replay.SettingsSetAside) as refused:
        local_replay.refuse_set_aside_settings(config, locks)
    message = str(refused.value)
    named = [name for name in names if name in message]
    assert named and (len(named) == count or f"{count - len(named)} more" in message)
    assert len(message.encode("utf-8")) <= 1024


@pytest.mark.parametrize("missing", [False, True])
def test_a_long_folder_name_does_not_cut_off_the_instructions(missing):
    from rook.agent.chat.server import _bounded_text

    names = [f".models-{number:032x}.0.old" for number in range(5)]
    for length in (170, 400):  # the second does not fit at all
        config = Path("C:/Users") / ("\u8a2d" * length) / "prime-config"
        shown = _bounded_text(local_replay.SettingsSetAside(config, names, missing=missing))
        assert "open the conversation again" in shown
        assert ("truncated" in shown) == (length == 400)


def test_a_version_set_aside_during_a_check_without_the_lock_stops_the_conversation(tmp_path, monkeypatch):
    config, locks = _config(tmp_path, {})
    harmless, conflict = (config / f".models-{letter * 32}.0.old" for letter in "ab")
    harmless.write_bytes((config / "models.json").read_bytes())
    config_lock_path(config / "models.json", locks).mkdir(parents=True)
    compare = local_replay._nothing_lost

    def meanwhile(*args):
        result = compare(*args)
        conflict.write_text('{"providers": {"p": {}}}', encoding="utf-8")
        return result

    monkeypatch.setattr(local_replay, "_nothing_lost", meanwhile)
    with pytest.raises(local_replay.SettingsNotChecked, match="[Tt]ry again"):
        local_replay.refuse_set_aside_settings(config, locks, wait_seconds=0.1)


@pytest.mark.parametrize("name", ["models.json", f".models-{'a' * 32}.0.old"])
@pytest.mark.parametrize("looks_gone", [False, True])
def test_a_file_that_cannot_be_read_is_not_a_different_version(tmp_path, monkeypatch, name, looks_gone):
    config, locks = _config(tmp_path, {})
    kept = config / f".models-{'a' * 32}.0.old"
    kept.write_bytes((config / "models.json").read_bytes())
    read = Path.read_bytes

    def denied(self):
        if self.name == name:
            raise PermissionError(13, "denied", str(self))
        return read(self)

    monkeypatch.setattr(Path, "read_bytes", denied)
    if looks_gone:  # what this answers when it has no access either
        monkeypatch.setattr(os.path, "lexists", lambda _path: False)
    with pytest.raises(local_replay.SettingsNotChecked) as refused:
        local_replay.refuse_set_aside_settings(config, locks)
    assert str(config / name) in str(refused.value) and "delete" not in str(refused.value)
    assert kept.exists()


def test_the_only_copy_is_never_offered_for_deletion(tmp_path):
    config, locks = _config(tmp_path, {})
    kept = config / f".models-{'a' * 32}.0.old"
    os.replace(config / "models.json", kept)
    with pytest.raises(local_replay.SettingsSetAside) as refused:
        local_replay.refuse_set_aside_settings(config, locks)
    message = str(refused.value)
    assert "models.json is missing" in message and "Do not delete" in message
    assert message.count("delete") == 1 and kept.name in message
    (config / "models.json").write_bytes(kept.read_bytes())  # as the message says
    local_replay.refuse_set_aside_settings(config, locks)


def test_a_version_set_aside_while_waiting_for_the_lock_is_reported(tmp_path):
    config, locks = _config(tmp_path, {"p": _provider("http://127.0.0.1:11434/v1")})
    harmless, conflict = (config / f".models-{letter * 32}.0.old" for letter in "ab")
    harmless.write_bytes((config / "models.json").read_bytes())
    held = config_lock_path(config / "models.json", locks)
    held.mkdir(parents=True)
    finish = threading.Timer(0.2, lambda: (conflict.write_text('{"providers": {}}', encoding="utf-8"), held.rmdir()))
    finish.start()
    try:
        with pytest.raises(local_replay.SettingsSetAside) as refused:
            local_replay.refuse_set_aside_settings(config, locks, wait_seconds=5)
    finally:
        finish.join()
    assert conflict.name in str(refused.value) and harmless.name not in str(refused.value)


def test_a_version_that_disappears_during_the_check_is_no_problem(tmp_path, monkeypatch):
    config, locks = _config(tmp_path, {})
    kept = config / f".models-{'a' * 32}.0.old"
    kept.write_text('{"providers": {"p": {}}}', encoding="utf-8")
    stat = Path.stat

    def then_gone(self, **kwargs):
        result = stat(self, **kwargs)
        if self == kept:
            os.unlink(kept)
        return result

    monkeypatch.setattr(Path, "stat", then_gone)
    local_replay.refuse_set_aside_settings(config, locks)


REORDERED = {"p": {"compat": {FLAG: True}, "api": "openai-completions", "models": [], "baseUrl": "http://localhost:1/v1"}}


def test_the_order_of_the_entries_does_not_matter(tmp_path):
    config, locks = _config(tmp_path, REORDERED)
    kept = config / f".models-{'a' * 32}.0.old"
    kept.write_text(
        '{"providers": {"p": {"baseUrl": "http://localhost:1/v1", "api": "openai-completions", "models": []}}}',
        encoding="utf-8",
    )
    local_replay.refuse_set_aside_settings(config, locks)
    assert not kept.exists()


def test_a_flag_that_only_the_kept_version_has_is_the_users_own(tmp_path):
    config, locks = _config(tmp_path, {"p": _provider("http://localhost:1/v1")})
    kept = config / f".models-{'a' * 32}.0.old"
    own = _provider("http://localhost:1/v1", compat={FLAG: True})
    kept.write_text(json.dumps({"providers": {"p": own}}), encoding="utf-8")
    with pytest.raises(local_replay.SettingsSetAside):
        local_replay.refuse_set_aside_settings(config, locks)
    assert kept.exists()


@pytest.mark.parametrize("raw", [TWICE.encode(), b"\xef\xbb\xbf{}", "{}".encode("utf-16"), b"{broken"])
def test_an_identical_copy_ends_the_report_even_if_it_cannot_be_read(tmp_path, raw):
    config, locks = _config(tmp_path, {})
    kept = config / f".models-{'a' * 32}.0.old"
    for path in (config / "models.json", kept):
        path.write_bytes(raw)
    local_replay.refuse_set_aside_settings(config, locks)
    assert not kept.exists() and (config / "models.json").read_bytes() == raw


@pytest.mark.parametrize("problem", ["listing", "lock"])
def test_a_check_that_fails_does_not_count_as_nothing_kept(tmp_path, monkeypatch, problem):
    config, locks = _config(tmp_path, {})
    kept = config / f".models-{'a' * 32}.0.old"
    kept.write_text('{"providers": {"p": {}}}', encoding="utf-8")

    def denied(*_args):
        raise PermissionError("secret-value")

    if problem == "listing":
        monkeypatch.setattr(os, "scandir", denied)
        monkeypatch.setattr(os, "listdir", denied)
    else:
        locks.write_text("not a folder", encoding="utf-8")
    with pytest.raises(local_replay.SettingsNotChecked) as refused:
        local_replay.refuse_set_aside_settings(config, locks)
    message = str(refused.value)
    assert str(config if problem == "listing" else locks) in message and "secret-value" not in message
    assert "Try again" in message and "If that does not help" in message


def test_a_link_with_the_name_of_a_kept_version_is_neither_followed_nor_deleted(tmp_path):
    config, locks = _config(tmp_path, {})
    target, link = tmp_path / "elsewhere", config / f".models-{'a' * 32}.0.old"
    target.write_bytes((config / "models.json").read_bytes())
    try:
        link.symlink_to(target)
    except OSError:
        pytest.skip("links cannot be made here")
    with pytest.raises(local_replay.SettingsNotChecked) as refused:
        local_replay.refuse_set_aside_settings(config, locks)
    assert link.name in str(refused.value)
    assert link.is_symlink() and target.exists()
