"""Keep a local model usable after it was cut off while still thinking.

Prime replays such a turn as an assistant message with ``content: null``. Ollama
refuses that ("invalid message content type: <nil>"), and every later message in
the conversation then fails. Prime sends ``""`` instead when the provider entry in
``models.json`` sets ``requiresAssistantAfterToolResult``. Its own endpoint editor
cannot set that flag and drops it on every save, so RookChat sets it each time a
conversation is opened. Prime reads the file then; a later save does not reach an
open conversation.

The same flag makes Prime put one short assistant line between a tool result and a
user message that directly follows it. That is harmless to a local model.

A save by someone who does not use Prime's lock is kept: the file is read again just
before it is replaced, and the version that was really replaced is looked at once more.
If that was a newer one, it is put back and the setting is applied to it instead. A
version that cannot be put back, or a replaced one that cannot be deleted, stays beside
models.json. A kept version can therefore be newer or older than models.json, and nothing
here can tell which. While one holds other settings, no conversation starts until the
user has chosen: refuse_set_aside_settings tells them.

Only local ``openai-completions`` servers are touched, an explicit value is always
kept, and nothing read from the file is logged: it may hold request headers.
"""

from __future__ import annotations

import contextlib
import ctypes
import ipaddress
import json
import logging
import os
import re
import stat
import time
import uuid
from decimal import Decimal
from pathlib import Path
from urllib.parse import urlsplit

logger = logging.getLogger(__name__)

_FLAG = "requiresAssistantAfterToolResult"
_STALE_LOCK_SECONDS = 10.0  # Prime's own threshold for models.json
_OWN_LOCK_SECONDS = 8.0  # stop relying on our lock well before Prime may take it over
_ATTEMPTS = 3
_SET_ASIDE = re.compile(rf"\.models-[0-9a-f]{{32}}\.[0-{_ATTEMPTS - 1}]\.old")
_NAMES_SHOWN = 5  # the chat shows 1024 bytes of a message


class SettingsSetAside(RuntimeError):
    """The message is shown in the chat. It names files, and never what is in them."""

    code = "settings_set_aside"

    def __init__(self, config_dir: Path, names: list[str]) -> None:
        kept = ", ".join(names[:_NAMES_SHOWN])
        if len(names) > _NAMES_SHOWN:
            kept += f" and {len(names) - _NAMES_SHOWN} more .models-*.old files"
        super().__init__(
            "Conversation not started: there are different versions of the model settings, and RookChat "
            f"cannot tell which is newer. In {config_dir}, compare models.json with {kept}. "
            "First copy all of them to a private folder outside this one; they can hold keys. "
            "To use models.json as it is, delete the .old files. "
            "To use an .old file, copy it over models.json, then delete the .old files. "
            "Then open the conversation again."
        )


class SettingsNotChecked(RuntimeError):
    """Whether other settings were kept is unknown. The message is shown in the chat."""

    code = "settings_not_checked"

    def __init__(self, config_dir: Path, reason: str) -> None:
        super().__init__(
            f"Conversation not started, because RookChat could not check the model settings in {config_dir}. {reason}"
        )


def is_set_aside(name: str) -> bool:
    """Whether RookChat gives this name to a version of models.json that it keeps."""
    return _SET_ASIDE.fullmatch(name) is not None


def _is_local(url: object) -> bool:
    if not isinstance(url, str):
        return False
    try:
        host = (urlsplit(url).hostname or "").lower()
    except ValueError:
        return False
    if not host:
        return False
    try:
        return ipaddress.ip_address(host).is_private
    except ValueError:
        return "." not in host or host.endswith((".local", ".localhost"))


def config_lock_path(file: Path, lock_dir: Path) -> Path:
    """The lock directory Prime uses for this file (LockDir::config_lock_path_for)."""
    parent = os.path.realpath(file.parent)
    if os.name == "nt" and not parent.startswith("\\\\?\\"):
        parent = "\\\\?\\UNC\\" + parent[2:] if parent.startswith("\\\\") else "\\\\?\\" + parent
    key = os.path.join(parent, file.name)
    if os.name == "nt":  # Rust to_ascii_lowercase: leave non-ASCII letters alone.
        key = "".join(c.lower() if c.isascii() else c for c in key)
    digest = 0xCBF29CE484222325
    for byte in key.encode("utf-8"):
        digest = ((digest ^ byte) * 0x100000001B3) & 0xFFFFFFFFFFFFFFFF
    return lock_dir / f"{file.name}.{digest:016x}.lock"


def _swap(path: Path, new: Path, kept: Path) -> None:
    """Replace path by new, and keep exactly the version that was replaced as kept."""
    if os.name == "nt":
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.ReplaceFileW.argtypes = [ctypes.c_wchar_p] * 3 + [ctypes.c_ulong, ctypes.c_void_p, ctypes.c_void_p]
        if not kernel.ReplaceFileW(str(path), str(new), str(kept), 0, None, None):
            raise ctypes.WinError(ctypes.get_last_error())
    else:
        os.link(path, kept)
        os.replace(new, path)


def _identity(path: Path) -> tuple[int, int]:
    found = path.stat()
    return found.st_ino, found.st_mtime_ns


def _discard_stale(path: Path) -> None:
    """Remove a lock left by a crash, but never one that another process has just taken.

    Moving it aside works for one process only, and shows which lock was caught.
    """
    aside = path.with_name(f"{path.name}.{uuid.uuid4().hex}")
    os.rename(path, aside)
    if time.time() - aside.stat().st_mtime <= _STALE_LOCK_SECONDS:
        with contextlib.suppress(OSError):  # a third process may have locked meanwhile
            os.rename(aside, path)
            return
    aside.rmdir()


@contextlib.contextmanager
def _config_lock(file: Path, lock_dir: Path, wait_seconds: float):
    """Yield a function that tells whether we hold Prime's lock for this file."""
    lock_dir.mkdir(parents=True, exist_ok=True)
    path = config_lock_path(file, lock_dir)
    deadline = time.monotonic() + wait_seconds
    since = mine = None

    def held() -> bool:
        if since is None or time.monotonic() - since >= _OWN_LOCK_SECONDS:
            return False
        try:
            return _identity(path) == mine
        except OSError:
            return False

    while since is None:
        try:
            before = time.monotonic()
            path.mkdir()
            mine = _identity(path)
            since = before
        except FileExistsError:
            with contextlib.suppress(OSError):
                if time.time() - path.stat().st_mtime > _STALE_LOCK_SECONDS:
                    _discard_stale(path)
                    continue
            if time.monotonic() >= deadline:
                break
            time.sleep(0.02)
    try:
        yield held
    finally:
        if held():  # otherwise it is someone else's by now, or old enough for Prime to clear
            with contextlib.suppress(OSError):
                path.rmdir()


def ensure_local_replay(config_dir: Path, lock_dir: Path, *, wait_seconds: float = 1.0) -> bool:
    """Set the flag on local servers in models.json. Return whether the file changed.

    Never raises for a missing, unreadable or busy file: Prime reports those itself.
    """
    for _ in range(_ATTEMPTS):
        changed = _apply_once(config_dir, lock_dir, wait_seconds)
        if changed is not None:
            return changed
    logger.warning("models.json kept changing; local replay setting was not applied")
    return False


def _exact(text: str) -> float:
    """Writing a number back must not change it."""
    number = float(text)
    try:
        if Decimal(text) == Decimal(repr(number)):
            return number
    except ArithmeticError:  # too long even for Decimal
        pass
    raise ValueError("number out of range")


def _no_duplicates(pairs: list) -> dict:
    """Writing such a file again would drop one of the two entries."""
    if len({key for key, _ in pairs}) < len(pairs):
        raise ValueError("duplicate key")
    return dict(pairs)


def _parsed(raw: bytes) -> object:
    return json.loads(raw.decode("utf-8"), object_pairs_hook=_no_duplicates, parse_float=_exact)


def _add_flag(document: object) -> bool:
    """Set the flag on local servers. Return whether that changed anything."""
    providers = document.get("providers") if isinstance(document, dict) else None
    changed = False
    for entry in providers.values() if isinstance(providers, dict) else ():
        if not isinstance(entry, dict) or entry.get("api") != "openai-completions":
            continue
        compat = entry.get("compat", {})
        if not isinstance(compat, dict) or _FLAG in compat or not _is_local(entry.get("baseUrl")):
            continue
        entry["compat"] = {**compat, _FLAG: True}
        changed = True
    return changed


def _nothing_lost(kept: Path, current: Path) -> bool:
    """Whether current holds all that kept does: the same settings, or those with our flag added."""
    try:
        old, new = kept.read_bytes(), current.read_bytes()
        if old == new:
            return True
        # Compared as text: in Python 1 == True.
        document, wanted = _parsed(old), json.dumps(_parsed(new), sort_keys=True)
        if json.dumps(document, sort_keys=True) == wanted:
            return True
        return _add_flag(document) and json.dumps(document, sort_keys=True) == wanted
    except (OSError, ValueError, RecursionError):
        return False


def _set_aside(config_dir: Path) -> list[Path]:
    try:  # not glob: it can take a folder that may not be listed for an empty one
        return [config_dir / name for name in sorted(os.listdir(config_dir)) if is_set_aside(name)]
    except FileNotFoundError:
        return []


def refuse_set_aside_settings(config_dir: Path, lock_dir: Path, *, wait_seconds: float = 1.0) -> None:
    """Raise SettingsSetAside while a kept version holds settings that models.json does not.

    Raise SettingsNotChecked if that cannot be found out now.
    """
    current = config_dir / "models.json"
    conflicts = []
    try:
        if not _set_aside(config_dir):
            return
        # Another conversation may be replacing the file right now, and its .old then exists for
        # an instant only. With the lock, whatever is there was left behind.
        with _config_lock(current, lock_dir, wait_seconds) as held:
            for path in _set_aside(config_dir):
                try:
                    regular = stat.S_ISREG(path.lstat().st_mode)
                except FileNotFoundError:
                    continue
                if not regular:  # never made by RookChat, so neither followed nor deleted
                    raise SettingsNotChecked(
                        config_dir,
                        f"{path.name} is not a regular file. Move it out of that folder, then open the conversation again.",
                    )
                if _nothing_lost(path, current):
                    if held():
                        with contextlib.suppress(OSError):  # nothing is wrong if it stays
                            path.unlink()
                elif os.path.lexists(path):
                    conflicts.append(path.name)
            certain = held()
    except OSError as exc:
        raise SettingsNotChecked(
            config_dir, f"A file or folder could not be accessed ({type(exc).__name__}). Try again in a moment."
        ) from None
    if conflicts and not certain:
        raise SettingsNotChecked(config_dir, "They may be in use right now. Try again in a moment.")
    if conflicts:
        raise SettingsSetAside(config_dir, conflicts)


def _apply_once(config_dir: Path, lock_dir: Path, wait_seconds: float) -> bool | None:
    """Whether the file was changed, or None if someone else saved it meanwhile."""
    path = config_dir / "models.json"
    temporary = config_dir / f".models-{uuid.uuid4().hex}.tmp"
    displaced: list[Path] = []
    try:
        if not path.is_file():
            return False
        with _config_lock(path, lock_dir, wait_seconds) as held:
            if not held():
                logger.warning("models.json is busy; local replay setting was not checked")
                return False
            original = path.read_bytes()
            document = _parsed(original)
            if not _add_flag(document):
                return False
            # Created inside the protected directory, so it inherits the same access rules.
            with temporary.open("x", encoding="utf-8", newline="\n") as stream:
                json.dump(document, stream, ensure_ascii=False, indent=2, allow_nan=False)
                stream.flush()
                os.fsync(stream.fileno())
            if not held():
                logger.warning("models.json took too long to write; local replay setting was not applied")
                return False
            if path.read_bytes() != original:
                return None
            candidate, expected = temporary, original
            for number in range(_ATTEMPTS):
                content = candidate.read_bytes()
                displaced.append(temporary.with_suffix(f".{number}.old"))
                _swap(path, candidate, displaced[-1])
                if displaced[-1].read_bytes() == expected:
                    displaced.pop().unlink()
                    return True if candidate == temporary else None
                candidate, expected = displaced[-1], content  # someone saved in between: that one goes back
            return False
    except (OSError, ValueError, RecursionError) as exc:
        logger.warning("local replay setting was not applied: %s", type(exc).__name__)
        return False
    finally:
        with contextlib.suppress(OSError):
            temporary.unlink(missing_ok=True)
        for version in displaced:  # a version that was replaced is only ever deleted above, once it is known to be old
            with contextlib.suppress(OSError):
                if version.exists() and not path.exists():  # the swap stopped half way
                    os.rename(version, path)
                elif version.exists():
                    logger.warning("another version of models.json is kept as %s", version.name)
