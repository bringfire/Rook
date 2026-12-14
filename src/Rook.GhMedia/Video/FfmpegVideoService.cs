using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Imaging;

namespace Rook.GhMedia.Video
{
    internal enum VideoExtractMode
    {
        Normalized = 0,
        Seconds = 1,
        Frame = 2,
    }

    internal sealed record VideoProbeResult(
        double DurationSec,
        double StartTimeSec,
        int Width,
        int Height,
        double? ReportedFps,
        double? Tbn)
    {
        public double Fps => ReportedFps ?? 0.0;
        public string DimensionsText => $"{Width}x{Height}";
    }

    internal sealed record ExtractedFrameBytesResult(
        byte[] PngBytes,
        double ActualTimeSec,
        double ActualPtsSec,
        long PtsTicks,
        int FrameIndex,
        int? DecodedFramesCount);

    internal sealed record ExtractedPreviewFileResult(
        string CachedPreviewPngPath,
        double ActualTimeSec,
        double ActualPtsSec,
        long PtsTicks,
        int FrameIndex,
        int? DecodedFramesCount);

    /// <summary>
    /// Safe, bounded FFmpeg video probe, preview/filmstrip generator, and exact half-open
    /// frame extractor. All numeric formatting and parsing uses <see cref="CultureInfo.InvariantCulture"/>.
    /// </summary>
    internal static class FfmpegVideoService
    {
        public const int MaxPreviewPngBytes = 4 * 1024 * 1024;
        public const int MaxPreviewEdgePx = 512;
        public const int MaxFilmstripJpegBytes = 512 * 1024;
        public const int MaxFilmstripEdgePx = 160;
        public const long MaxPtsMetadataFileBytes = 8L * 1024L * 1024L;
        public const int PtsTailReadBytes = 65_536;
        public const int MaxCachedPreviewFiles = 64;
        public const long MaxCachedPreviewBytes = 64L * 1024L * 1024L;
        public const int MaxCachedFilmstripDirs = 24;
        public const long MaxCachedFilmstripBytes = 32L * 1024L * 1024L;

        private static readonly Regex OwnedPreviewFileRegex = new("^[0-9a-f]{32}\\.png$", RegexOptions.Compiled);
        private static readonly Regex OwnedFilmstripDirRegex = new("^[0-9a-f]{32}$", RegexOptions.Compiled);

        internal static string HashKeyForPath(string rawKey)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(rawKey ?? string.Empty));
            return Convert.ToHexString(hash).ToLowerInvariant()[..32];
        }

        internal static void EnsureSafeCacheDirectory(string dirPath)
        {
            var fullDir = Path.GetFullPath(dirPath);
            LocalVideoPathValidator.RejectReparsePointsInPath(fullDir);
            Directory.CreateDirectory(fullDir);
            LocalVideoPathValidator.RejectReparsePointsInPath(fullDir);
        }

        internal static string ResolveSafeChildPath(string parentDir, string childName)
        {
            var fullParent = Path.GetFullPath(parentDir);
            LocalVideoPathValidator.RejectReparsePointsInPath(fullParent);
            var parentPrefix = fullParent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(Path.Combine(parentPrefix, childName));
            if (!candidate.StartsWith(parentPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Resolved preview cache path '{childName}' escaped containment.");
            LocalVideoPathValidator.RejectReparsePointsInPath(candidate);
            return candidate;
        }

        private static readonly TimeSpan InteractiveTimeout = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan ExecutionTimeout = TimeSpan.FromSeconds(20);

        private static readonly Regex InputHeaderRegex = new(@"^\s*Input\s+#0,", RegexOptions.Compiled);
        private static readonly Regex StreamLineRegex = new(@"^\s*Stream\s+#\d+:", RegexOptions.Compiled);
        private static readonly Regex DurationRegex = new(
            @"Duration:\s*(?<h>\d+):(?<m>\d+):(?<s>\d+(?:\.\d+)?)(?:,\s*start:\s*(?<start>-?\d+(?:\.\d+)?))?",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex VideoStreamRegex = new(
            @"^\s*Stream\s+#0:[^\r\n]*?\bVideo:\s*(?<rest>[^\r\n]+)$",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DimensionsRegex = new(
            @"(?<![\dxX])(?<w>\d{2,5})x(?<h>\d{2,5})(?![\dxX])",
            RegexOptions.Compiled);
        private static readonly Regex FpsRegex = new(
            @"(?<fps>\d+(?:\.\d+)?)\s*fps\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex TbnRegex = new(
            @"(?<tbn>\d+(?:\.\d+)?)(?<k>k)?\s*tbn\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex PtsLineRegex = new(
            @"frame:\s*(?<n>-?\d+)\s+pts:(?<pts>-?\d+)\s+pts_time:(?<ptstime>-?\d+(?:\.\d+)?)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex DecodedCounterRegex = new(
            @"(?<cnt>\d+)\s+frames?\s+decoded\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static bool TryParseMode(string? raw, out VideoExtractMode mode, out string? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(raw))
            {
                mode = VideoExtractMode.Normalized;
                return true;
            }

            switch (raw!.Trim().ToLowerInvariant())
            {
                case "normalized":
                case "norm":
                    mode = VideoExtractMode.Normalized;
                    return true;
                case "seconds":
                case "sec":
                case "time":
                    mode = VideoExtractMode.Seconds;
                    return true;
                case "frame":
                case "frames":
                case "index":
                    mode = VideoExtractMode.Frame;
                    return true;
                default:
                    mode = VideoExtractMode.Normalized;
                    error = $"Unsupported Mode '{raw}'. Expected Normalized, Seconds, or Frame.";
                    return false;
            }
        }

        public static async Task<VideoProbeResult> ProbeAsync(
            string videoPath,
            CancellationToken ct,
            string? ffmpegPathOverride = null)
        {
            if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                throw new FileNotFoundException($"Video file not found: '{videoPath}'.", videoPath);

            var ffmpeg = string.IsNullOrWhiteSpace(ffmpegPathOverride)
                ? GhMediaFfmpegLocator.ResolveFfmpegPath()
                : ffmpegPathOverride!;

            var run = await GhMediaFfmpegJobRunner.RunAsync(
                new FfmpegJobRequest(
                    ffmpeg,
                    new[] { "-hide_banner", "-i", videoPath },
                    WorkingDirectory: null,
                    Timeout: TimeSpan.FromSeconds(10)),
                ct).ConfigureAwait(false);

            if (!run.EnforcementEstablished)
                throw new InvalidOperationException($"FFmpeg security containment failed: {run.FailureDetail}");
            if (run.TimedOut)
                throw new TimeoutException($"FFmpeg probe timed out for '{Path.GetFileName(videoPath)}'.");
            if (run.MemoryLimitExceeded)
                throw new InvalidOperationException($"FFmpeg probe exceeded memory limit for '{Path.GetFileName(videoPath)}'.");

            // FFmpeg -i with no output returns exit code 1 ("At least one output file must be specified")
            // after printing container/stream metadata to stderr. Accept 0 or 1 ONLY when valid Input #0 + Stream #0 Video parse.
            if (run.ExitCode is not (0 or 1))
                throw new InvalidOperationException($"FFmpeg probe failed (exit {run.ExitCode}): {TruncateStderr(run.Stderr)}");

            if (!TryParseProbeStderr(run.Stderr, out var parsed, out var parseErr))
                throw new InvalidOperationException($"FFmpeg probe did not find a valid video stream in '{Path.GetFileName(videoPath)}': {parseErr}");

            return parsed!;
        }

        internal static bool TryParseProbeStderr(string stderr, out VideoProbeResult? result, out string error)
        {
            result = null;
            if (string.IsNullOrWhiteSpace(stderr))
            {
                error = "Empty stderr.";
                return false;
            }

            bool inInput0 = false;
            double durationSec = 0;
            double startTimeSec = 0;
            bool gotDuration = false;

            int width = 0, height = 0;
            double? fps = null;
            double? tbn = null;
            bool gotVideoStream = false;

            var lines = stderr.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                if (InputHeaderRegex.IsMatch(line))
                {
                    inInput0 = true;
                    continue;
                }

                if (inInput0 && StreamLineRegex.IsMatch(line))
                    inInput0 = false;

                if (inInput0 && !gotDuration)
                {
                    var dm = DurationRegex.Match(line);
                    if (dm.Success)
                    {
                        if (int.TryParse(dm.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int hh)
                            && int.TryParse(dm.Groups["m"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int mm)
                            && double.TryParse(dm.Groups["s"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double ss))
                        {
                            durationSec = hh * 3600.0 + mm * 60.0 + ss;
                            gotDuration = durationSec > 0 && double.IsFinite(durationSec);
                        }

                        if (dm.Groups["start"].Success
                            && double.TryParse(dm.Groups["start"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double st)
                            && double.IsFinite(st))
                        {
                            startTimeSec = st;
                        }
                        continue;
                    }
                }

                if (!gotVideoStream)
                {
                    var sm = VideoStreamRegex.Match(line);
                    if (sm.Success)
                    {
                        var rest = sm.Groups["rest"].Value;
                        var dimM = DimensionsRegex.Match(rest);
                        if (dimM.Success
                            && int.TryParse(dimM.Groups["w"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out width)
                            && int.TryParse(dimM.Groups["h"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out height)
                            && width > 0 && height > 0)
                        {
                            gotVideoStream = true;
                            var fpsM = FpsRegex.Match(rest);
                            if (fpsM.Success
                                && double.TryParse(fpsM.Groups["fps"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedFps)
                                && parsedFps > 0 && double.IsFinite(parsedFps))
                            {
                                fps = parsedFps;
                            }

                            var tbnM = TbnRegex.Match(rest);
                            if (tbnM.Success
                                && double.TryParse(tbnM.Groups["tbn"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedTbn)
                                && parsedTbn > 0 && double.IsFinite(parsedTbn))
                            {
                                tbn = tbnM.Groups["k"].Success ? parsedTbn * 1000.0 : parsedTbn;
                            }
                        }
                    }
                }
            }

            if (!gotDuration || durationSec <= 0)
            {
                error = "Missing or non-positive Duration in Input #0.";
                return false;
            }
            if (!gotVideoStream || width <= 0 || height <= 0)
            {
                error = "Missing or invalid Video stream dimensions.";
                return false;
            }

            result = new VideoProbeResult(durationSec, startTimeSec, width, height, fps, tbn);
            error = string.Empty;
            return true;
        }

        public static async Task<ExtractedFrameBytesResult> ExtractFullResPngBytesAsync(
            string videoPath,
            VideoProbeResult probe,
            VideoExtractMode mode,
            double position,
            CancellationToken ct,
            bool collectDecoderStats = false)
        {
            ValidatePositionArgument(mode, position);
            var ffmpeg = GhMediaFfmpegLocator.ResolveFfmpegPath();

            var attemptDirs = new List<string>();
            try
            {
                var outcome = await ExecuteExtractWithRetryAsync(
                    ffmpeg,
                    videoPath,
                    probe,
                    mode,
                    position,
                    previewMaxEdgePx: 0,
                    timeout: ExecutionTimeout,
                    collectDecoderStats: collectDecoderStats,
                    attemptDirsCreated: attemptDirs,
                    ct: ct).ConfigureAwait(false);

                using var fs = new FileStream(outcome.FramePngPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length <= 0 || fs.Length > ImageCodecHelper.MaxPngBytesBeforeBase64)
                {
                    throw new InvalidOperationException(
                        $"Extracted PNG size ({fs.Length} bytes) exceeds Rook base64 limit ({ImageCodecHelper.MaxPngBytesBeforeBase64} bytes).");
                }

                ImageHeaderDimensionReader.ReadValidatedDimensions(
                    fs,
                    "png",
                    ImageCodecHelper.MaxCanvasEdgePx,
                    ImageCodecHelper.MaxCanvasEdgePx,
                    ImageCodecHelper.MaxSourceDecodePixels);

                var bytes = new byte[fs.Length];
                int readTotal = 0;
                while (readTotal < bytes.Length)
                {
                    int n = await fs.ReadAsync(bytes, readTotal, bytes.Length - readTotal, ct).ConfigureAwait(false);
                    if (n <= 0) throw new EndOfStreamException("Unexpected EOF while reading extracted frame PNG.");
                    readTotal += n;
                }

                return new ExtractedFrameBytesResult(
                    bytes,
                    outcome.ActualTimeSec,
                    outcome.ActualPtsSec,
                    outcome.PtsTicks,
                    outcome.FrameIndex,
                    outcome.DecodedFramesCount);
            }
            finally
            {
                CleanupDirectories(attemptDirs);
            }
        }

        public static async Task<ExtractedPreviewFileResult> ExtractPreviewPngAsync(
            string videoPath,
            VideoProbeResult probe,
            VideoExtractMode mode,
            double position,
            string previewKey,
            CancellationToken ct)
        {
            ValidatePositionArgument(mode, position);
            var ffmpeg = GhMediaFfmpegLocator.ResolveFfmpegPath();

            var framesDir = Path.Combine(GhMediaFfmpegJobRunner.GetPreviewsRootDir(), "frames");
            var safeFileName = $"{HashKeyForPath(previewKey)}.png";
            EnsureSafeCacheDirectory(framesDir);
            var targetPngPath = ResolveSafeChildPath(framesDir, safeFileName);

            var attemptDirs = new List<string>();
            try
            {
                var outcome = await ExecuteExtractWithRetryAsync(
                    ffmpeg,
                    videoPath,
                    probe,
                    mode,
                    position,
                    previewMaxEdgePx: MaxPreviewEdgePx,
                    timeout: InteractiveTimeout,
                    collectDecoderStats: false,
                    attemptDirsCreated: attemptDirs,
                    ct: ct).ConfigureAwait(false);

                using (var fs = new FileStream(outcome.FramePngPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (fs.Length <= 0 || fs.Length > MaxPreviewPngBytes)
                    {
                        throw new InvalidOperationException(
                            $"Extracted preview PNG size ({fs.Length} bytes) exceeds 4 MiB preview budget.");
                    }

                    ImageHeaderDimensionReader.ReadValidatedDimensions(
                        fs,
                        "png",
                        MaxPreviewEdgePx,
                        MaxPreviewEdgePx,
                        (long)MaxPreviewEdgePx * MaxPreviewEdgePx);
                }

                LocalVideoPathValidator.RejectReparsePointsInPath(targetPngPath);
                File.Move(outcome.FramePngPath, targetPngPath, overwrite: true);
                PruneFramesDirectory(framesDir);

                return new ExtractedPreviewFileResult(
                    targetPngPath,
                    outcome.ActualTimeSec,
                    outcome.ActualPtsSec,
                    outcome.PtsTicks,
                    outcome.FrameIndex,
                    outcome.DecodedFramesCount);
            }
            finally
            {
                CleanupDirectories(attemptDirs);
            }
        }

        public static string SaveScaledPreviewPngFromFullResBytes(string previewKey, byte[] fullResPngBytes)
        {
            if (string.IsNullOrWhiteSpace(previewKey))
                throw new ArgumentException("Preview key must be non-empty.", nameof(previewKey));
            if (fullResPngBytes == null || fullResPngBytes.Length == 0)
                throw new ArgumentException("PNG byte payload cannot be empty.", nameof(fullResPngBytes));

            using (var msIn = new MemoryStream(fullResPngBytes, writable: false))
            {
                ImageHeaderDimensionReader.ReadValidatedDimensions(
                    msIn,
                    "png",
                    ImageCodecHelper.MaxCanvasEdgePx,
                    ImageCodecHelper.MaxCanvasEdgePx,
                    ImageCodecHelper.MaxSourceDecodePixels);
            }

            using var scaled = ImageCodecHelper.DecodeScaledTo32bppArgbBitmap(
                fullResPngBytes,
                MaxPreviewEdgePx,
                ".png");

            using var msOut = new MemoryStream();
            scaled.Save(msOut, ImageFormat.Png);
            if (msOut.Length <= 0 || msOut.Length > MaxPreviewPngBytes)
                throw new InvalidOperationException($"Scaled preview PNG size ({msOut.Length} bytes) exceeds 4 MiB budget.");

            msOut.Position = 0;
            ImageHeaderDimensionReader.ReadValidatedDimensions(
                msOut,
                "png",
                MaxPreviewEdgePx,
                MaxPreviewEdgePx,
                (long)MaxPreviewEdgePx * MaxPreviewEdgePx);

            var framesDir = Path.Combine(GhMediaFfmpegJobRunner.GetPreviewsRootDir(), "frames");
            EnsureSafeCacheDirectory(framesDir);
            var targetPngPath = ResolveSafeChildPath(framesDir, $"{HashKeyForPath(previewKey)}.png");
            var tmpPath = ResolveSafeChildPath(framesDir, $"tmp_{Guid.NewGuid():N}.png");
            try
            {
                LocalVideoPathValidator.RejectReparsePointsInPath(tmpPath);
                File.WriteAllBytes(tmpPath, msOut.ToArray());
                LocalVideoPathValidator.RejectReparsePointsInPath(targetPngPath);
                File.Move(tmpPath, targetPngPath, overwrite: true);
                PruneFramesDirectory(framesDir);
                return targetPngPath;
            }
            finally
            {
                try
                {
                    if (File.Exists(tmpPath))
                    {
                        LocalVideoPathValidator.RejectReparsePointsInPath(tmpPath);
                        File.Delete(tmpPath);
                    }
                }
                catch { }
            }
        }

        public static bool TryGetExistingFilmstripPaths(string videoKey, out string[] paths)
        {
            paths = Array.Empty<string>();
            if (string.IsNullOrWhiteSpace(videoKey))
                return false;

            try
            {
                var filmstripsRoot = Path.Combine(GhMediaFfmpegJobRunner.GetPreviewsRootDir(), "filmstrips");
                var safeVideoDirName = HashKeyForPath(videoKey);
                var stripDir = ResolveSafeChildPath(filmstripsRoot, safeVideoDirName);
                if (!Directory.Exists(stripDir))
                    return false;

                var candidate = new string[8];
                for (int i = 0; i < 8; i++)
                {
                    var p = ResolveSafeChildPath(stripDir, $"thumb_{i}.jpg");
                    if (!File.Exists(p) || new FileInfo(p).Length <= 0)
                        return false;
                    candidate[i] = p;
                }

                paths = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static async Task<IReadOnlyList<string>> EnsureFilmstripAsync(
            string videoPath,
            string videoKey,
            VideoProbeResult probe,
            CancellationToken ct)
        {
            var filmstripsRoot = Path.Combine(GhMediaFfmpegJobRunner.GetPreviewsRootDir(), "filmstrips");
            var safeVideoDirName = HashKeyForPath(videoKey);
            var stripDir = ResolveSafeChildPath(filmstripsRoot, safeVideoDirName);

            var result = new string[8];
            if (TryGetExistingFilmstripPaths(videoKey, out var cachedPaths))
                return cachedPaths;

            var ffmpeg = GhMediaFfmpegLocator.ResolveFfmpegPath();
            EnsureSafeCacheDirectory(filmstripsRoot);
            var stagingDir = ResolveSafeChildPath(filmstripsRoot, $"tmp_{safeVideoDirName}_{Guid.NewGuid():N}");
            EnsureSafeCacheDirectory(stagingDir);
            var stagedPaths = new string[8];

            try
            {
                for (int i = 0; i < 8; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var stagedPath = ResolveSafeChildPath(stagingDir, $"thumb_{i}.jpg");
                    stagedPaths[i] = stagedPath;

                    var attemptDirs = new List<string>();
                    try
                    {
                        double normPos = i / 7.0;
                        var outcome = await ExecuteExtractWithRetryAsync(
                            ffmpeg,
                            videoPath,
                            probe,
                            VideoExtractMode.Normalized,
                            normPos,
                            previewMaxEdgePx: MaxFilmstripEdgePx,
                            timeout: InteractiveTimeout,
                            collectDecoderStats: false,
                            attemptDirsCreated: attemptDirs,
                            ct: ct,
                            outputJpegQuality: 4).ConfigureAwait(false);

                        using (var fs = new FileStream(outcome.FramePngPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                        {
                            if (fs.Length <= 0 || fs.Length > MaxFilmstripJpegBytes)
                            {
                                throw new InvalidOperationException(
                                    $"Filmstrip thumbnail size ({fs.Length} bytes) exceeds 512 KiB budget.");
                            }

                            ImageHeaderDimensionReader.ReadValidatedDimensions(
                                fs,
                                "jpeg",
                                MaxFilmstripEdgePx,
                                MaxFilmstripEdgePx,
                                (long)MaxFilmstripEdgePx * MaxFilmstripEdgePx);
                        }

                        LocalVideoPathValidator.RejectReparsePointsInPath(stagedPath);
                        File.Move(outcome.FramePngPath, stagedPath, overwrite: true);
                    }
                    finally
                    {
                        CleanupDirectories(attemptDirs);
                    }
                }

                bool published = false;
                if (!Directory.Exists(stripDir))
                {
                    try
                    {
                        LocalVideoPathValidator.RejectReparsePointsInPath(stripDir);
                        Directory.Move(stagingDir, stripDir);
                        published = true;
                    }
                    catch (IOException)
                    {
                    }
                }

                if (TryGetExistingFilmstripPaths(videoKey, out var concurrentPaths))
                    return concurrentPaths;

                if (!published)
                {
                    EnsureSafeCacheDirectory(stripDir);
                    for (int i = 0; i < 8; i++)
                    {
                        var targetPath = ResolveSafeChildPath(stripDir, $"thumb_{i}.jpg");
                        LocalVideoPathValidator.RejectReparsePointsInPath(targetPath);
                        if (!File.Exists(targetPath) || new FileInfo(targetPath).Length <= 0)
                        {
                            try { File.Move(stagedPaths[i], targetPath, overwrite: false); }
                            catch (IOException) when (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0) { }
                        }
                    }
                }

                for (int i = 0; i < 8; i++)
                {
                    result[i] = ResolveSafeChildPath(stripDir, $"thumb_{i}.jpg");
                }
            }
            finally
            {
                try
                {
                    if (Directory.Exists(stagingDir))
                    {
                        LocalVideoPathValidator.RejectReparsePointsInPath(stagingDir);
                        if (!ContainsReparsePoint(new DirectoryInfo(stagingDir)))
                            Directory.Delete(stagingDir, recursive: true);
                    }
                }
                catch { }
                PruneFilmstripDirectories(filmstripsRoot);
            }

            return result;
        }

        public static Bitmap LoadValidatedPreviewBitmap(string previewPngPath, int maxWidth = MaxPreviewEdgePx, int maxHeight = MaxPreviewEdgePx)
            => LoadValidatedImageFromSingleStream(previewPngPath, "png", MaxPreviewPngBytes, maxWidth, maxHeight);

        public static Bitmap LoadValidatedFilmstripThumbBitmap(string thumbJpgPath)
            => LoadValidatedImageFromSingleStream(thumbJpgPath, "jpeg", MaxFilmstripJpegBytes, MaxFilmstripEdgePx, MaxFilmstripEdgePx);

        internal static Bitmap LoadValidatedImageFromSingleStream(
            string filePath,
            string formatHint,
            int maxFileBytes,
            int maxWidth,
            int maxHeight)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                throw new FileNotFoundException("Preview image file not found.", filePath);

            byte[] bytes;
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (fs.Length <= 0 || fs.Length > maxFileBytes)
                    throw new InvalidOperationException($"Preview file '{Path.GetFileName(filePath)}' exceeds {maxFileBytes} byte limit.");

                ImageHeaderDimensionReader.ReadValidatedDimensions(
                    fs,
                    formatHint,
                    maxWidth,
                    maxHeight,
                    (long)maxWidth * maxHeight);

                fs.Position = 0;
                bytes = new byte[fs.Length];
                int read = 0;
                while (read < bytes.Length)
                {
                    int n = fs.Read(bytes, read, bytes.Length - read);
                    if (n <= 0) throw new EndOfStreamException("Unexpected EOF while reading validated preview image.");
                    read += n;
                }
            }

            ImageCodecHelper.TestOnScaledFileDecodeInvoked?.Invoke();
            return ImageCodecHelper.DecodeScaledTo32bppArgbBitmap(
                bytes,
                Math.Max(maxWidth, maxHeight),
                "." + formatHint);
        }

        private static bool ContainsReparsePoint(DirectoryInfo dir)
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
                return true;
            foreach (var entry in dir.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    return true;
            }
            return false;
        }

        private static void PruneFramesDirectory(string framesDir)
        {
            try
            {
                if (!Directory.Exists(framesDir)) return;
                LocalVideoPathValidator.RejectReparsePointsInPath(framesDir);
                var files = new DirectoryInfo(framesDir).GetFiles("*.png")
                    .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0 && OwnedPreviewFileRegex.IsMatch(f.Name))
                    .OrderBy(f => f.LastWriteTimeUtc)
                    .ToList();
                long totalBytes = files.Sum(f => f.Length);
                int idx = 0;
                while (idx < files.Count && (files.Count - idx > MaxCachedPreviewFiles || totalBytes > MaxCachedPreviewBytes))
                {
                    var f = files[idx++];
                    totalBytes -= f.Length;
                    try { f.Delete(); } catch { }
                }
            }
            catch { }
        }

        private static void PruneFilmstripDirectories(string filmstripsRoot)
        {
            try
            {
                if (!Directory.Exists(filmstripsRoot)) return;
                LocalVideoPathValidator.RejectReparsePointsInPath(filmstripsRoot);
                var dirs = new DirectoryInfo(filmstripsRoot).GetDirectories()
                    .Where(d => (d.Attributes & FileAttributes.ReparsePoint) == 0
                        && OwnedFilmstripDirRegex.IsMatch(d.Name)
                        && !ContainsReparsePoint(d))
                    .Select(d => new { Dir = d, Bytes = d.GetFiles().Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0).Sum(f => f.Length), Mtime = d.LastWriteTimeUtc })
                    .OrderBy(x => x.Mtime)
                    .ToList();
                long totalBytes = dirs.Sum(x => x.Bytes);
                int idx = 0;
                while (idx < dirs.Count && (dirs.Count - idx > MaxCachedFilmstripDirs || totalBytes > MaxCachedFilmstripBytes))
                {
                    var d = dirs[idx++];
                    totalBytes -= d.Bytes;
                    try
                    {
                        if (!ContainsReparsePoint(d.Dir))
                            d.Dir.Delete(recursive: true);
                    }
                    catch { }
                }
            }
            catch { }
        }

        internal static void ValidatePositionArgument(VideoExtractMode mode, double position)
        {
            if (!double.IsFinite(position))
                throw new ArgumentException("Frame extract position must be finite.", nameof(position));

            if (mode == VideoExtractMode.Seconds && position < 0.0)
                throw new ArgumentOutOfRangeException(nameof(position), "Seconds position cannot be negative.");

            if (mode == VideoExtractMode.Frame)
            {
                if (position < 0.0 || Math.Abs(position - Math.Round(position)) > 1e-6)
                    throw new ArgumentOutOfRangeException(nameof(position), "Frame position must be a non-negative integer.");
            }
        }

        private sealed record InternalExtractOutcome(
            string FramePngPath,
            double ActualTimeSec,
            double ActualPtsSec,
            long PtsTicks,
            int FrameIndex,
            int? DecodedFramesCount);

        internal static long ComputeHalfOpenMaxPtsTick(double startTimeSec, double targetElapsedSec, double tbn)
        {
            long k = (long)Math.Floor((startTimeSec + targetElapsedSec) * tbn);
            while (((k + 1) / tbn) - startTimeSec <= targetElapsedSec)
                k++;
            while (k > 0 && (k / tbn) - startTimeSec > targetElapsedSec)
                k--;
            return k;
        }

        private static async Task<InternalExtractOutcome> ExecuteExtractWithRetryAsync(
            string ffmpegExe,
            string videoPath,
            VideoProbeResult probe,
            VideoExtractMode mode,
            double position,
            int previewMaxEdgePx,
            TimeSpan timeout,
            bool collectDecoderStats,
            List<string> attemptDirsCreated,
            CancellationToken ct,
            int? outputJpegQuality = null)
        {
            string outFileName = outputJpegQuality.HasValue ? "thumb.jpg" : "frame.png";
            string scaleClause = previewMaxEdgePx > 0
                ? $"scale=min({previewMaxEdgePx.ToString(CultureInfo.InvariantCulture)}\\,iw):min({previewMaxEdgePx.ToString(CultureInfo.InvariantCulture)}\\,ih):force_original_aspect_ratio=decrease,"
                : string.Empty;

            if (mode == VideoExtractMode.Frame)
            {
                int frameK = (int)Math.Round(position);
                string vf = $"select=eq(n\\,{frameK.ToString(CultureInfo.InvariantCulture)}),{scaleClause}metadata=mode=add:key=r:value=1,metadata=mode=print:file=pts.txt";
                var attempt = await RunSingleExtractAttemptAsync(
                    ffmpegExe,
                    videoPath,
                    probe,
                    ssArg: null,
                    tArg: null,
                    sseofArg: null,
                    vf: vf,
                    singleFrame: true,
                    outFileName: outFileName,
                    outputJpegQuality: outputJpegQuality,
                    timeout: timeout,
                    collectDecoderStats: collectDecoderStats,
                    explicitFrameIndex: frameK,
                    attemptDirsCreated: attemptDirsCreated,
                    ct: ct).ConfigureAwait(false);

                return attempt ?? throw new InvalidOperationException($"Requested frame index {frameK} could not be extracted (out of range or unreadable).");
            }

            double clampedNorm = mode == VideoExtractMode.Normalized ? Math.Clamp(position, 0.0, 1.0) : 0.0;
            double targetSec = mode == VideoExtractMode.Normalized
                ? clampedNorm * probe.DurationSec
                : Math.Clamp(position, 0.0, probe.DurationSec);

            // 1) Start-of-clip (frame 0)
            if ((mode == VideoExtractMode.Normalized && position <= 0.0)
                || (mode == VideoExtractMode.Seconds && position <= 0.0))
            {
                string vf0 = $"select=eq(n\\,0),{scaleClause}metadata=mode=add:key=r:value=1,metadata=mode=print:file=pts.txt";
                double initialT = Math.Min(Math.Max(2.0, probe.StartTimeSec + 2.0), probe.DurationSec + 0.5);
                var firstTry = await RunSingleExtractAttemptAsync(
                    ffmpegExe, videoPath, probe,
                    ssArg: "0.000",
                    tArg: initialT.ToString("F3", CultureInfo.InvariantCulture),
                    sseofArg: null, vf: vf0, singleFrame: true, outFileName: outFileName, outputJpegQuality: outputJpegQuality,
                    timeout: timeout, collectDecoderStats: collectDecoderStats, explicitFrameIndex: 0,
                    attemptDirsCreated: attemptDirsCreated, ct: ct).ConfigureAwait(false);
                if (firstTry != null) return firstTry;

                var fullZeroTry = await RunSingleExtractAttemptAsync(
                    ffmpegExe, videoPath, probe,
                    ssArg: "0.000",
                    tArg: null,
                    sseofArg: null, vf: vf0, singleFrame: true, outFileName: outFileName, outputJpegQuality: outputJpegQuality,
                    timeout: timeout, collectDecoderStats: collectDecoderStats, explicitFrameIndex: 0,
                    attemptDirsCreated: attemptDirsCreated, ct: ct).ConfigureAwait(false);
                if (fullZeroTry != null) return fullZeroTry;

                throw new InvalidOperationException($"Could not extract frame 0 from '{Path.GetFileName(videoPath)}'.");
            }

            // 2) End-of-clip / tail (Normalized >= 1.0 or Seconds >= DurationSec)
            if ((mode == VideoExtractMode.Normalized && position >= 1.0)
                || (mode == VideoExtractMode.Seconds && position >= probe.DurationSec)
                || targetSec >= probe.DurationSec)
            {
                string vfTail = $"{scaleClause}metadata=mode=add:key=r:value=1,metadata=mode=print:file=pts.txt";
                double? prevTail = null;
                foreach (var lb in new[] { 2.0, 10.0, 30.0 })
                {
                    double effTail = Math.Min(probe.DurationSec, lb);
                    if (prevTail.HasValue && Math.Abs(effTail - prevTail.Value) < 1e-6)
                        continue;
                    prevTail = effTail;

                    var res = await RunSingleExtractAttemptAsync(
                        ffmpegExe, videoPath, probe,
                        ssArg: null,
                        tArg: null,
                        sseofArg: (-effTail).ToString("F3", CultureInfo.InvariantCulture),
                        vf: vfTail, singleFrame: false, outFileName: outFileName, outputJpegQuality: outputJpegQuality,
                        timeout: timeout, collectDecoderStats: collectDecoderStats, explicitFrameIndex: -1,
                        attemptDirsCreated: attemptDirsCreated, ct: ct).ConfigureAwait(false);
                    if (res != null) return res;
                }

                // Timeout- & 512 MiB Job Object-governed fallback covers valid >30s held final slides (e.g., 45s hold in a 50s clip).
                var tailFallback = await RunSingleExtractAttemptAsync(
                    ffmpegExe, videoPath, probe,
                    ssArg: null, tArg: null, sseofArg: null,
                    vf: vfTail, singleFrame: false, outFileName: outFileName, outputJpegQuality: outputJpegQuality,
                    timeout: timeout, collectDecoderStats: collectDecoderStats, explicitFrameIndex: -1,
                    attemptDirsCreated: attemptDirsCreated, ct: ct).ConfigureAwait(false);
                if (tailFallback != null) return tailFallback;

                throw new InvalidOperationException($"Could not extract final frame from '{Path.GetFileName(videoPath)}'.");
            }

            // 3) Interior timeline [0 < targetSec < DurationSec] with exact half-open [p_i, p_{i+1}) ownership.
            double targetPts = probe.StartTimeSec + targetSec;
            string selectExpr = probe.Tbn is > 0
                ? $"lte(pts\\,{ComputeHalfOpenMaxPtsTick(probe.StartTimeSec, targetSec, probe.Tbn.Value).ToString(CultureInfo.InvariantCulture)})"
                : $"lte(t\\,{targetPts.ToString("F9", CultureInfo.InvariantCulture)})";
            string vfSelect = $"select={selectExpr},{scaleClause}metadata=mode=add:key=r:value=1,metadata=mode=print:file=pts.txt";

            double? prevCoarse = null;
            foreach (var lb in new[] { 2.0, 10.0, 30.0 })
            {
                double coarse = Math.Max(0.0, targetSec - lb);
                if (prevCoarse.HasValue && Math.Abs(coarse - prevCoarse.Value) < 1e-6)
                    continue;
                prevCoarse = coarse;

                double inputDur = (targetSec - coarse) + 0.05;
                var res = await RunSingleExtractAttemptAsync(
                    ffmpegExe, videoPath, probe,
                    ssArg: coarse.ToString("F3", CultureInfo.InvariantCulture),
                    tArg: inputDur.ToString("F3", CultureInfo.InvariantCulture),
                    sseofArg: null, vf: vfSelect, singleFrame: false, outFileName: outFileName, outputJpegQuality: outputJpegQuality,
                    timeout: timeout, collectDecoderStats: collectDecoderStats, explicitFrameIndex: -1,
                    attemptDirsCreated: attemptDirsCreated, ct: ct).ConfigureAwait(false);
                if (res != null) return res;
            }

            if (prevCoarse is > 0.0)
            {
                // Final timeout-governed fallback from origin covers GOPs/held frames > 30s without bypassing timeout or memory caps.
                var originRes = await RunSingleExtractAttemptAsync(
                    ffmpegExe, videoPath, probe,
                    ssArg: "0.000",
                    tArg: (targetSec + 0.05).ToString("F3", CultureInfo.InvariantCulture),
                    sseofArg: null, vf: vfSelect, singleFrame: false, outFileName: outFileName, outputJpegQuality: outputJpegQuality,
                    timeout: timeout, collectDecoderStats: collectDecoderStats, explicitFrameIndex: -1,
                    attemptDirsCreated: attemptDirsCreated, ct: ct).ConfigureAwait(false);
                if (originRes != null) return originRes;
            }

            throw new InvalidOperationException($"No video frame could be resolved at t={targetSec.ToString("F3", CultureInfo.InvariantCulture)}s.");
        }

        private static async Task<InternalExtractOutcome?> RunSingleExtractAttemptAsync(
            string ffmpegExe,
            string videoPath,
            VideoProbeResult probe,
            string? ssArg,
            string? tArg,
            string? sseofArg,
            string vf,
            bool singleFrame,
            string outFileName,
            int? outputJpegQuality,
            TimeSpan timeout,
            bool collectDecoderStats,
            int explicitFrameIndex,
            List<string> attemptDirsCreated,
            CancellationToken ct)
        {
            var attemptDir = GhMediaFfmpegJobRunner.CreateAttemptTempDir();
            attemptDirsCreated.Add(attemptDir);

            var args = new List<string> { "-hide_banner", "-y" };
            if (collectDecoderStats)
            {
                args.Add("-loglevel");
                args.Add("verbose");
            }

            args.Add("-copyts");
            if (!string.IsNullOrWhiteSpace(sseofArg))
            {
                args.Add("-sseof");
                args.Add(sseofArg!);
            }
            if (!string.IsNullOrWhiteSpace(ssArg))
            {
                args.Add("-ss");
                args.Add(ssArg!);
            }
            if (!string.IsNullOrWhiteSpace(tArg))
            {
                args.Add("-t");
                args.Add(tArg!);
            }

            args.Add("-i");
            args.Add(videoPath);
            args.Add("-map");
            args.Add("0:v:0");
            args.Add("-an");
            args.Add("-vf");
            args.Add(vf);
            args.Add("-fps_mode");
            args.Add("passthrough");

            if (singleFrame)
            {
                args.Add("-frames:v");
                args.Add("1");
            }
            else
            {
                args.Add("-update");
                args.Add("1");
            }

            if (outputJpegQuality.HasValue)
            {
                args.Add("-q:v");
                args.Add(outputJpegQuality.Value.ToString(CultureInfo.InvariantCulture));
            }

            args.Add(outFileName);

            var run = await GhMediaFfmpegJobRunner.RunAsync(
                new FfmpegJobRequest(ffmpegExe, args, attemptDir, timeout),
                ct).ConfigureAwait(false);

            if (!run.EnforcementEstablished)
                throw new InvalidOperationException($"FFmpeg security containment failed: {run.FailureDetail}");
            if (run.TimedOut)
                throw new TimeoutException($"FFmpeg frame extraction exceeded {timeout.TotalSeconds:0}s timeout.");
            if (run.MemoryLimitExceeded)
                throw new InvalidOperationException("FFmpeg frame extraction exceeded 512 MiB Job Object memory limit.");
            if (run.ExitCode != 0)
                return null;

            int? decodedCount = ParseDecodedFramesCount(run.Stderr);
            var outPath = Path.Combine(attemptDir, outFileName);
            var ptsPath = Path.Combine(attemptDir, "pts.txt");

            if (!File.Exists(outPath) || new FileInfo(outPath).Length <= 0)
                return null;
            if (!File.Exists(ptsPath) || new FileInfo(ptsPath).Length <= 0)
                return null;

            if (!TryReadLastPtsMetadata(ptsPath, out long ptsTicks, out double ptsTimeFromTxt, out int nInAttempt))
                return null;

            double actualPtsSec = probe.Tbn is > 0
                ? ptsTicks / probe.Tbn.Value
                : ptsTimeFromTxt;
            double actualTimeSec = Math.Max(0.0, actualPtsSec - probe.StartTimeSec);

            int reportedFrameIndex = explicitFrameIndex >= 0
                ? explicitFrameIndex
                : (nInAttempt == 0 && Math.Abs(actualTimeSec) < 1e-6 ? 0 : -1);

            return new InternalExtractOutcome(outPath, actualTimeSec, actualPtsSec, ptsTicks, reportedFrameIndex, decodedCount);
        }

        internal static bool TryReadLastPtsMetadata(string ptsPath, out long ptsTicks, out double ptsTime, out int frameNum)
        {
            ptsTicks = 0;
            ptsTime = 0;
            frameNum = -1;

            var info = new FileInfo(ptsPath);
            if (!info.Exists || info.Length <= 0)
                return false;
            if (info.Length > MaxPtsMetadataFileBytes)
                throw new InvalidOperationException($"FFmpeg metadata output '{Path.GetFileName(ptsPath)}' exceeded 8 MiB safety limit ({info.Length} bytes).");

            using var fs = new FileStream(ptsPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            long startOffset = Math.Max(0L, fs.Length - PtsTailReadBytes);
            fs.Position = startOffset;

            int toRead = checked((int)(fs.Length - startOffset));
            var buf = new byte[toRead];
            int total = 0;
            while (total < toRead)
            {
                int n = fs.Read(buf, total, toRead - total);
                if (n <= 0) break;
                total += n;
            }

            var tail = Encoding.UTF8.GetString(buf, 0, total);
            var matches = PtsLineRegex.Matches(tail);
            if (matches.Count == 0)
                return false;

            var last = matches[^1];
            if (!int.TryParse(last.Groups["n"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out frameNum))
                return false;
            if (!long.TryParse(last.Groups["pts"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out ptsTicks))
                return false;
            if (!double.TryParse(last.Groups["ptstime"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out ptsTime))
                return false;

            return true;
        }

        private static int? ParseDecodedFramesCount(string stderr)
        {
            if (string.IsNullOrWhiteSpace(stderr))
                return null;

            var m = DecodedCounterRegex.Matches(stderr);
            if (m.Count == 0) return null;
            int total = 0;
            foreach (Match hit in m)
            {
                if (int.TryParse(hit.Groups["cnt"].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v))
                    total += v;
            }
            return total > 0 ? total : null;
        }

        private static string TruncateStderr(string stderr)
        {
            if (string.IsNullOrWhiteSpace(stderr)) return "no stderr output";
            var single = Regex.Replace(stderr.Trim(), @"\s+", " ");
            return single.Length > 240 ? single[..240] + "..." : single;
        }

        private static void CleanupDirectories(IEnumerable<string> dirs)
        {
            foreach (var d in dirs)
            {
                try
                {
                    if (!Directory.Exists(d)) continue;
                    LocalVideoPathValidator.RejectReparsePointsInPath(d);
                    if (!ContainsReparsePoint(new DirectoryInfo(d)))
                        Directory.Delete(d, recursive: true);
                }
                catch { }
            }
        }
    }
}
