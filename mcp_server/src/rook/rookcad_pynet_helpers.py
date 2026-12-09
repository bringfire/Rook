"""Python.NET interop helpers for scripts running inside Rhino.Inside.AutoCAD.

These helpers are host-safe and pure-Python (no AutoCAD DLL imports at module import
time) so they work inside both ``rhino_execute`` inside ``acad.exe`` and offline tests.
"""

from __future__ import annotations

from contextlib import contextmanager
from typing import Any, Iterator


@contextmanager
def document_lock(
    doc: Any,
    mode: Any = None,
    command_name: str | None = None,
    prompt_if_fails: bool = False,
) -> Iterator[Any]:
    """Context manager wrapping ``Autodesk.AutoCAD.ApplicationServices.Document.LockDocument``.

    Example inside ``rhino_execute``::

        from rook.rookcad_pynet_helpers import document_lock, transaction
        with document_lock(doc), transaction(doc.Database, commit=True) as tr:
            ...
    """
    if doc is None:
        raise ValueError("document_lock requires a non-None AutoCAD Document instance.")

    if mode is None:
        if command_name is not None or prompt_if_fails:
            raise ValueError(
                "document_lock requires an explicit DocumentLockMode 'mode' when "
                "'command_name' or 'prompt_if_fails' is provided."
            )
        lock_handle = doc.LockDocument()
    else:
        resolved_name = command_name or ""
        lock_handle = doc.LockDocument(mode, resolved_name, resolved_name, bool(prompt_if_fails))

    try:
        yield lock_handle
    finally:
        if hasattr(lock_handle, "Dispose"):
            lock_handle.Dispose()


@contextmanager
def transaction(db: Any, commit: bool = False) -> Iterator[Any]:
    """Context manager around ``db.TransactionManager.StartTransaction()``.

    Read-only by default (``commit=False``): aborts clean if an exception occurs and
    commits only when ``commit=True`` and the body exits normally.
    """
    if db is None:
        raise ValueError("transaction requires a non-None AutoCAD Database instance.")

    tm = db.TransactionManager
    tr = tm.StartTransaction()
    committed = False
    try:
        yield tr
        if commit and hasattr(tr, "Commit"):
            tr.Commit()
            committed = True
    except BaseException:
        if not committed and hasattr(tr, "Abort"):
            tr.Abort()
        raise
    finally:
        if hasattr(tr, "Dispose"):
            tr.Dispose()


def enum_value(enum_type: Any, value: str | int | Any) -> Any:
    """Resolve a .NET enum member from string name, int, or existing enum instance."""
    if isinstance(value, str):
        name = value.strip()
        if hasattr(enum_type, name):
            return getattr(enum_type, name)
        for member_name in dir(enum_type):
            if member_name.lower() == name.lower():
                return getattr(enum_type, member_name)
        raise ValueError(f"Enum {enum_type!r} has no member matching {value!r}.")

    if isinstance(value, int) and not isinstance(value, bool):
        return enum_type(value)

    return value


def call_extension(ext_class: Any, method_name: str, target: Any, *args: Any) -> Any:
    """Invoke a C# static extension method under Python.NET cleanly."""
    fn = getattr(ext_class, method_name, None)
    if fn is None:
        raise AttributeError(f"Extension class {ext_class!r} has no method {method_name!r}.")
    return fn(target, *args)


def iter_xdata(db_object: Any, app_name: str | None = None) -> list[tuple[str, list[tuple[int, Any]]]]:
    """Decode ``DBObject.XData`` / ``GetXDataForApplication`` into ``[(app, [(code, val), ...])]``."""
    if db_object is None:
        return []

    rb = (
        db_object.GetXDataForApplication(app_name)
        if app_name
        else db_object.XData
    )
    if rb is None:
        return []

    try:
        values = rb.AsArray() if hasattr(rb, "AsArray") else list(rb)
        grouped: list[tuple[str, list[tuple[int, Any]]]] = []
        current_app: str | None = None
        current_entries: list[tuple[int, Any]] = []

        for tv in values:
            code = int(tv.TypeCode)
            val = tv.Value
            if code == 1001:
                if current_app is not None:
                    grouped.append((current_app, current_entries))
                current_app = str(val or "")
                current_entries = []
            elif current_app is not None:
                current_entries.append((code, val))

        if current_app is not None:
            grouped.append((current_app, current_entries))

        return grouped
    finally:
        if hasattr(rb, "Dispose"):
            rb.Dispose()
