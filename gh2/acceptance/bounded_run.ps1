# Runs one program as a child inside a Windows job object with a hard memory ceiling, ends it at a time limit, and
# cuts its standard output at a byte limit. Prints one JSON object:
#   {"exit_code": n|null, "ended_by": "exit"|"memory"|"time"|"output"|"not_started", "peak_bytes": n, "seconds": n, "output_bytes": n}
#
#   pwsh -NoProfile -File bounded_run.ps1 -MemoryBytes <n> -Seconds <n> -OutputBytes <n> [-OutFile <path>] [-ErrFile <path>] -CommandFile <json>
#
# <json> is a file holding a JSON array: the program, then its arguments, each as one string. (The command is given in
# a file because PowerShell would otherwise bind a child's own `-x` arguments as parameters of this script.)
#
# The child is created suspended, put in the job, and only then resumed, so nothing it does escapes the ceiling.
# The ceiling is on the job's committed memory; when it is reached the job is ended. Nothing is sent to any window.
param(
    [Parameter(Mandatory)][long]$MemoryBytes,
    [Parameter(Mandatory)][double]$Seconds,
    [Parameter(Mandatory)][long]$OutputBytes,
    [string]$OutFile = '',
    [string]$ErrFile = '',
    [string]$CommandFile = '',
    # Batch mode: -BatchFile <json> is an array of {"id", "command": [program, arguments...], "out_file", "err_file"};
    # every command runs in its OWN job with the same limits, one after another, and -ResultFile receives one JSON line
    # per command: the result above plus its "id". This script is started once instead of once per command.
    [string]$BatchFile = '',
    [string]$ResultFile = ''
)
$ErrorActionPreference = 'Stop'
if (-not $CommandFile -and -not $BatchFile) { throw 'give -CommandFile or -BatchFile' }
if ($BatchFile -and -not $ResultFile) { throw '-BatchFile needs -ResultFile' }
[string[]]$Command = @()
if ($CommandFile) {
    $Command = @(Get-Content -LiteralPath $CommandFile -Raw | ConvertFrom-Json)
    if ($Command.Count -lt 1) { throw 'the command file holds no program' }
}
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public static class BoundedRun
{
    [StructLayout(LayoutKind.Sequential)] struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit; public uint LimitFlags; public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit; public UIntPtr Affinity; public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] struct IO_COUNTERS { public ulong a, b, c, d, e, f; }
    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation; public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [StructLayout(LayoutKind.Sequential)] struct JOBOBJECT_ASSOCIATE_COMPLETION_PORT { public IntPtr CompletionKey, CompletionPort; }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr a, string name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int cls, IntPtr info, int len);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr job, int cls, IntPtr info, int len, IntPtr ret);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateJobObject(IntPtr job, uint code);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateIoCompletionPort(IntPtr file, IntPtr existing, IntPtr key, int threads);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetQueuedCompletionStatus(IntPtr port, out uint bytes, out IntPtr key, out IntPtr overlapped, int ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CreatePipe(out IntPtr read, out IntPtr write, ref SECURITY_ATTRIBUTES sa, int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetHandleInformation(IntPtr h, int mask, int flags);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcess(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string dir, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint ResumeThread(IntPtr thread);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", SetLastError = true)] static extern uint WaitForSingleObject(IntPtr h, int ms);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetExitCodeProcess(IntPtr h, out uint code);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFile(string name, uint access, uint share, ref SECURITY_ATTRIBUTES sa, uint disposition, uint flags, IntPtr template);

    static string Quote(string a)
    {
        if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) return a;
        var sb = new StringBuilder("\"");
        int slashes = 0;
        foreach (char c in a)
        {
            if (c == '\\') { slashes++; continue; }
            if (c == '"') { sb.Append('\\', slashes * 2 + 1).Append('"'); slashes = 0; continue; }
            sb.Append('\\', slashes).Append(c); slashes = 0;
        }
        return sb.Append('\\', slashes * 2).Append('"').ToString();
    }

    public static string Run(string[] command, long memoryBytes, double seconds, long outputBytes, string outFile, string errFile)
    {
        string endedBy = "exit"; long outCount = 0; int? exitCode = null; long peak = 0;
        var watch = Stopwatch.StartNew();
        IntPtr job = IntPtr.Zero, port = IntPtr.Zero, outRead = IntPtr.Zero, outWrite = IntPtr.Zero, errWrite = IntPtr.Zero, nulIn = IntPtr.Zero;
        var pi = new PROCESS_INFORMATION();
        var kept = new MemoryStream();
        try
        {
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero) throw new Win32Exception();
            var ext = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
            ext.BasicLimitInformation.LimitFlags = 0x200 /* JOB_MEMORY */ | 0x2000 /* KILL_ON_JOB_CLOSE */ | 0x400 /* DIE_ON_UNHANDLED_EXCEPTION */;
            ext.JobMemoryLimit = (UIntPtr)(ulong)memoryBytes;
            int len = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
            IntPtr mem = Marshal.AllocHGlobal(len);
            try { Marshal.StructureToPtr(ext, mem, false); if (!SetInformationJobObject(job, 9, mem, len)) throw new Win32Exception(); } finally { Marshal.FreeHGlobal(mem); }
            port = CreateIoCompletionPort(new IntPtr(-1), IntPtr.Zero, IntPtr.Zero, 1);
            if (port == IntPtr.Zero) throw new Win32Exception();
            var assoc = new JOBOBJECT_ASSOCIATE_COMPLETION_PORT { CompletionKey = new IntPtr(1), CompletionPort = port };
            int alen = Marshal.SizeOf<JOBOBJECT_ASSOCIATE_COMPLETION_PORT>();
            IntPtr amem = Marshal.AllocHGlobal(alen);
            try { Marshal.StructureToPtr(assoc, amem, false); if (!SetInformationJobObject(job, 7, amem, alen)) throw new Win32Exception(); } finally { Marshal.FreeHGlobal(amem); }

            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
            if (!CreatePipe(out outRead, out outWrite, ref sa, 1 << 16)) throw new Win32Exception();
            SetHandleInformation(outRead, 1, 0);
            errWrite = CreateFile(string.IsNullOrEmpty(errFile) ? "NUL" : errFile, 0x40000000, 3, ref sa, string.IsNullOrEmpty(errFile) ? 3u : 2u, 0x80, IntPtr.Zero);
            nulIn = CreateFile("NUL", 0x80000000, 3, ref sa, 3, 0x80, IntPtr.Zero);
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>(), dwFlags = 0x100 /* USESTDHANDLES */, hStdInput = nulIn, hStdOutput = outWrite, hStdError = errWrite };
            var cmd = new StringBuilder();
            foreach (string a in command) { if (cmd.Length > 0) cmd.Append(' '); cmd.Append(Quote(a)); }
            bool started = CreateProcess(null, cmd, IntPtr.Zero, IntPtr.Zero, true, 0x4 /* SUSPENDED */ | 0x08000000 /* NO_WINDOW */, IntPtr.Zero, null, ref si, out pi);
            if (!started) return "{\"exit_code\":null,\"ended_by\":\"not_started\",\"peak_bytes\":0,\"seconds\":0,\"output_bytes\":0}";
            CloseHandle(outWrite); outWrite = IntPtr.Zero;
            if (!AssignProcessToJobObject(job, pi.hProcess)) { int e = Marshal.GetLastWin32Error(); TerminateJobObject(job, 1); throw new Win32Exception(e); }
            watch.Restart();
            ResumeThread(pi.hThread);

            string why = null;
            var done = new ManualResetEventSlim(false);
            var reader = new Thread(() =>
            {
                try
                {
                    using (var fs = new FileStream(new SafeFileHandle(outRead, false), FileAccess.Read, 1 << 16, false))
                    {
                        var buf = new byte[1 << 16];
                        int n;
                        while ((n = fs.Read(buf, 0, buf.Length)) > 0)
                        {
                            long room = outputBytes - kept.Length;
                            if (room > 0) kept.Write(buf, 0, (int)Math.Min(room, n));
                            Interlocked.Add(ref outCount, n);
                            if (Interlocked.Read(ref outCount) > outputBytes) { Interlocked.CompareExchange(ref why, "output", null); TerminateJobObject(job, 1); }
                        }
                    }
                }
                catch (IOException) { }
                finally { done.Set(); }
            }) { IsBackground = true };
            reader.Start();

            while (true)
            {
                uint msg; IntPtr key, ov;
                if (GetQueuedCompletionStatus(port, out msg, out key, out ov, 20))
                {
                    if (msg == 10 /* JOB_MEMORY_LIMIT */ || msg == 9 /* PROCESS_MEMORY_LIMIT */) { Interlocked.CompareExchange(ref why, "memory", null); TerminateJobObject(job, 1); }
                }
                if (watch.Elapsed.TotalSeconds >= seconds && Volatile.Read(ref why) == null) { Interlocked.CompareExchange(ref why, "time", null); TerminateJobObject(job, 1); }
                if (WaitForSingleObject(pi.hProcess, 0) == 0) break;
            }
            watch.Stop();
            done.Wait(5000);
            // a memory-limit message can arrive just after the process is gone
            for (int i = 0; i < 5 && Volatile.Read(ref why) == null; i++)
            {
                uint msg; IntPtr key, ov;
                if (!GetQueuedCompletionStatus(port, out msg, out key, out ov, 20)) break;
                if (msg == 10 || msg == 9) Interlocked.CompareExchange(ref why, "memory", null);
            }
            uint code; GetExitCodeProcess(pi.hProcess, out code);
            if (why != null) endedBy = why; else exitCode = unchecked((int)code);

            IntPtr q = Marshal.AllocHGlobal(len);
            try { if (QueryInformationJobObject(job, 9, q, len, IntPtr.Zero)) peak = (long)(ulong)Marshal.PtrToStructure<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>(q).PeakJobMemoryUsed; } finally { Marshal.FreeHGlobal(q); }
            if (!string.IsNullOrEmpty(outFile)) File.WriteAllBytes(outFile, kept.ToArray());
        }
        finally
        {
            foreach (IntPtr h in new[] { pi.hThread, pi.hProcess, outWrite, outRead, errWrite, nulIn, port, job }) if (h != IntPtr.Zero && h != new IntPtr(-1)) CloseHandle(h);
        }
        return "{\"exit_code\":" + (exitCode.HasValue ? exitCode.Value.ToString() : "null") + ",\"ended_by\":\"" + endedBy + "\",\"peak_bytes\":" + peak +
               ",\"seconds\":" + watch.Elapsed.TotalSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + ",\"output_bytes\":" + Interlocked.Read(ref outCount) + "}";
    }
}
'@
if ($BatchFile) {
    $items = @(Get-Content -LiteralPath $BatchFile -Raw | ConvertFrom-Json)
    $writer = [IO.StreamWriter]::new($ResultFile, $false, [Text.UTF8Encoding]::new($false))
    try {
        foreach ($it in $items) {
            [string[]]$cmd = @($it.command)
            $json = [BoundedRun]::Run($cmd, $MemoryBytes, $Seconds, $OutputBytes, [string]$it.out_file, [string]$it.err_file)
            $writer.WriteLine('{"id":' + (ConvertTo-Json ([string]$it.id) -Compress) + ',' + $json.Substring(1))
            $writer.Flush()
        }
    }
    finally { $writer.Dispose() }
    "ran $($items.Count) commands"
}
else {
    [BoundedRun]::Run($Command, $MemoryBytes, $Seconds, $OutputBytes, $OutFile, $ErrFile)
}
