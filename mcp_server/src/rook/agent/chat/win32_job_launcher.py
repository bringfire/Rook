"""Atomic creation-time Win32 Job Object and handle-list process launcher."""

from __future__ import annotations

import asyncio
from collections import deque
import contextlib
import ctypes
from ctypes import wintypes
import os
import subprocess
import threading
import time
from collections.abc import Mapping, Sequence
from pathlib import Path


class OwnerProcessUnavailable(RuntimeError):
    """Raised when the owning Rhino process cannot be verified as live."""


if os.name == "nt":
    _kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)

    HANDLE = wintypes.HANDLE
    DWORD = wintypes.DWORD
    BOOL = wintypes.BOOL
    WORD = wintypes.WORD
    LPVOID = wintypes.LPVOID
    LPCVOID = wintypes.LPCVOID
    LPCWSTR = wintypes.LPCWSTR
    LPWSTR = wintypes.LPWSTR
    SIZE_T = ctypes.c_size_t
    PSIZE_T = ctypes.POINTER(SIZE_T)
    ULONG_PTR = ctypes.c_size_t

    class FILETIME(ctypes.Structure):
        _fields_ = [
            ("dwLowDateTime", DWORD),
            ("dwHighDateTime", DWORD),
        ]

    class SECURITY_ATTRIBUTES(ctypes.Structure):
        _fields_ = [
            ("nLength", DWORD),
            ("lpSecurityDescriptor", LPVOID),
            ("bInheritHandle", BOOL),
        ]

    class STARTUPINFOW(ctypes.Structure):
        _fields_ = [
            ("cb", DWORD),
            ("lpReserved", LPWSTR),
            ("lpDesktop", LPWSTR),
            ("lpTitle", LPWSTR),
            ("dwX", DWORD),
            ("dwY", DWORD),
            ("dwXSize", DWORD),
            ("dwYSize", DWORD),
            ("dwXCountChars", DWORD),
            ("dwYCountChars", DWORD),
            ("dwFillAttribute", DWORD),
            ("dwFlags", DWORD),
            ("wShowWindow", WORD),
            ("cbReserved2", WORD),
            ("lpReserved2", ctypes.POINTER(ctypes.c_ubyte)),
            ("hStdInput", HANDLE),
            ("hStdOutput", HANDLE),
            ("hStdError", HANDLE),
        ]

    class STARTUPINFOEXW(ctypes.Structure):
        _fields_ = [
            ("StartupInfo", STARTUPINFOW),
            ("lpAttributeList", LPVOID),
        ]

    class PROCESS_INFORMATION(ctypes.Structure):
        _fields_ = [
            ("hProcess", HANDLE),
            ("hThread", HANDLE),
            ("dwProcessId", DWORD),
            ("dwThreadId", DWORD),
        ]

    class JOBOBJECT_BASIC_LIMIT_INFORMATION(ctypes.Structure):
        _fields_ = [
            ("PerProcessUserTimeLimit", ctypes.c_int64),
            ("PerJobUserTimeLimit", ctypes.c_int64),
            ("LimitFlags", DWORD),
            ("MinimumWorkingSetSize", SIZE_T),
            ("MaximumWorkingSetSize", SIZE_T),
            ("ActiveProcessLimit", DWORD),
            ("Affinity", ULONG_PTR),
            ("PriorityClass", DWORD),
            ("SchedulingClass", DWORD),
        ]

    class IO_COUNTERS(ctypes.Structure):
        _fields_ = [
            ("ReadOperationCount", ctypes.c_uint64),
            ("WriteOperationCount", ctypes.c_uint64),
            ("OtherOperationCount", ctypes.c_uint64),
            ("ReadTransferCount", ctypes.c_uint64),
            ("WriteTransferCount", ctypes.c_uint64),
            ("OtherTransferCount", ctypes.c_uint64),
        ]

    class JOBOBJECT_EXTENDED_LIMIT_INFORMATION(ctypes.Structure):
        _fields_ = [
            ("BasicLimitInformation", JOBOBJECT_BASIC_LIMIT_INFORMATION),
            ("IoInfo", IO_COUNTERS),
            ("ProcessMemoryLimit", SIZE_T),
            ("JobMemoryLimit", SIZE_T),
            ("PeakProcessMemoryUsed", SIZE_T),
            ("PeakJobMemoryUsed", SIZE_T),
        ]

    _INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value
    _JOB_OBJECT_EXTENDED_LIMIT_INFORMATION = 9
    _JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000
    _STARTF_USESTDHANDLES = 0x00000100
    _CREATE_NO_WINDOW = 0x08000000
    _CREATE_UNICODE_ENVIRONMENT = 0x00000400
    _EXTENDED_STARTUPINFO_PRESENT = 0x00080000
    _HANDLE_FLAG_INHERIT = 0x00000001
    _PROC_THREAD_ATTRIBUTE_HANDLE_LIST = 0x00020002
    _PROC_THREAD_ATTRIBUTE_JOB_LIST = 0x0002000D
    _SYNCHRONIZE = 0x00100000
    _PROCESS_QUERY_LIMITED_INFORMATION = 0x00001000
    _INFINITE = 0xFFFFFFFF
    _WAIT_OBJECT_0 = 0x00000000
    _WAIT_OBJECT_1 = 0x00000001
    _WAIT_TIMEOUT = 0x00000102
    _WAIT_FAILED = 0xFFFFFFFF
    _STILL_ACTIVE = 259
    _ERROR_INSUFFICIENT_BUFFER = 122
    _ERROR_FILE_NOT_FOUND = 2
    _ERROR_INVALID_PARAMETER = 87
    _ERROR_OPERATION_ABORTED = 995

    _kernel32.CreateJobObjectW.argtypes = [ctypes.POINTER(SECURITY_ATTRIBUTES), LPCWSTR]
    _kernel32.CreateJobObjectW.restype = HANDLE

    _kernel32.SetInformationJobObject.argtypes = [HANDLE, ctypes.c_int, LPVOID, DWORD]
    _kernel32.SetInformationJobObject.restype = BOOL

    _kernel32.CreatePipe.argtypes = [
        ctypes.POINTER(HANDLE),
        ctypes.POINTER(HANDLE),
        ctypes.POINTER(SECURITY_ATTRIBUTES),
        DWORD,
    ]
    _kernel32.CreatePipe.restype = BOOL

    _kernel32.SetHandleInformation.argtypes = [HANDLE, DWORD, DWORD]
    _kernel32.SetHandleInformation.restype = BOOL

    _kernel32.InitializeProcThreadAttributeList.argtypes = [LPVOID, DWORD, DWORD, PSIZE_T]
    _kernel32.InitializeProcThreadAttributeList.restype = BOOL

    _kernel32.UpdateProcThreadAttribute.argtypes = [
        LPVOID,
        DWORD,
        ULONG_PTR,
        LPVOID,
        SIZE_T,
        LPVOID,
        PSIZE_T,
    ]
    _kernel32.UpdateProcThreadAttribute.restype = BOOL

    _kernel32.DeleteProcThreadAttributeList.argtypes = [LPVOID]
    _kernel32.DeleteProcThreadAttributeList.restype = None

    _kernel32.CreateProcessW.argtypes = [
        LPCWSTR,
        LPWSTR,
        LPVOID,
        LPVOID,
        BOOL,
        DWORD,
        LPVOID,
        LPCWSTR,
        LPVOID,
        ctypes.POINTER(PROCESS_INFORMATION),
    ]
    _kernel32.CreateProcessW.restype = BOOL

    _kernel32.OpenProcess.argtypes = [DWORD, BOOL, DWORD]
    _kernel32.OpenProcess.restype = HANDLE

    _kernel32.GetProcessTimes.argtypes = [
        HANDLE,
        ctypes.POINTER(FILETIME),
        ctypes.POINTER(FILETIME),
        ctypes.POINTER(FILETIME),
        ctypes.POINTER(FILETIME),
    ]
    _kernel32.GetProcessTimes.restype = BOOL

    _kernel32.WaitForSingleObject.argtypes = [HANDLE, DWORD]
    _kernel32.WaitForSingleObject.restype = DWORD

    _kernel32.CreateEventW.argtypes = [LPVOID, BOOL, BOOL, LPCWSTR]
    _kernel32.CreateEventW.restype = HANDLE

    _kernel32.SetEvent.argtypes = [HANDLE]
    _kernel32.SetEvent.restype = BOOL

    _kernel32.WaitForMultipleObjects.argtypes = [DWORD, LPVOID, BOOL, DWORD]
    _kernel32.WaitForMultipleObjects.restype = DWORD

    _kernel32.CancelIoEx.argtypes = [HANDLE, LPVOID]
    _kernel32.CancelIoEx.restype = BOOL

    _kernel32.GetExitCodeProcess.argtypes = [HANDLE, ctypes.POINTER(DWORD)]
    _kernel32.GetExitCodeProcess.restype = BOOL

    _kernel32.TerminateProcess.argtypes = [HANDLE, ctypes.c_uint]
    _kernel32.TerminateProcess.restype = BOOL

    _kernel32.CloseHandle.argtypes = [HANDLE]
    _kernel32.CloseHandle.restype = BOOL

    _kernel32.ReadFile.argtypes = [
        HANDLE,
        LPVOID,
        DWORD,
        ctypes.POINTER(DWORD),
        LPVOID,
    ]
    _kernel32.ReadFile.restype = BOOL

    _kernel32.WriteFile.argtypes = [
        HANDLE,
        LPCVOID,
        DWORD,
        ctypes.POINTER(DWORD),
        LPVOID,
    ]
    _kernel32.WriteFile.restype = BOOL


def _is_valid_handle(handle: int | None) -> bool:
    return handle is not None and handle != 0 and (os.name != "nt" or handle != _INVALID_HANDLE_VALUE)


def close_handle(handle: int | None) -> None:
    if os.name != "nt" or not _is_valid_handle(handle):
        return
    _kernel32.CloseHandle(HANDLE(handle))


def create_kill_on_close_job() -> int:
    if os.name != "nt":
        raise NotImplementedError("Win32 Job Objects are supported only on Windows")
    sa = SECURITY_ATTRIBUTES()
    sa.nLength = ctypes.sizeof(SECURITY_ATTRIBUTES)
    sa.lpSecurityDescriptor = None
    sa.bInheritHandle = False
    h_job = _kernel32.CreateJobObjectW(ctypes.byref(sa), None)
    if not _is_valid_handle(h_job):
        raise ctypes.WinError(ctypes.get_last_error())
    info = JOBOBJECT_EXTENDED_LIMIT_INFORMATION()
    info.BasicLimitInformation.LimitFlags = _JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    if not _kernel32.SetInformationJobObject(
        HANDLE(h_job),
        _JOB_OBJECT_EXTENDED_LIMIT_INFORMATION,
        ctypes.byref(info),
        ctypes.sizeof(info),
    ):
        err = ctypes.get_last_error()
        close_handle(h_job)
        raise ctypes.WinError(err)
    return int(h_job)


def get_process_creation_time_filetime(process_handle: int) -> int:
    if os.name != "nt":
        raise NotImplementedError("GetProcessTimes is supported only on Windows")
    created = FILETIME()
    exited = FILETIME()
    kernel = FILETIME()
    user = FILETIME()
    if not _kernel32.GetProcessTimes(
        HANDLE(process_handle),
        ctypes.byref(created),
        ctypes.byref(exited),
        ctypes.byref(kernel),
        ctypes.byref(user),
    ):
        raise ctypes.WinError(ctypes.get_last_error())
    return (int(created.dwHighDateTime) << 32) | int(created.dwLowDateTime)


def open_verified_owner_process(pid: int, expected_start_filetime: int) -> int:
    if os.name != "nt":
        raise NotImplementedError("Owner handle verification is supported only on Windows")
    if pid <= 0 or expected_start_filetime <= 0:
        raise OwnerProcessUnavailable("invalid owner process identity")
    handle = _kernel32.OpenProcess(_SYNCHRONIZE | _PROCESS_QUERY_LIMITED_INFORMATION, False, int(pid))
    if not _is_valid_handle(handle):
        raise OwnerProcessUnavailable(f"owner process {pid} could not be opened")
    h_int = int(handle)
    try:
        actual_ft = get_process_creation_time_filetime(h_int)
        if actual_ft != expected_start_filetime:
            raise OwnerProcessUnavailable(
                f"owner process {pid} start time {actual_ft} differs from {expected_start_filetime}"
            )
        if _kernel32.WaitForSingleObject(HANDLE(h_int), 0) == _WAIT_OBJECT_0:
            raise OwnerProcessUnavailable(f"owner process {pid} has already exited")
        return h_int
    except Exception:
        close_handle(h_int)
        raise


def wait_handle_sync(handle: int, timeout_ms: int | None = None) -> bool:
    if os.name != "nt":
        raise NotImplementedError("WaitForSingleObject is supported only on Windows")
    dw_timeout = _INFINITE if timeout_ms is None else max(0, int(timeout_ms))
    result = _kernel32.WaitForSingleObject(HANDLE(handle), dw_timeout)
    if result == _WAIT_OBJECT_0:
        return True
    if result == _WAIT_TIMEOUT:
        return False
    raise ctypes.WinError(ctypes.get_last_error())


def create_manual_reset_event() -> int:
    if os.name != "nt":
        raise NotImplementedError("CreateEventW is supported only on Windows")
    handle = _kernel32.CreateEventW(None, True, False, None)
    if not _is_valid_handle(handle):
        raise ctypes.WinError(ctypes.get_last_error())
    return int(handle)


def set_event(handle: int | None) -> None:
    if os.name != "nt" or not _is_valid_handle(handle):
        return
    _kernel32.SetEvent(HANDLE(handle))


def wait_handle_or_event_sync(handle: int, cancel_event: int) -> bool:
    """Wait on `handle` or `cancel_event`; return True if `handle` signaled, False if cancelled."""
    if os.name != "nt":
        raise NotImplementedError("WaitForMultipleObjects is supported only on Windows")
    handles = (HANDLE * 2)(HANDLE(handle), HANDLE(cancel_event))
    result = _kernel32.WaitForMultipleObjects(2, handles, False, _INFINITE)
    if result == _WAIT_OBJECT_0:
        return True
    if result == _WAIT_OBJECT_1:
        return False
    raise ctypes.WinError(ctypes.get_last_error())


def wait_process_pid_gone(
    pid: int,
    timeout_seconds: float,
    expected_start_id: str | None = None,
) -> str:
    """Confirm whether `pid` (and optional `win:<filetime>` start id) has exited."""
    if os.name != "nt":
        raise NotImplementedError("Win32 PID verification is supported only on Windows")
    if pid <= 0:
        return "unknown"
    handle = _kernel32.OpenProcess(_SYNCHRONIZE | _PROCESS_QUERY_LIMITED_INFORMATION, False, int(pid))
    if not _is_valid_handle(handle):
        err = ctypes.get_last_error()
        if err in {_ERROR_INVALID_PARAMETER, _ERROR_FILE_NOT_FOUND}:
            return "gone"
        return "unknown"
    h_int = int(handle)
    try:
        if expected_start_id is not None:
            try:
                actual_start_id = f"win:{get_process_creation_time_filetime(h_int)}"
            except OSError:
                return "unknown"
            if actual_start_id != expected_start_id:
                return "gone"
        try:
            signaled = wait_handle_sync(h_int, int(max(0.0, timeout_seconds) * 1000))
        except OSError:
            return "unknown"
        return "gone" if signaled else "live"
    finally:
        close_handle(h_int)


_PIPE_WRITE_CHUNK_BYTES = 16 * 1024
_PIPE_HIGH_WATER_BYTES = 64 * 1024
_PIPE_LOW_WATER_BYTES = 16 * 1024


class _Win32PipeWriteTransport(asyncio.WriteTransport):
    """Non-blocking asyncio WriteTransport backed by a dedicated Win32 pipe writer thread."""

    def __init__(self, handle: int, loop: asyncio.AbstractEventLoop) -> None:
        super().__init__()
        self._handle: int | None = int(handle)
        self._loop = loop
        self._cond = threading.Condition()
        self._queue: deque[bytes | None] = deque()
        self._pending_bytes = 0
        self._closing = False
        self._aborted = False
        self._eof_queued = False
        self._error: BaseException | None = None
        self._drain_waiters: list[asyncio.Future[None]] = []
        self._thread_finished = asyncio.Event()
        self._abort_nudger_started = False
        self._writer_thread = threading.Thread(
            target=self._writer_loop,
            name="win32-pipe-writer",
            daemon=True,
        )
        self._writer_thread.start()

    def _notify_thread_finished(self) -> None:
        def _apply() -> None:
            self._thread_finished.set()

        try:
            current_loop = asyncio.get_running_loop()
        except RuntimeError:
            current_loop = None
        if current_loop is self._loop:
            _apply()
            return
        with contextlib.suppress(RuntimeError):
            if not self._loop.is_closed():
                self._loop.call_soon_threadsafe(_apply)

    def _wake_drain_waiters_locked(self, exc: BaseException | None = None) -> None:
        if not self._drain_waiters:
            return
        waiters = list(self._drain_waiters)
        self._drain_waiters.clear()

        def _resolve_all() -> None:
            for waiter in waiters:
                if waiter.done():
                    continue
                if exc is not None:
                    waiter.set_exception(exc)
                else:
                    waiter.set_result(None)

        try:
            current_loop = asyncio.get_running_loop()
        except RuntimeError:
            current_loop = None
        if current_loop is self._loop:
            _resolve_all()
            return
        with contextlib.suppress(RuntimeError):
            if not self._loop.is_closed():
                self._loop.call_soon_threadsafe(_resolve_all)

    def _writer_loop(self) -> None:
        try:
            while True:
                with self._cond:
                    while not self._queue and not self._aborted and self._error is None:
                        self._cond.wait()
                    if self._aborted or self._error is not None:
                        break
                    item = self._queue.popleft()
                    if item is None:
                        if not self._queue and self._pending_bytes == 0:
                            self._wake_drain_waiters_locked()
                        break
                    handle = self._handle
                if not _is_valid_handle(handle):
                    self._record_error(BrokenPipeError("stdin pipe handle is invalid"))
                    break
                offset = 0
                total = len(item)
                while offset < total:
                    with self._cond:
                        if self._aborted or self._error is not None:
                            return
                        active_handle = self._handle
                    if not _is_valid_handle(active_handle):
                        self._record_error(BrokenPipeError("stdin pipe handle is invalid"))
                        return
                    end = min(offset + _PIPE_WRITE_CHUNK_BYTES, total)
                    chunk = item[offset:end]
                    written = DWORD(0)
                    buf = ctypes.create_string_buffer(chunk, len(chunk))
                    ok = _kernel32.WriteFile(
                        HANDLE(active_handle),
                        buf,
                        len(chunk),
                        ctypes.byref(written),
                        None,
                    )
                    if not ok:
                        err_code = ctypes.get_last_error()
                        if self._aborted or err_code == _ERROR_OPERATION_ABORTED:
                            return
                        self._record_error(ctypes.WinError(err_code))
                        return
                    wrote = int(written.value)
                    if wrote == 0:
                        self._record_error(BrokenPipeError("short WriteFile on stdin pipe"))
                        return
                    offset += wrote
                    with self._cond:
                        self._pending_bytes = max(0, self._pending_bytes - wrote)
                        has_more_data = any(entry is not None for entry in self._queue)
                        if not has_more_data and self._pending_bytes == 0 and offset >= total:
                            self._wake_drain_waiters_locked()
        finally:
            with self._cond:
                handle = self._handle
                self._handle = None
                self._queue.clear()
                self._pending_bytes = 0
                self._closing = True
                self._wake_drain_waiters_locked(self._error)
            close_handle(handle)
            self._notify_thread_finished()

    def _record_error(self, exc: BaseException) -> None:
        with self._cond:
            if self._error is None:
                self._error = exc
            self._queue.clear()
            self._pending_bytes = 0
            self._wake_drain_waiters_locked(self._error)
            self._cond.notify_all()

    def is_closing(self) -> bool:
        return self._closing or self._handle is None

    def get_write_buffer_size(self) -> int:
        return self._pending_bytes

    def can_write_eof(self) -> bool:
        return True

    def write(self, data: bytes | bytearray | memoryview) -> None:
        raw = bytes(data)
        if not raw:
            return
        with self._cond:
            if self._error is not None:
                raise self._error
            if self._closing or self._eof_queued or self._handle is None:
                raise BrokenPipeError("stdin pipe is closed")
            self._queue.append(raw)
            self._pending_bytes += len(raw)
            self._cond.notify()

    async def drain(self) -> None:
        while True:
            with self._cond:
                if self._error is not None:
                    raise self._error
                if not any(entry is not None for entry in self._queue) and self._pending_bytes == 0:
                    break
                waiter = self._loop.create_future()
                self._drain_waiters.append(waiter)
            try:
                await waiter
            except asyncio.CancelledError:
                with self._cond:
                    with contextlib.suppress(ValueError):
                        self._drain_waiters.remove(waiter)
                raise
        await asyncio.sleep(0)
        if self._error is not None:
            raise self._error

    def write_eof(self) -> None:
        with self._cond:
            if self._closing or self._eof_queued or self._aborted or self._handle is None:
                return
            self._eof_queued = True
            self._closing = True
            self._queue.append(None)
            self._cond.notify_all()

    def close(self) -> None:
        self.write_eof()
        with self._cond:
            self._closing = True
            self._cond.notify_all()

    async def wait_closed(self) -> None:
        self.close()
        await self._thread_finished.wait()

    def _nudge_abort_loop(self) -> None:
        while self._writer_thread.is_alive():
            with self._cond:
                if not _is_valid_handle(self._handle):
                    break
                with contextlib.suppress(Exception):
                    _kernel32.CancelIoEx(HANDLE(self._handle), None)
            time.sleep(0.01)

    def abort(self) -> None:
        start_nudger = False
        with self._cond:
            had_unflushed = any(entry is not None for entry in self._queue) or self._pending_bytes > 0
            if had_unflushed and self._error is None:
                self._error = BrokenPipeError("stdin pipe aborted before flush")
            self._closing = True
            self._aborted = True
            self._queue.clear()
            self._pending_bytes = 0
            self._wake_drain_waiters_locked(self._error)
            self._cond.notify_all()
            if _is_valid_handle(self._handle):
                with contextlib.suppress(Exception):
                    _kernel32.CancelIoEx(HANDLE(self._handle), None)
                if self._writer_thread.is_alive() and not self._abort_nudger_started:
                    self._abort_nudger_started = True
                    start_nudger = True
        if start_nudger:
            threading.Thread(
                target=self._nudge_abort_loop,
                name="win32-pipe-abort-nudge",
                daemon=True,
            ).start()


class PipeWriter(asyncio.StreamWriter):
    """Async StreamWriter backed directly by a non-blocking Win32 pipe transport."""

    def __init__(
        self,
        handle: int,
        loop: asyncio.AbstractEventLoop | None = None,
    ) -> None:
        active_loop = loop or asyncio.get_running_loop()
        super().__init__(_Win32PipeWriteTransport(handle, active_loop), asyncio.Protocol(), None, active_loop)

    async def drain(self) -> None:
        await self._transport.drain()

    async def wait_closed(self) -> None:
        await self._transport.wait_closed()


class JobScopedProcess:
    """Running Windows child process created atomically inside a Job Object."""

    def __init__(
        self,
        *,
        pid: int,
        process_handle: int,
        creation_time_filetime: int,
        job_handle: int | None,
        owns_job: bool,
        stdin: PipeWriter | None,
        stdout: asyncio.StreamReader | None,
        stderr: asyncio.StreamReader | None,
        reader_threads: list[threading.Thread],
    ) -> None:
        self.pid = pid
        self._process_handle: int | None = process_handle
        self.creation_time_filetime = creation_time_filetime
        self.process_start_id = f"win:{creation_time_filetime}"
        self._job_handle: int | None = job_handle
        self._owns_job = owns_job
        self.stdin = stdin
        self.stdout = stdout
        self.stderr = stderr
        self._reader_threads = reader_threads
        self._returncode: int | None = None
        self._wait_task: asyncio.Task[int] | None = None
        self._handle_lock = threading.Lock()
        self._wait_active = False
        self._close_requested = False
        self._wait_stop_event: int | None = create_manual_reset_event() if os.name == "nt" else None
        self._closed = False

    @property
    def returncode(self) -> int | None:
        if self._returncode is not None:
            return self._returncode
        with self._handle_lock:
            handle = self._process_handle
            if not _is_valid_handle(handle):
                return self._returncode
            code = DWORD(0)
            if _kernel32.GetExitCodeProcess(HANDLE(handle), ctypes.byref(code)):
                if int(code.value) != _STILL_ACTIVE:
                    self._returncode = int(code.value)
        return self._returncode

    def _wait_sync(self) -> int:
        if self._returncode is not None:
            return self._returncode
        handle_to_wait: int | None = None
        stop_event: int | None = None
        with self._handle_lock:
            if self._returncode is not None:
                return self._returncode
            if _is_valid_handle(self._process_handle) and _is_valid_handle(self._wait_stop_event):
                handle_to_wait = self._process_handle
                stop_event = self._wait_stop_event
                self._wait_active = True
        if handle_to_wait is None or stop_event is None:
            return 1 if self._returncode is None else self._returncode
        try:
            signaled = wait_handle_or_event_sync(handle_to_wait, stop_event)
            code = DWORD(0)
            if signaled:
                if _kernel32.GetExitCodeProcess(HANDLE(handle_to_wait), ctypes.byref(code)):
                    self._returncode = int(code.value)
                else:
                    self._returncode = 1
            elif _kernel32.GetExitCodeProcess(HANDLE(handle_to_wait), ctypes.byref(code)):
                if int(code.value) != _STILL_ACTIVE:
                    self._returncode = int(code.value)
            for thread in self._reader_threads:
                thread.join(timeout=2.0)
            return 1 if self._returncode is None else self._returncode
        finally:
            p_handle: int | None = None
            ev_handle: int | None = None
            with self._handle_lock:
                self._wait_active = False
                if self._close_requested:
                    p_handle = self._process_handle
                    self._process_handle = None
                    ev_handle = self._wait_stop_event
                    self._wait_stop_event = None
            close_handle(p_handle)
            close_handle(ev_handle)

    async def wait(self) -> int:
        if self._returncode is not None:
            return self._returncode
        if self._wait_task is None:
            self._wait_task = asyncio.create_task(asyncio.to_thread(self._wait_sync))
        return await asyncio.shield(self._wait_task)

    def terminate(self) -> None:
        with self._handle_lock:
            if self._returncode is not None or not _is_valid_handle(self._process_handle):
                return
            code = DWORD(0)
            if _kernel32.GetExitCodeProcess(HANDLE(self._process_handle), ctypes.byref(code)):
                if int(code.value) != _STILL_ACTIVE:
                    self._returncode = int(code.value)
                    return
            _kernel32.TerminateProcess(HANDLE(self._process_handle), 1)

    def kill(self) -> None:
        self.terminate()

    def close(self) -> None:
        if self._closed:
            return
        self._closed = True
        if self.stdin is not None:
            self.stdin.transport.abort()
        if self._owns_job:
            jhandle = self._job_handle
            self._job_handle = None
            close_handle(jhandle)
        p_handle: int | None = None
        ev_handle: int | None = None
        with self._handle_lock:
            self._close_requested = True
            active = self._wait_active
            if active:
                set_event(self._wait_stop_event)
            else:
                p_handle = self._process_handle
                self._process_handle = None
                ev_handle = self._wait_stop_event
                self._wait_stop_event = None
        if not active:
            close_handle(p_handle)
            close_handle(ev_handle)


def _create_inheritable_pipe(*, child_reads: bool) -> tuple[int, int]:
    """Create a unidirectional pipe where only the child endpoint is inheritable."""
    sa = SECURITY_ATTRIBUTES()
    sa.nLength = ctypes.sizeof(SECURITY_ATTRIBUTES)
    sa.lpSecurityDescriptor = None
    sa.bInheritHandle = True
    read_h = HANDLE()
    write_h = HANDLE()
    if not _kernel32.CreatePipe(ctypes.byref(read_h), ctypes.byref(write_h), ctypes.byref(sa), 0):
        raise ctypes.WinError(ctypes.get_last_error())
    r_val = int(read_h.value)
    w_val = int(write_h.value)
    try:
        parent_end = w_val if child_reads else r_val
        if not _kernel32.SetHandleInformation(HANDLE(parent_end), _HANDLE_FLAG_INHERIT, 0):
            raise ctypes.WinError(ctypes.get_last_error())
        return r_val, w_val
    except Exception:
        close_handle(r_val)
        close_handle(w_val)
        raise


def _start_pipe_reader(
    pipe_handle: int,
    reader: asyncio.StreamReader,
    loop: asyncio.AbstractEventLoop,
) -> threading.Thread:
    def _pump() -> None:
        buf = ctypes.create_string_buffer(16384)
        bytes_read = DWORD(0)
        try:
            while True:
                ok = _kernel32.ReadFile(
                    HANDLE(pipe_handle),
                    buf,
                    16384,
                    ctypes.byref(bytes_read),
                    None,
                )
                count = int(bytes_read.value)
                if not ok or count == 0:
                    break
                data = buf.raw[:count]
                with contextlib.suppress(RuntimeError):
                    if not loop.is_closed():
                        loop.call_soon_threadsafe(reader.feed_data, data)
        finally:
            close_handle(pipe_handle)
            with contextlib.suppress(RuntimeError):
                if not loop.is_closed():
                    loop.call_soon_threadsafe(reader.feed_eof)

    thread = threading.Thread(target=_pump, name="rook-win32-pipe-reader", daemon=True)
    thread.start()
    return thread


def _encode_environment_block(env: Mapping[str, str]) -> ctypes.Array:
    entries: list[str] = []
    for key, value in sorted(env.items(), key=lambda item: item[0].upper()):
        if not key or "=" in key or "\0" in key or "\0" in value:
            raise ValueError(f"invalid environment entry: {key!r}")
        entries.append(f"{key}={value}\0")
    block = "".join(entries) + "\0"
    return ctypes.create_unicode_buffer(block)


def spawn_job_scoped_process(
    argv: Sequence[str],
    *,
    cwd: Path | str,
    env: Mapping[str, str],
    capture_stdio: bool = True,
    job_handle: int | None = None,
    loop: asyncio.AbstractEventLoop | None = None,
    pre_create_hook: object = None,
    post_create_hook: object = None,
) -> JobScopedProcess:
    """Spawn a Windows child atomically inside a Job Object with scoped handle inheritance."""
    if os.name != "nt":
        raise NotImplementedError("spawn_job_scoped_process is Windows-only")
    if not argv or not argv[0]:
        raise ValueError("argv must be non-empty")

    active_loop = (loop or asyncio.get_running_loop()) if capture_stdio else None
    owns_job = job_handle is None
    active_job = create_kill_on_close_job() if job_handle is None else int(job_handle)

    stdin_r = stdin_w = stdout_r = stdout_w = stderr_r = stderr_w = None
    attr_buf = None
    initialized_attr = False
    h_process = h_thread = None

    try:
        if capture_stdio:
            stdin_r, stdin_w = _create_inheritable_pipe(child_reads=True)
            stdout_r, stdout_w = _create_inheritable_pipe(child_reads=False)
            stderr_r, stderr_w = _create_inheritable_pipe(child_reads=False)

        if callable(pre_create_hook):
            pre_create_hook()

        attr_count = 2 if capture_stdio else 1
        attr_size = SIZE_T(0)
        _kernel32.InitializeProcThreadAttributeList(None, attr_count, 0, ctypes.byref(attr_size))
        if ctypes.get_last_error() != _ERROR_INSUFFICIENT_BUFFER and attr_size.value == 0:
            raise ctypes.WinError(ctypes.get_last_error())
        attr_buf = ctypes.create_string_buffer(attr_size.value)
        if not _kernel32.InitializeProcThreadAttributeList(attr_buf, attr_count, 0, ctypes.byref(attr_size)):
            raise ctypes.WinError(ctypes.get_last_error())
        initialized_attr = True

        job_array = (HANDLE * 1)(HANDLE(active_job))
        if not _kernel32.UpdateProcThreadAttribute(
            attr_buf,
            0,
            _PROC_THREAD_ATTRIBUTE_JOB_LIST,
            job_array,
            ctypes.sizeof(job_array),
            None,
            None,
        ):
            raise ctypes.WinError(ctypes.get_last_error())

        handle_array = None
        if capture_stdio:
            handle_array = (HANDLE * 3)(HANDLE(stdin_r), HANDLE(stdout_w), HANDLE(stderr_w))
            if not _kernel32.UpdateProcThreadAttribute(
                attr_buf,
                0,
                _PROC_THREAD_ATTRIBUTE_HANDLE_LIST,
                handle_array,
                ctypes.sizeof(handle_array),
                None,
                None,
            ):
                raise ctypes.WinError(ctypes.get_last_error())

        si_ex = STARTUPINFOEXW()
        si_ex.StartupInfo.cb = ctypes.sizeof(STARTUPINFOEXW)
        si_ex.lpAttributeList = ctypes.cast(attr_buf, LPVOID)
        if capture_stdio:
            si_ex.StartupInfo.dwFlags = _STARTF_USESTDHANDLES
            si_ex.StartupInfo.hStdInput = HANDLE(stdin_r)
            si_ex.StartupInfo.hStdOutput = HANDLE(stdout_w)
            si_ex.StartupInfo.hStdError = HANDLE(stderr_w)

        cmdline = subprocess.list2cmdline([str(part) for part in argv])
        cmdline_buf = ctypes.create_unicode_buffer(cmdline)
        env_buf = _encode_environment_block(env)
        cwd_str = str(cwd)
        pi = PROCESS_INFORMATION()

        ok = _kernel32.CreateProcessW(
            None,
            cmdline_buf,
            None,
            None,
            bool(capture_stdio),
            _EXTENDED_STARTUPINFO_PRESENT | _CREATE_NO_WINDOW | _CREATE_UNICODE_ENVIRONMENT,
            env_buf,
            cwd_str,
            ctypes.byref(si_ex),
            ctypes.byref(pi),
        )
        # Keep ctypes buffers referenced through CreateProcessW return.
        _ = (job_array, handle_array)
        if not ok:
            raise ctypes.WinError(ctypes.get_last_error())

        h_process = int(pi.hProcess)
        h_thread = int(pi.hThread)
        pid = int(pi.dwProcessId)
        close_handle(h_thread)
        h_thread = None

        creation_ft = get_process_creation_time_filetime(h_process)
        if callable(post_create_hook):
            post_create_hook()
        # Parent copies of child pipe ends MUST close immediately so EOF works.
        close_handle(stdin_r); stdin_r = None
        close_handle(stdout_w); stdout_w = None
        close_handle(stderr_w); stderr_w = None

        stdin_writer = None
        stdout_reader = None
        stderr_reader = None
        threads: list[threading.Thread] = []
        if capture_stdio:
            assert active_loop is not None
            stdin_writer = PipeWriter(stdin_w, loop=active_loop); stdin_w = None
            stdout_reader = asyncio.StreamReader(loop=active_loop)
            stderr_reader = asyncio.StreamReader(loop=active_loop)
            threads.append(_start_pipe_reader(stdout_r, stdout_reader, active_loop)); stdout_r = None
            threads.append(_start_pipe_reader(stderr_r, stderr_reader, active_loop)); stderr_r = None

        return JobScopedProcess(
            pid=pid,
            process_handle=h_process,
            creation_time_filetime=creation_ft,
            job_handle=active_job,
            owns_job=owns_job,
            stdin=stdin_writer,
            stdout=stdout_reader,
            stderr=stderr_reader,
            reader_threads=threads,
        )
    except Exception:
        close_handle(h_thread)
        close_handle(h_process)
        if owns_job:
            close_handle(active_job)
        raise
    finally:
        if initialized_attr and attr_buf is not None:
            _kernel32.DeleteProcThreadAttributeList(attr_buf)
        for leftover in (stdin_r, stdin_w, stdout_r, stdout_w, stderr_r, stderr_w):
            close_handle(leftover)


_PENDING_SPAWN_TASKS: set[asyncio.Task[object]] = set()


async def drain_pending_job_spawns() -> None:
    """Await completion and disposal of any in-flight native spawn threads on the current loop."""
    current_loop = asyncio.get_running_loop()
    while True:
        pending = tuple(
            task
            for task in tuple(_PENDING_SPAWN_TASKS)
            if not task.done() and task.get_loop() is current_loop
        )
        if not pending:
            break
        await asyncio.gather(*pending, return_exceptions=True)


async def spawn_job_scoped_process_async(
    argv: Sequence[str],
    *,
    cwd: str | Path,
    env: Mapping[str, str],
    job_handle: int | None = None,
    capture_stdio: bool = True,
    loop: asyncio.AbstractEventLoop | None = None,
    pre_create_hook: object = None,
    post_create_hook: object = None,
) -> JobScopedProcess:
    """Cancellation-safe async wrapper around `spawn_job_scoped_process`."""
    active_loop = loop or asyncio.get_running_loop()
    state_lock = threading.Lock()
    state: dict[str, object] = {"cancelled": False, "proc": None}

    def _run_owned() -> JobScopedProcess:
        proc = spawn_job_scoped_process(
            argv,
            cwd=cwd,
            env=env,
            job_handle=job_handle,
            capture_stdio=capture_stdio,
            loop=active_loop,
            pre_create_hook=pre_create_hook,
            post_create_hook=post_create_hook,
        )
        discard = False
        with state_lock:
            if state["cancelled"]:
                discard = True
            else:
                state["proc"] = proc
        if discard:
            with contextlib.suppress(Exception):
                proc.terminate()
            with contextlib.suppress(Exception):
                proc.close()
            raise asyncio.CancelledError()
        return proc

    task = asyncio.create_task(asyncio.to_thread(_run_owned))
    _PENDING_SPAWN_TASKS.add(task)
    task.add_done_callback(_PENDING_SPAWN_TASKS.discard)
    try:
        return await asyncio.shield(task)
    except BaseException:
        stale_proc: JobScopedProcess | None = None
        with state_lock:
            state["cancelled"] = True
            maybe_proc = state.get("proc")
            if isinstance(maybe_proc, JobScopedProcess):
                stale_proc = maybe_proc
                state["proc"] = None
        if stale_proc is not None:
            with contextlib.suppress(Exception):
                stale_proc.terminate()
            with contextlib.suppress(Exception):
                stale_proc.close()
        raise
