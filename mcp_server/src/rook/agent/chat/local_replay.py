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
before it is replaced, and nothing is written if it changed. Only a save that lands
between that read and the replacement, one system call later, could still be lost.

Only local ``openai-completions`` servers are touched, an explicit value is always
kept, and nothing read from the file is logged: it may hold request headers.
"""

from __future__ import annotations

import contextlib
import ipaddress
import json
import logging
import os
import time
import uuid
from pathlib import Path
from urllib.parse import urlsplit

logger = logging.getLogger(__name__)

_FLAG = "requiresAssistantAfterToolResult"
_STALE_LOCK_SECONDS = 10.0  # Prime's own threshold for models.json
_OWN_LOCK_SECONDS = 8.0  # stop relying on our lock well before Prime may take it over
_ATTEMPTS = 3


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


@contextlib.contextmanager
def _config_lock(file: Path, lock_dir: Path, wait_seconds: float):
    """Yield a function that tells whether we hold Prime's lock for this file."""
    lock_dir.mkdir(parents=True, exist_ok=True)
    path = config_lock_path(file, lock_dir)
    deadline = time.monotonic() + wait_seconds
    since = None

    def held() -> bool:
        return since is not None and time.monotonic() - since < _OWN_LOCK_SECONDS

    while since is None:
        try:
            before = time.monotonic()
            path.mkdir()
            since = before
        except FileExistsError:
            with contextlib.suppress(OSError):
                if time.time() - path.stat().st_mtime > _STALE_LOCK_SECONDS:
                    path.rmdir()
                    continue
            if time.monotonic() >= deadline:
                break
            time.sleep(0.02)
    try:
        yield held
    finally:
        if held():  # otherwise it may be someone else's by now, and Prime clears an old one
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


def _apply_once(config_dir: Path, lock_dir: Path, wait_seconds: float) -> bool | None:
    """Whether the file was changed, or None if someone else saved it meanwhile."""
    path = config_dir / "models.json"
    temporary = config_dir / f".models-{uuid.uuid4().hex}.tmp"
    try:
        if not path.is_file():
            return False
        with _config_lock(path, lock_dir, wait_seconds) as held:
            if not held():
                logger.warning("models.json is busy; local replay setting was not checked")
                return False
            original = path.read_bytes()
            document = json.loads(original.decode("utf-8"))
            providers = document.get("providers") if isinstance(document, dict) else None
            changed = False
            for entry in providers.values() if isinstance(providers, dict) else ():
                if not isinstance(entry, dict) or entry.get("api") != "openai-completions":
                    continue
                compat = entry.get("compat") or {}
                if not isinstance(compat, dict) or _FLAG in compat or not _is_local(entry.get("baseUrl")):
                    continue
                entry["compat"] = {**compat, _FLAG: True}
                changed = True
            if not changed:
                return False
            # Created inside the protected directory, so it inherits the same access rules.
            with temporary.open("x", encoding="utf-8", newline="\n") as stream:
                json.dump(document, stream, ensure_ascii=False, indent=2)
                stream.flush()
                os.fsync(stream.fileno())
            if not held():
                logger.warning("models.json took too long to write; local replay setting was not applied")
                return False
            if path.read_bytes() != original:
                return None
            os.replace(temporary, path)
            return True
    except (OSError, ValueError, RecursionError) as exc:
        logger.warning("local replay setting was not applied: %s", type(exc).__name__)
        return False
    finally:
        with contextlib.suppress(OSError):
            temporary.unlink(missing_ok=True)
