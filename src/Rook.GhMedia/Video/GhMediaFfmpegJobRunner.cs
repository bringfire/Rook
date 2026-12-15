using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Rook.GhMedia.Video
{
    internal sealed record FfmpegJobRequest(
        string ExecutablePath,
        IReadOnlyList<string> Arguments,
        string? WorkingDirectory,
        TimeSpan Timeout);

    internal sealed record FfmpegJobResult(
        bool EnforcementEstablished,
        int? ExitCode,
        string Stdout,
        string Stderr,
        bool TimedOut,
        bool MemoryLimitExceeded,
        long PeakJobChargeBytes,
        string? FailureDetail);

    /// <summary>
    /// Executes FFmpeg strictly inside a 512 MiB Windows Job Object (kill-on-close + verified
    /// commit limit), holding a 2-worker SemaphoreSlim permit until the child process is
    /// completely terminated and reaped and stdout/stderr (64 KiB each) have drained.
    /// </summary>
    internal static class GhMediaFfmpegJobRunner
    {
        public const long MaxJobCommitBytes = 512L * 1024L * 1024L;
        public const int MaxCapturedStreamBytes = 65_536;
        private static readonly SemaphoreSlim WorkerPool = new(2, 2);
        private static int _testInvocationCount;

        internal static Func<string>? TestPreviewsRootOverride { get; set; }

        internal static int TestFfmpegInvocationCount => Volatile.Read(ref _testInvocationCount);
        internal static void ResetTestFfmpegInvocationCount() => Interlocked.Exchange(ref _testInvocationCount, 0);

        public static string GetPreviewsRootDir()
        {
            if (TestPreviewsRootOverride != null)
                return Path.GetFullPath(TestPreviewsRootOverride());

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Path.GetTempPath();
            return Path.Combine(localAppData, "Rook", "gh-media-previews");
        }

        public static string CreateAttemptTempDir()
        {
            var tmpRoot = Path.Combine(GetPreviewsRootDir(), "tmp");
            FfmpegVideoService.EnsureSafeCacheDirectory(tmpRoot);
            var attemptDir = FfmpegVideoService.ResolveSafeChildPath(tmpRoot, "attempt_" + Guid.NewGuid().ToString("N"));
            FfmpegVideoService.EnsureSafeCacheDirectory(attemptDir);
            return attemptDir;
        }

        public static async Task<FfmpegJobResult> RunAsync(FfmpegJobRequest request, CancellationToken ct)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            ct.ThrowIfCancellationRequested();

            await WorkerPool.WaitAsync(ct).ConfigureAwait(false);
            int permitHandedOff = 0;
            try
            {
                return await Task.Run(
                    () => RunOwnedAsync(request, ct, () => Interlocked.Exchange(ref permitHandedOff, 1)),
                    CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                if (Volatile.Read(ref permitHandedOff) == 0)
                    WorkerPool.Release();
            }
        }

        private static async Task<FfmpegJobResult> RunOwnedAsync(FfmpegJobRequest request, CancellationToken ct, Action onPermitHandedOff)
        {
            ct.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _testInvocationCount);
            if (!Environment.Is64BitProcess)
                throw new PlatformNotSupportedException("Rook FFmpeg job containment requires a 64-bit host.");

            if (string.IsNullOrWhiteSpace(request.ExecutablePath) || !File.Exists(request.ExecutablePath))
                throw new FileNotFoundException("FFmpeg executable was not found.", request.ExecutablePath);

            var workingDir = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? Path.GetDirectoryName(request.ExecutablePath)!
                : Path.GetFullPath(request.WorkingDirectory!);
            Directory.CreateDirectory(workingDir);

            bool enforced = false;
            bool timedOut = false;
            int? exitCode = null;
            long peakBytes = 0;
            int monitorStop = 0;
            int memoryExceeded = 0;
            int monitorFailed = 0;
            string stdoutText = string.Empty;
            string stderrText = string.Empty;

            JobNativeHandle? job = null;
            JobNativeHandle? completion = null;
            SuspendedChild? child = null;
            Task<string>? stdoutTask = null;
            Task<string>? stderrTask = null;
            Task? monitorTask = null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (request.Timeout > TimeSpan.Zero)
                timeoutCts.CancelAfter(request.Timeout);

            int timedOutFlag = 0;
            CancellationTokenRegistration cancelReg = default;

            try
            {
                job = JobNative.CreateJob();
                completion = JobNative.CreateCompletionPort();
                JobNative.ConfigureMemoryLimit(job, completion, (ulong)MaxJobCommitBytes);

                var ownedJob = job;
                var port = completion;
                monitorTask = Task.Run(() =>
                {
                    while (Volatile.Read(ref monitorStop) == 0)
                    {
                        bool got = JobNative.GetQueuedCompletionStatus(port, out var msg, out _, out _, 50);
                        if (!got)
                        {
                            int err = Marshal.GetLastWin32Error();
                            if (err == 258 || Volatile.Read(ref monitorStop) != 0) continue;
                            Interlocked.Exchange(ref monitorFailed, 1);
                            JobNative.TerminateJob(ownedJob);
                            return;
                        }

                        // JOB_OBJECT_MSG_JOB_MEMORY_LIMIT (10) / PROCESS_MEMORY_LIMIT (9) / NOTIFICATION_LIMIT (11)
                        if (msg is 9 or 10 or 11)
                        {
                            Interlocked.Exchange(ref memoryExceeded, 1);
                            JobNative.TerminateJob(ownedJob);
                            return;
                        }
                    }
                });

                child = JobNative.CreateSuspended(request.ExecutablePath, request.Arguments, workingDir);
                JobNative.AssignProcess(job, child.Process);
                enforced = true;

                cancelReg = timeoutCts.Token.Register(() =>
                {
                    if (!ct.IsCancellationRequested)
                        Interlocked.Exchange(ref timedOutFlag, 1);
                    JobNative.TerminateJob(ownedJob);
                });
                if (timeoutCts.IsCancellationRequested)
                {
                    timedOut = !ct.IsCancellationRequested;
                    JobNative.TerminateJob(ownedJob);
                    ct.ThrowIfCancellationRequested();
                    return new FfmpegJobResult(enforced, null, string.Empty, string.Empty, TimedOut: true, false, 0, "ffmpeg_timeout");
                }

                stdoutTask = DrainAsync(child.Stdout, MaxCapturedStreamBytes);
                stderrTask = DrainAsync(child.Stderr, MaxCapturedStreamBytes);
                JobNative.ResumeMainThread(child.Thread);

                while (true)
                {
                    uint waitResult = JobNative.WaitForSingleObject(child.Process, 50);
                    if (waitResult == 0)
                        break;
                    if (waitResult != 258)
                        throw new Win32Exception(Marshal.GetLastWin32Error());

                    if (timeoutCts.IsCancellationRequested)
                    {
                        if (!ct.IsCancellationRequested)
                            Interlocked.Exchange(ref timedOutFlag, 1);
                        JobNative.TerminateJob(ownedJob);
                        JobNative.WaitForProcessExitConfirmed(child.Process);
                        break;
                    }
                }

                timedOut = Volatile.Read(ref timedOutFlag) != 0
                    || (timeoutCts.IsCancellationRequested && !ct.IsCancellationRequested);

                if (JobNative.GetExitCodeProcess(child.Process, out var rawCode))
                    exitCode = unchecked((int)rawCode);

                try { peakBytes = JobNative.QueryPeakCommit(job); }
                catch { }

                JobNative.TerminateJob(job);
                stdoutText = await stdoutTask.ConfigureAwait(false);
                stderrText = await stderrTask.ConfigureAwait(false);

                ct.ThrowIfCancellationRequested();

                bool oom = Volatile.Read(ref memoryExceeded) != 0
                    || stderrText.IndexOf("Cannot allocate memory", StringComparison.OrdinalIgnoreCase) >= 0
                    || stderrText.IndexOf("Out of memory", StringComparison.OrdinalIgnoreCase) >= 0;

                string? detail = oom
                    ? "memory_limit_exceeded"
                    : timedOut
                        ? "ffmpeg_timeout"
                        : Volatile.Read(ref monitorFailed) != 0
                            ? "enforcement_unavailable"
                            : exitCode == 0
                                ? null
                                : $"exit_{exitCode}";

                return new FfmpegJobResult(enforced, exitCode, stdoutText, stderrText, timedOut, oom, peakBytes, detail);
            }
            catch (OperationCanceledException)
            {
                if (job != null) JobNative.TerminateJob(job);
                if (child != null) JobNative.WaitForProcessExitConfirmed(child.Process);
                throw;
            }
            catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                if (job != null) JobNative.TerminateJob(job);
                if (child != null) JobNative.WaitForProcessExitConfirmed(child.Process);
                return new FfmpegJobResult(enforced, exitCode, stdoutText, stderrText, timedOut, Volatile.Read(ref memoryExceeded) != 0, peakBytes, enforced ? ex.Message : "enforcement_unavailable");
            }
            finally
            {
                cancelReg.Dispose();
                if (job != null) JobNative.TerminateJob(job);
                if (child != null)
                {
                    var processHandle = child.DetachProcessForReap();
                    child.Dispose();
                    if (processHandle != null && !processHandle.IsClosed && !processHandle.IsInvalid)
                    {
                        bool exited = JobNative.WaitForProcessExitConfirmed(processHandle);
                        if (!exited)
                        {
                            onPermitHandedOff();
                            _ = Task.Run(() =>
                            {
                                try { JobNative.WaitForSingleObject(processHandle, uint.MaxValue); }
                                finally
                                {
                                    processHandle.Dispose();
                                    WorkerPool.Release();
                                }
                            });
                        }
                        else
                        {
                            processHandle.Dispose();
                        }
                    }
                    else
                    {
                        processHandle?.Dispose();
                    }
                }

                Interlocked.Exchange(ref monitorStop, 1);
                if (monitorTask != null)
                {
                    try { await monitorTask.ConfigureAwait(false); } catch { }
                }
                if (stdoutTask != null)
                {
                    try { await stdoutTask.ConfigureAwait(false); } catch { }
                }
                if (stderrTask != null)
                {
                    try { await stderrTask.ConfigureAwait(false); } catch { }
                }
                completion?.Dispose();
                job?.Dispose();
            }
        }

        private static async Task<string> DrainAsync(Stream stream, int maxBytes)
        {
            var retained = new byte[maxBytes];
            var scratch = new byte[4096];
            int used = 0;
            try
            {
                while (true)
                {
                    int n = await stream.ReadAsync(scratch, 0, scratch.Length).ConfigureAwait(false);
                    if (n == 0) break;
                    int copyLen = Math.Min(n, retained.Length - used);
                    if (copyLen > 0)
                    {
                        Buffer.BlockCopy(scratch, 0, retained, used, copyLen);
                        used += copyLen;
                    }
                }
            }
            catch (ObjectDisposedException) { }
            catch (IOException) { }
            return Encoding.UTF8.GetString(retained, 0, used);
        }

        private sealed class JobNativeHandle : SafeHandleZeroOrMinusOneIsInvalid
        {
            public JobNativeHandle(IntPtr handle) : base(true) { SetHandle(handle); }
            protected override bool ReleaseHandle() => JobNative.CloseHandle(handle);
        }

        private sealed class SuspendedChild : IDisposable
        {
            private JobNativeHandle? _process;
            public JobNativeHandle Process => _process!;
            public JobNativeHandle Thread { get; }
            public Stream Stdout { get; }
            public Stream Stderr { get; }

            public SuspendedChild(JobNativeHandle process, JobNativeHandle thread, Stream stdout, Stream stderr)
            {
                _process = process;
                Thread = thread;
                Stdout = stdout;
                Stderr = stderr;
            }

            public JobNativeHandle? DetachProcessForReap() => Interlocked.Exchange(ref _process, null);

            public void Dispose()
            {
                Stdout.Dispose();
                Stderr.Dispose();
                Thread.Dispose();
                Interlocked.Exchange(ref _process, null)?.Dispose();
            }
        }

        private static class JobNative
        {
            public static JobNativeHandle CreateJob()
            {
                var handle = new JobNativeHandle(CreateJobObjectW(IntPtr.Zero, null));
                CheckHandle(handle);
                return handle;
            }

            public static JobNativeHandle CreateCompletionPort()
            {
                var handle = new JobNativeHandle(CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, UIntPtr.Zero, 1));
                CheckHandle(handle);
                return handle;
            }

            public static void ConfigureMemoryLimit(JobNativeHandle job, JobNativeHandle completion, ulong commitBytes)
            {
                SetInfo(job, 7, new AssociateCompletion { CompletionKey = new IntPtr(1), CompletionPort = completion.DangerousGetHandle() });
                SetInfo(job, 9, new ExtendedLimits
                {
                    Basic = new BasicLimits { LimitFlags = 0x200 | 0x2000 },
                    JobMemoryLimit = new UIntPtr(commitBytes),
                });
                SetInfo(job, 12, new NotificationLimits
                {
                    LimitFlags = 0x200,
                    JobMemoryLimit = Math.Max(1024UL * 1024UL, commitBytes - 32UL * 1024UL * 1024UL),
                });

                var installed = QueryLimits(job);
                if ((installed.Basic.LimitFlags & 0x2200) != 0x2200 || installed.JobMemoryLimit.ToUInt64() != commitBytes)
                    throw new Win32Exception("Windows Job Object memory limit could not be verified.");
            }

            public static void AssignProcess(JobNativeHandle job, JobNativeHandle process)
                => Check(AssignProcessToJobObject(job, process));

            public static void ResumeMainThread(JobNativeHandle thread)
            {
                if (ResumeThread(thread) == uint.MaxValue)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            public static void TerminateJob(JobNativeHandle job)
            {
                if (!job.IsClosed && !job.IsInvalid)
                    TerminateJobObject(job, 137);
            }

            public static void TerminateProcessHandle(JobNativeHandle process)
            {
                if (!process.IsClosed && !process.IsInvalid)
                    TerminateProcess(process, 137);
            }

            public static bool WaitForProcessExitConfirmed(JobNativeHandle process, int maxAttempts = 3)
            {
                if (process.IsClosed || process.IsInvalid)
                    return true;
                if (WaitForSingleObject(process, 0) == 0)
                    return true;

                for (int i = 0; i < maxAttempts; i++)
                {
                    TerminateProcessHandle(process);
                    if (WaitForSingleObject(process, 5000) == 0)
                        return true;
                }

                return WaitForSingleObject(process, 50) == 0;
            }

            public static bool WaitForRawProcessExitConfirmed(IntPtr rawProcess, int maxAttempts = 3)
            {
                if (rawProcess == IntPtr.Zero)
                    return true;
                if (WaitForSingleObjectRaw(rawProcess, 0) == 0)
                    return true;

                for (int i = 0; i < maxAttempts; i++)
                {
                    TerminateProcessRaw(rawProcess, 137);
                    if (WaitForSingleObjectRaw(rawProcess, 5000) == 0)
                        return true;
                }

                return WaitForSingleObjectRaw(rawProcess, 50) == 0;
            }

            public static long QueryPeakCommit(JobNativeHandle job)
                => checked((long)QueryLimits(job).PeakJobMemoryUsed.ToUInt64());

            public static SuspendedChild CreateSuspended(string exePath, IReadOnlyList<string> args, string workingDir)
            {
                var sec = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), InheritHandle = true };
                var (inRead, inWrite) = CreatePipePair(ref sec);
                using var _inRead = inRead;
                using var _inWrite = inWrite;
                var (outRead, outWrite) = CreatePipePair(ref sec);
                using var _outRead = outRead;
                using var _outWrite = outWrite;
                var (errRead, errWrite) = CreatePipePair(ref sec);
                using var _errRead = errRead;
                using var _errWrite = errWrite;

                Check(SetHandleInformation(outRead, 1, 0));
                Check(SetHandleInformation(errRead, 1, 0));
                Check(SetHandleInformation(inWrite, 1, 0));

                IntPtr attrSize = IntPtr.Zero;
                InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
                if (attrSize == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                var attrList = Marshal.AllocHGlobal(attrSize);
                var handles = Marshal.AllocHGlobal(IntPtr.Size * 3);
                bool initialized = false;
                ProcessInformation proc = default;
                try
                {
                    Check(InitializeProcThreadAttributeList(attrList, 1, 0, ref attrSize));
                    initialized = true;
                    Marshal.WriteIntPtr(handles, 0, inRead.DangerousGetHandle());
                    Marshal.WriteIntPtr(handles, IntPtr.Size, outWrite.DangerousGetHandle());
                    Marshal.WriteIntPtr(handles, IntPtr.Size * 2, errWrite.DangerousGetHandle());
                    Check(UpdateProcThreadAttribute(attrList, 0, new IntPtr(0x20002), handles, new IntPtr(IntPtr.Size * 3), IntPtr.Zero, IntPtr.Zero));

                    var startup = new StartupInfoEx
                    {
                        Startup = new StartupInfo
                        {
                            Size = Marshal.SizeOf<StartupInfoEx>(),
                            Flags = 0x100,
                            StdInput = inRead.DangerousGetHandle(),
                            StdOutput = outWrite.DangerousGetHandle(),
                            StdError = errWrite.DangerousGetHandle(),
                        },
                        Attributes = attrList,
                    };

                    var cmd = new StringBuilder(QuoteArgument(exePath));
                    foreach (var a in args)
                        cmd.Append(' ').Append(QuoteArgument(a));

                    // CREATE_SUSPENDED (0x4) | CREATE_NO_WINDOW (0x08000000) | EXTENDED_STARTUPINFO_PRESENT (0x00080000)
                    Check(CreateProcessW(
                        exePath,
                        cmd,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        inherit: true,
                        flags: 0x4u | 0x08000000u | 0x00080000u,
                        IntPtr.Zero,
                        workingDir,
                        ref startup,
                        out proc));

                    var pHandle = new JobNativeHandle(proc.Process);
                    var tHandle = new JobNativeHandle(proc.Thread);
                    proc = default;
                    FileStream? stdout = null;
                    try
                    {
                        stdout = TakeReadStream(outRead);
                        var stderr = TakeReadStream(errRead);
                        return new SuspendedChild(pHandle, tHandle, stdout, stderr);
                    }
                    catch
                    {
                        stdout?.Dispose();
                        TerminateProcess(pHandle, 137);
                        WaitForProcessExitConfirmed(pHandle);
                        pHandle.Dispose();
                        tHandle.Dispose();
                        throw;
                    }
                }
                finally
                {
                    if (proc.Process != IntPtr.Zero)
                    {
                        TerminateProcessRaw(proc.Process, 137);
                        WaitForRawProcessExitConfirmed(proc.Process);
                        CloseHandle(proc.Process);
                        CloseHandle(proc.Thread);
                    }
                    if (initialized) DeleteProcThreadAttributeList(attrList);
                    Marshal.FreeHGlobal(handles);
                    Marshal.FreeHGlobal(attrList);
                }
            }

            private static FileStream TakeReadStream(JobNativeHandle source)
            {
                var safe = new SafeFileHandle(source.DangerousGetHandle(), true);
                source.SetHandleAsInvalid();
                try { return new FileStream(safe, FileAccess.Read, 4096, false); }
                catch { safe.Dispose(); throw; }
            }

            private static (JobNativeHandle Read, JobNativeHandle Write) CreatePipePair(ref SecurityAttributes sec)
            {
                Check(CreatePipe(out var r, out var w, ref sec, 0));
                return (new(r), new(w));
            }

            private static ExtendedLimits QueryLimits(JobNativeHandle job)
            {
                int size = Marshal.SizeOf<ExtendedLimits>();
                var mem = Marshal.AllocHGlobal(size);
                try
                {
                    Check(QueryInformationJobObject(job, 9, mem, size, IntPtr.Zero));
                    return Marshal.PtrToStructure<ExtendedLimits>(mem);
                }
                finally { Marshal.FreeHGlobal(mem); }
            }

            private static void SetInfo<T>(JobNativeHandle job, int type, T value) where T : struct
            {
                int size = Marshal.SizeOf<T>();
                var mem = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(value, mem, false);
                    Check(SetInformationJobObject(job, type, mem, size));
                }
                finally { Marshal.FreeHGlobal(mem); }
            }

            private static string QuoteArgument(string value)
            {
                if (value.IndexOf('\0') >= 0) throw new ArgumentException("Null byte is invalid in FFmpeg argument.");
                var sb = new StringBuilder("\"");
                int slashes = 0;
                foreach (char c in value)
                {
                    if (c == '\\') { slashes++; continue; }
                    if (c == '"') { sb.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
                    sb.Append('\\', slashes).Append(c);
                    slashes = 0;
                }
                return sb.Append('\\', slashes * 2).Append('"').ToString();
            }

            private static void Check(bool ok)
            {
                if (!ok) throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            private static void CheckHandle(JobNativeHandle handle)
            {
                if (handle.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    handle.Dispose();
                    throw new Win32Exception(err);
                }
            }

            [StructLayout(LayoutKind.Sequential)] private struct SecurityAttributes { public int Length; public IntPtr Descriptor; [MarshalAs(UnmanagedType.Bool)] public bool InheritHandle; }
            [StructLayout(LayoutKind.Sequential)] private struct BasicLimits { public long ProcessTime, JobTime; public uint LimitFlags; public UIntPtr MinWorking, MaxWorking; public uint ActiveProcesses; public UIntPtr Affinity; public uint Priority, Scheduling; }
            [StructLayout(LayoutKind.Sequential)] private struct IoCounters { public ulong ReadOps, WriteOps, OtherOps, ReadBytes, WriteBytes, OtherBytes; }
            [StructLayout(LayoutKind.Sequential)] private struct ExtendedLimits { public BasicLimits Basic; public IoCounters Io; public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed; }
            [StructLayout(LayoutKind.Sequential)] private struct NotificationLimits { public ulong ReadBytes, WriteBytes; public long JobTime; public ulong JobMemoryLimit; public uint Tolerance, Interval, LimitFlags; }
            [StructLayout(LayoutKind.Sequential)] private struct AssociateCompletion { public IntPtr CompletionKey, CompletionPort; }
            [StructLayout(LayoutKind.Sequential)] private struct StartupInfo { public int Size; public IntPtr Reserved, Desktop, Title; public int X, Y, XSize, YSize, XCount, YCount, Fill; public uint Flags; public ushort ShowWindow, ReservedSize; public IntPtr ReservedBytes, StdInput, StdOutput, StdError; }
            [StructLayout(LayoutKind.Sequential)] private struct StartupInfoEx { public StartupInfo Startup; public IntPtr Attributes; }
            [StructLayout(LayoutKind.Sequential)] private struct ProcessInformation { public IntPtr Process, Thread; public uint ProcessId, ThreadId; }

            [DllImport("kernel32", SetLastError = true)] public static extern bool CloseHandle(IntPtr handle);
            [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateJobObjectW(IntPtr security, string? name);
            [DllImport("kernel32", SetLastError = true)] private static extern bool SetInformationJobObject(JobNativeHandle job, int type, IntPtr info, int size);
            [DllImport("kernel32", SetLastError = true)] private static extern bool AssignProcessToJobObject(JobNativeHandle job, JobNativeHandle process);
            [DllImport("kernel32", SetLastError = true)] private static extern bool QueryInformationJobObject(JobNativeHandle job, int type, IntPtr data, int size, IntPtr returned);
            [DllImport("kernel32", SetLastError = true)] private static extern IntPtr CreateIoCompletionPort(IntPtr file, IntPtr port, UIntPtr key, uint concurrency);
            [DllImport("kernel32", SetLastError = true)] public static extern bool GetQueuedCompletionStatus(JobNativeHandle port, out uint code, out UIntPtr key, out IntPtr overlapped, uint milliseconds);
            [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateJobObject(JobNativeHandle job, uint exitCode);
            [DllImport("kernel32", SetLastError = true)] private static extern bool TerminateProcess(JobNativeHandle process, uint code);
            [DllImport("kernel32", EntryPoint = "TerminateProcess", SetLastError = true)] private static extern bool TerminateProcessRaw(IntPtr process, uint code);
            [DllImport("kernel32", SetLastError = true)] private static extern uint ResumeThread(JobNativeHandle thread);
            [DllImport("kernel32", SetLastError = true)] public static extern uint WaitForSingleObject(JobNativeHandle handle, uint milliseconds);
            [DllImport("kernel32", EntryPoint = "WaitForSingleObject", SetLastError = true)] public static extern uint WaitForSingleObjectRaw(IntPtr handle, uint milliseconds);
            [DllImport("kernel32", SetLastError = true)] public static extern bool GetExitCodeProcess(JobNativeHandle process, out uint code);
            [DllImport("kernel32", SetLastError = true)] private static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref SecurityAttributes security, uint size);
            [DllImport("kernel32", SetLastError = true)] private static extern bool SetHandleInformation(JobNativeHandle handle, uint mask, uint flags);
            [DllImport("kernel32", SetLastError = true)] private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
            [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(JobNativeHandle list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
            [DllImport("kernel32", SetLastError = true)] private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previous, IntPtr returned);
            [DllImport("kernel32")] private static extern void DeleteProcThreadAttributeList(IntPtr list);
            [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
            private static extern bool CreateProcessW(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity,
                bool inherit, uint flags, IntPtr environment, string directory, ref StartupInfoEx startup, out ProcessInformation information);
        }
    }
}
