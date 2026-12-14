using System;
using System.IO;
using System.Text;
using System.Threading;

namespace Rook.Services;

internal static class JobLedgerWriter
{
    internal static FileStream AcquireCrossProcessLock(string ledgerPath, CancellationToken ct)
    {
        var lockPath = ledgerPath + ".lock";
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        var delayMs = 2;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(delayMs);
                delayMs = Math.Min(50, delayMs * 2);
            }
        }
    }

    // Call under the ledger's existing write lock. A crash can leave the last
    // record without a newline. Keep its bytes intact and isolate the next one.
    internal static void Append(string path, string line, FileShare share, bool flushToDisk)
    {
        using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, share);
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            if (stream.ReadByte() != '\n')
                stream.WriteByte((byte)'\n');
        }

        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.WriteLine(line);
        writer.Flush();
        if (flushToDisk) stream.Flush(flushToDisk: true);
    }
}
