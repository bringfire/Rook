using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;

namespace Rook.GhMedia.Imaging
{
    /// <summary>
    /// Strict local-image path validation matching <c>VisionHandler.ImportImage</c>:
    /// requires a fully-qualified local drive path, rejects UNC/device/network/reparse-point paths,
    /// enforces allowed raster extensions (explicitly excluding .gif), and bounds file size to 30 MiB.
    /// </summary>
    public static class LocalImagePathValidator
    {
        public const long MaxFileBytes = 30L * 1024L * 1024L;

        public static readonly IReadOnlySet<string> AllowedExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".webp" };

        public static string ValidateLocalImagePath(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                throw new ArgumentException("Image path cannot be empty.", nameof(rawPath));

            var trimmed = rawPath!.Trim().Trim('"');
            if (!IsFullyQualifiedLocalDrivePath(trimmed))
                throw new ArgumentException($"Image path '{trimmed}' must be a local drive path (e.g. C:\\path\\image.png); relative, UNC, and device paths are rejected.", nameof(rawPath));

            var fullPath = Path.GetFullPath(trimmed);
            var root = Path.GetPathRoot(fullPath)
                ?? throw new ArgumentException("Image path is missing a drive root.", nameof(rawPath));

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
                throw new ArgumentException($"Image path '{fullPath}' is a directory, not a file.", nameof(rawPath));

            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"Image file not found: '{fullPath}'.", fullPath);

            var ext = Path.GetExtension(fullPath);
            if (string.Equals(ext, ".gif", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Animated .gif files are not supported on Rook GH media cards; use .png, .jpg, .jpeg, or .webp.", nameof(rawPath));

            if (!AllowedExtensions.Contains(ext))
                throw new ArgumentException($"Unsupported image extension '{ext}'. Allowed: .png, .jpg, .jpeg, .webp.", nameof(rawPath));

            var info = new FileInfo(fullPath);
            if (info.Length <= 0)
                throw new ArgumentException($"Image file '{fullPath}' is empty (0 bytes).", nameof(rawPath));

            if (info.Length > MaxFileBytes)
                throw new ArgumentException($"Image file '{fullPath}' exceeds the 30 MiB limit ({info.Length} bytes).", nameof(rawPath));

            return fullPath;
        }

        public static string ComputeFileSha256Hex(string validatedFullPath)
        {
            using var fs = new FileStream(validatedFullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var hash = SHA256.HashData(fs);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        internal static bool IsFullyQualifiedLocalDrivePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            if (path.StartsWith(@"\\", StringComparison.Ordinal)
                || path.StartsWith("//", StringComparison.Ordinal)
                || path.StartsWith(@"\??\", StringComparison.Ordinal))
            {
                return false;
            }

            return path.Length >= 3
                && ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z'))
                && path[1] == ':'
                && (path[2] == '\\' || path[2] == '/');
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
                throw new ArgumentException($"Reparse points (junctions/symlinks) are not permitted in image paths ('{segment}').");
        }
    }
}
