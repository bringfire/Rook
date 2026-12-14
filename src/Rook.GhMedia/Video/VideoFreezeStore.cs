using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Rook.GhMedia.Video
{
    /// <summary>
    /// Atomic, SHA-verified local store for frozen video clips (<c>%LOCALAPPDATA%\Rook\gh-media-frozen-videos</c>),
    /// rejecting non-hex digests, unsafe extensions, and path traversal, and holding an open
    /// <see cref="FileShare.Read"/> handle across digest verification and copy.
    /// </summary>
    internal static class VideoFreezeStore
    {
        private static readonly Regex Sha256Regex = new("^[0-9a-f]{64}$", RegexOptions.Compiled);

        private static readonly HashSet<string> AllowedExtensions =
            new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mov", ".webm" };

        internal static Func<string>? TestStoreRootOverride { get; set; }

        public static string GetStoreRoot(string? overrideRoot = null)
        {
            if (!string.IsNullOrWhiteSpace(overrideRoot))
                return Path.GetFullPath(overrideRoot!);

            if (TestStoreRootOverride != null)
                return Path.GetFullPath(TestStoreRootOverride());

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                localAppData = Path.GetTempPath();
            return Path.Combine(localAppData, "Rook", "gh-media-frozen-videos");
        }

        public static bool IsValidSha256(string? sha256)
            => !string.IsNullOrWhiteSpace(sha256) && Sha256Regex.IsMatch(sha256!.Trim());

        public static bool TryValidateExtension(string? ext, out string normalizedExt)
        {
            normalizedExt = string.Empty;
            if (string.IsNullOrWhiteSpace(ext))
                return false;
            var trimmed = ext!.Trim().ToLowerInvariant();
            if (!AllowedExtensions.Contains(trimmed))
                return false;
            normalizedExt = trimmed;
            return true;
        }

        public static string ResolveContainedTargetPath(string storeRoot, string sha256, string extension)
        {
            if (!IsValidSha256(sha256))
                throw new ArgumentException("Frozen video digest must be a valid 64-char lowercase SHA-256 hex string.", nameof(sha256));
            if (!TryValidateExtension(extension, out var normExt))
                throw new ArgumentException($"Frozen video extension '{extension}' is not in the allowlist (.mp4, .mov, .webm).", nameof(extension));

            var fullRoot = Path.GetFullPath(storeRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(fullRoot, $"{sha256}{normExt}"));
            if (!candidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Resolved frozen video path escaped store containment.");

            return candidate;
        }

        public static bool TryGetUnverifiedCandidatePath(
            string? sha256,
            string? extension,
            out string candidatePath,
            string? overrideRoot = null)
        {
            candidatePath = string.Empty;
            if (!IsValidSha256(sha256) || !TryValidateExtension(extension, out var normExt))
                return false;

            try
            {
                var root = GetStoreRoot(overrideRoot);
                LocalVideoPathValidator.RejectReparsePointsInPath(root);
                var candidate = ResolveContainedTargetPath(root, sha256!, normExt);
                LocalVideoPathValidator.RejectReparsePointsInPath(candidate);
                if (!File.Exists(candidate))
                    return false;

                candidatePath = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<(bool Ok, string ValidatedPath)> TryResolveFrozenPathAsync(
            string? sha256,
            string? extension,
            CancellationToken ct,
            string? overrideRoot = null)
        {
            if (!TryGetUnverifiedCandidatePath(sha256, extension, out var candidate, overrideRoot))
                return (false, string.Empty);

            try
            {
                var validated = LocalVideoPathValidator.ValidateLocalVideoPath(candidate);
                using var fs = new FileStream(validated, FileMode.Open, FileAccess.Read, FileShare.Read);
                var actualSha = await LocalVideoPathValidator.ComputeStreamingSha256HexAsync(fs, ct).ConfigureAwait(false);
                if (!string.Equals(actualSha, sha256, StringComparison.Ordinal))
                    return (false, string.Empty);

                return (true, validated);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return (false, string.Empty);
            }
        }

        public static async Task<(bool Ok, string ValidatedPath)> TryResolveFrozenPathByShaAsync(
            string? sha256,
            CancellationToken ct,
            string? overrideRoot = null)
        {
            if (!IsValidSha256(sha256))
                return (false, string.Empty);

            var normSha = sha256!.Trim().ToLowerInvariant();
            foreach (var ext in AllowedExtensions)
            {
                var (ok, validated) = await TryResolveFrozenPathAsync(normSha, ext, ct, overrideRoot).ConfigureAwait(false);
                if (ok)
                    return (true, validated);
            }

            return (false, string.Empty);
        }

        public static bool TryResolveFrozenPath(
            string? sha256,
            string? extension,
            out string resolvedPath,
            string? overrideRoot = null)
        {
            resolvedPath = string.Empty;
            var (ok, validated) = TryResolveFrozenPathAsync(sha256, extension, CancellationToken.None, overrideRoot)
                .GetAwaiter()
                .GetResult();
            if (!ok)
                return false;

            resolvedPath = validated;
            return true;
        }

        public static async Task<string> StoreVerifiedCopyAsync(
            string validatedSourcePath,
            string expectedSha256,
            CancellationToken ct,
            string? overrideRoot = null)
        {
            validatedSourcePath = LocalVideoPathValidator.ValidateLocalVideoPath(validatedSourcePath);
            var ext = Path.GetExtension(validatedSourcePath);
            var root = GetStoreRoot(overrideRoot);
            LocalVideoPathValidator.RejectReparsePointsInPath(root);
            Directory.CreateDirectory(root);
            LocalVideoPathValidator.RejectReparsePointsInPath(root);

            var target = ResolveContainedTargetPath(root, expectedSha256, ext);
            LocalVideoPathValidator.RejectReparsePointsInPath(target);

            if (File.Exists(target))
            {
                var validatedExisting = LocalVideoPathValidator.ValidateLocalVideoPath(target);
                using var existingCheck = new FileStream(validatedExisting, FileMode.Open, FileAccess.Read, FileShare.Read);
                var existingSha = await LocalVideoPathValidator.ComputeStreamingSha256HexAsync(existingCheck, ct).ConfigureAwait(false);
                if (string.Equals(existingSha, expectedSha256, StringComparison.Ordinal))
                    return validatedExisting;
            }

            var tmpPath = Path.Combine(root, $"{expectedSha256}.{Guid.NewGuid().ToString("N")}.tmp");
            LocalVideoPathValidator.RejectReparsePointsInPath(tmpPath);
            try
            {
                using (var src = new FileStream(validatedSourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var actualSourceSha = await LocalVideoPathValidator.ComputeStreamingSha256HexAsync(src, ct).ConfigureAwait(false);
                    if (!string.Equals(actualSourceSha, expectedSha256, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Source video '{Path.GetFileName(validatedSourcePath)}' content hash changed during Freeze copy.");
                    }

                    src.Position = 0;
                    using var dst = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                    var buffer = new byte[65536];
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = await src.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false);
                        if (n <= 0) break;
                        hasher.AppendData(buffer, 0, n);
                        await dst.WriteAsync(buffer, 0, n, ct).ConfigureAwait(false);
                    }

                    await dst.FlushAsync(ct).ConfigureAwait(false);
                    var writtenSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
                    if (!string.Equals(writtenSha, expectedSha256, StringComparison.Ordinal))
                        throw new InvalidOperationException("Frozen video copy failed integrity verification.");
                }

                try
                {
                    File.Move(tmpPath, target, overwrite: true);
                }
                catch (IOException) when (File.Exists(target))
                {
                    using var raceCheck = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read);
                    var raceSha = await LocalVideoPathValidator.ComputeStreamingSha256HexAsync(raceCheck, ct).ConfigureAwait(false);
                    if (!string.Equals(raceSha, expectedSha256, StringComparison.Ordinal))
                        throw;
                }

                return target;
            }
            finally
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); }
                catch { }
            }
        }
    }
}
