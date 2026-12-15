using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Imaging;

namespace Rook.GhMedia.Video
{
    /// <summary>
    /// Strict local-video path validation mirroring <c>VideoMediaImporter</c> and <c>LocalImagePathValidator</c>:
    /// requires a fully-qualified local drive path, rejects UNC/device/network/reparse-point paths,
    /// enforces allowed video extensions (.mp4, .mov, .webm), and bounds file size to 2 GiB.
    /// </summary>
    public static class LocalVideoPathValidator
    {
        public const long MaxVideoBytes = 2L * 1024L * 1024L * 1024L;

        public static readonly IReadOnlySet<string> AllowedExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mov", ".webm" };

        public static string ValidateLocalVideoPath(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                throw new ArgumentException("Video path cannot be empty.", nameof(rawPath));

            var trimmed = rawPath!.Trim().Trim('"');
            if (!LocalImagePathValidator.IsFullyQualifiedLocalDrivePath(trimmed))
                throw new ArgumentException($"Video path '{trimmed}' must be a local drive path (e.g. C:\\path\\clip.mp4); relative, UNC, and device paths are rejected.", nameof(rawPath));

            var fullPath = Path.GetFullPath(trimmed);
            var root = Path.GetPathRoot(fullPath)
                ?? throw new ArgumentException("Video path is missing a drive root.", nameof(rawPath));

            try
            {
                var drive = new DriveInfo(root);
                if (drive.DriveType == DriveType.Network)
                    throw new ArgumentException($"Network drive paths are not permitted ('{fullPath}').", nameof(rawPath));
            }
            catch (ArgumentException)
            {
                throw;
            }
            catch
            {
                throw new ArgumentException($"Unable to verify drive type for '{fullPath}'.", nameof(rawPath));
            }

            RejectReparsePoints(fullPath, root);

            if (Directory.Exists(fullPath))
                throw new ArgumentException($"Video path '{fullPath}' is a directory, not a file.", nameof(rawPath));

            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Video file not found: '{fullPath}'.", fullPath);

            var ext = Path.GetExtension(fullPath);
            if (!AllowedExtensions.Contains(ext))
                throw new ArgumentException($"Unsupported video extension '{ext}'. Allowed: .mp4, .mov, .webm.", nameof(rawPath));

            var info = new FileInfo(fullPath);
            if (info.Length <= 0)
                throw new ArgumentException($"Video file '{fullPath}' is empty (0 bytes).", nameof(rawPath));

            if (info.Length > MaxVideoBytes)
                throw new ArgumentException($"Video file '{fullPath}' exceeds the 2 GiB limit ({info.Length} bytes).", nameof(rawPath));

            return fullPath;
        }

        public static async Task<string> ComputeStreamingSha256HexAsync(Stream openReadStream, CancellationToken ct)
        {
            if (openReadStream == null)
                throw new ArgumentNullException(nameof(openReadStream));

            if (openReadStream.CanSeek)
                openReadStream.Position = 0;

            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[65536];
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int read = await openReadStream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                if (read <= 0)
                    break;
                hasher.AppendData(buffer, 0, read);
            }

            if (openReadStream.CanSeek)
                openReadStream.Position = 0;

            return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        public static void RejectReparsePointsInPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath))
                throw new ArgumentException("Path cannot be empty.", nameof(fullPath));

            var normalized = Path.GetFullPath(fullPath);
            var root = Path.GetPathRoot(normalized);
            if (string.IsNullOrWhiteSpace(root))
                throw new ArgumentException($"Path '{normalized}' must be rooted.", nameof(fullPath));

            RejectReparsePoints(normalized, root);
        }

        private static void RejectReparsePoints(string fullPath, string root)
        {
            var current = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            CheckSegment(current);

            var relative = fullPath.Substring(root.Length);
            var parts = relative.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);

            foreach (var part in parts)
            {
                current = Path.Combine(current, part);
                CheckSegment(current);
            }
        }

        private static void CheckSegment(string segment)
        {
            FileAttributes attrs;
            try
            {
                attrs = File.GetAttributes(segment);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return;
            }

            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new ArgumentException($"Reparse points (junctions/symlinks) are not permitted in video paths ('{segment}').");
        }
    }
}
