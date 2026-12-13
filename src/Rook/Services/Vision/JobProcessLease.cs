using System;
using System.IO;
using System.Threading;

namespace Rook.Services.Vision;

// Hold an exclusive handle for the lifetime of one media job. A crashed
// process loses the handle, so a later session can reconcile its history.
internal sealed class JobProcessLease : IDisposable
{
    private readonly FileStream _stream;
    private readonly string _path;
    private int _disposed;

    private JobProcessLease(FileStream stream, string path)
    {
        _stream = stream;
        _path = path;
    }

    public static JobProcessLease? TryAcquire(string locksDir, Guid jobId)
    {
        try
        {
            Directory.CreateDirectory(locksDir);
            var path = Path.Combine(locksDir, $"{jobId:D}.lock");
            var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return new JobProcessLease(stream, path);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool IsLeaseHeld(string locksDir, Guid jobId)
    {
        var path = Path.Combine(locksDir, $"{jobId:D}.lock");
        if (!File.Exists(path)) return false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stream.Dispose(); } catch { }
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
    }
}
