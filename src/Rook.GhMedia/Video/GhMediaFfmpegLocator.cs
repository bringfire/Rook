using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Rhino;
using Rhino.PlugIns;

namespace Rook.GhMedia.Video
{
    internal sealed record FfmpegLocatorEnvironment(
        int HostExeVersion,
        string AppDataDir,
        Func<string?>? LoadedRookAssemblyDir,
        Func<string?>? LoadedRookNativePath,
        Func<string?>? GhaAssemblyDir);

    /// <summary>
    /// Host-aware discovery of Rook's bundled LGPL ffmpeg.exe (never PATH) for Rhino 8 &amp; Rhino 9,
    /// enforcing Rhino 9 manifest.txt version pinning and once-per-binary filter verification.
    /// </summary>
    internal static class GhMediaFfmpegLocator
    {
        private static readonly Guid RookNativePluginGuid = new("A38E0E8F-E06E-40D2-A6BD-7EDBC2CB1906");
        private static readonly Regex ManifestTokenRegex = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.Compiled);
        private static readonly ConcurrentDictionary<(string FullPath, long LastWriteTicks), bool> VerifiedBinaries = new();

        internal static Func<string?>? TestFfmpegPathOverride { get; set; }

        public static string ResolveFfmpegPath(
            FfmpegLocatorEnvironment? envOverride = null,
            Func<string, bool>? capabilityVerifierOverride = null)
        {
            var overridePath = TestFfmpegPathOverride?.Invoke();
            if (!string.IsNullOrWhiteSpace(overridePath))
            {
                var full = Path.GetFullPath(overridePath!);
                if (!File.Exists(full))
                    throw new FileNotFoundException($"Configured FFmpeg override was not found at '{full}'.", full);
                EnsureCapabilities(full, capabilityVerifierOverride);
                return full;
            }

            var env = envOverride ?? CreateDefaultEnvironment();
            var checkedLocations = new List<string>();

            foreach (var candidate in EnumerateCandidates(env))
            {
                if (string.IsNullOrWhiteSpace(candidate))
                    continue;
                string full;
                try { full = Path.GetFullPath(candidate); }
                catch { continue; }

                checkedLocations.Add(full);
                if (!File.Exists(full))
                    continue;

                EnsureCapabilities(full, capabilityVerifierOverride);
                return full;
            }

            throw new FileNotFoundException(
                "Bundled Rook ffmpeg.exe was not found for this Rhino host. Checked: "
                + (checkedLocations.Count > 0 ? string.Join("; ", checkedLocations.Distinct(StringComparer.OrdinalIgnoreCase)) : "<none>"));
        }

        internal static bool VerifyFiltersStdout(string stdout)
        {
            if (string.IsNullOrWhiteSpace(stdout))
                return false;

            bool hasSelect = false, hasScale = false, hasMetadata = false;
            var lines = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var rawLine in lines)
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("Filters:", StringComparison.OrdinalIgnoreCase))
                    continue;

                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2)
                    continue;

                // Expected layout: "<flags> <filterName> <direction> <description>"
                var filterName = parts[1];
                if (string.Equals(filterName, "select", StringComparison.Ordinal))
                    hasSelect = true;
                else if (string.Equals(filterName, "scale", StringComparison.Ordinal))
                    hasScale = true;
                else if (string.Equals(filterName, "metadata", StringComparison.Ordinal))
                    hasMetadata = true;

                if (hasSelect && hasScale && hasMetadata)
                    return true;
            }

            return false;
        }

        private static void EnsureCapabilities(string fullPath, Func<string, bool>? customVerifier)
        {
            long mtimeTicks;
            try { mtimeTicks = File.GetLastWriteTimeUtc(fullPath).Ticks; }
            catch { mtimeTicks = 0; }

            var key = (fullPath.ToLowerInvariant(), mtimeTicks);
            if (VerifiedBinaries.TryGetValue(key, out bool ok) && ok)
                return;

            bool verified = customVerifier != null
                ? customVerifier(fullPath)
                : RunLiveFilterProbe(fullPath);

            if (!verified)
            {
                throw new InvalidOperationException(
                    $"FFmpeg binary at '{fullPath}' is missing one or more required video filters (select, scale, metadata).");
            }

            VerifiedBinaries[key] = true;
        }

        private static bool RunLiveFilterProbe(string fullPath)
        {
            var run = Task.Run(() => GhMediaFfmpegJobRunner.RunAsync(
                new FfmpegJobRequest(
                    fullPath,
                    new[] { "-hide_banner", "-filters" },
                    WorkingDirectory: null,
                    Timeout: TimeSpan.FromSeconds(5)),
                CancellationToken.None)).GetAwaiter().GetResult();

            if (!run.EnforcementEstablished || run.TimedOut || run.ExitCode != 0)
                return false;

            return VerifyFiltersStdout(run.Stdout);
        }

        private static IEnumerable<string> EnumerateCandidates(FfmpegLocatorEnvironment env)
        {
            // 1) Loaded Rook companion assembly directory & parent
            var rookDir = TryInvoke(env.LoadedRookAssemblyDir);
            if (!string.IsNullOrWhiteSpace(rookDir))
            {
                yield return Path.Combine(rookDir!, "ffmpeg", "ffmpeg.exe");
                var parent = Directory.GetParent(rookDir!)?.FullName;
                if (!string.IsNullOrWhiteSpace(parent))
                    yield return Path.Combine(parent!, "ffmpeg", "ffmpeg.exe");
            }

            // 2) Loaded RookNative C++ plugin directory & parent
            var nativePath = TryInvoke(env.LoadedRookNativePath);
            if (!string.IsNullOrWhiteSpace(nativePath))
            {
                var nativeDir = Directory.Exists(nativePath) ? nativePath : Path.GetDirectoryName(nativePath);
                if (!string.IsNullOrWhiteSpace(nativeDir))
                {
                    yield return Path.Combine(nativeDir!, "ffmpeg", "ffmpeg.exe");
                    var parent = Directory.GetParent(nativeDir!)?.FullName;
                    if (!string.IsNullOrWhiteSpace(parent))
                        yield return Path.Combine(parent!, "ffmpeg", "ffmpeg.exe");
                }
            }

            // 3) Host-versioned AppData fallback (Rhino 9 uses manifest.txt pinning, Rhino 8 uses Plug-ins\RookNative)
            if (!string.IsNullOrWhiteSpace(env.AppDataDir))
            {
                if (env.HostExeVersion >= 9)
                {
                    var pkgBase = Path.Combine(env.AppDataDir, "McNeel", "Rhinoceros", "packages", "9.0", "Rook");
                    var manifestPath = Path.Combine(pkgBase, "manifest.txt");
                    var pinned = ReadValidatedManifestVersion(manifestPath);
                    if (!string.IsNullOrWhiteSpace(pinned))
                        yield return Path.Combine(pkgBase, pinned!, "ffmpeg", "ffmpeg.exe");
                }
                else
                {
                    yield return Path.Combine(env.AppDataDir, "McNeel", "Rhinoceros", "8.0", "Plug-ins", "RookNative", "ffmpeg", "ffmpeg.exe");
                }
            }

            // 4) GHA-adjacent fallback
            var ghaDir = TryInvoke(env.GhaAssemblyDir);
            if (!string.IsNullOrWhiteSpace(ghaDir))
            {
                yield return Path.Combine(ghaDir!, "ffmpeg", "ffmpeg.exe");
                var parent = Directory.GetParent(ghaDir!)?.FullName;
                if (!string.IsNullOrWhiteSpace(parent))
                    yield return Path.Combine(parent!, "ffmpeg", "ffmpeg.exe");
            }
        }

        internal static string? ReadValidatedManifestVersion(string manifestPath)
        {
            if (!File.Exists(manifestPath))
                return null;

            string raw;
            try { raw = File.ReadAllText(manifestPath).Trim(); }
            catch { return null; }

            if (string.IsNullOrWhiteSpace(raw) || raw.IndexOfAny(new[] { '\r', '\n', '/', '\\' }) >= 0)
                return null;

            return ManifestTokenRegex.IsMatch(raw) ? raw : null;
        }

        private static FfmpegLocatorEnvironment CreateDefaultEnvironment()
        {
            int exeVersion = 8;
            try { exeVersion = RhinoApp.ExeVersion; }
            catch { }

            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

            return new FfmpegLocatorEnvironment(
                HostExeVersion: exeVersion,
                AppDataDir: appData,
                LoadedRookAssemblyDir: () =>
                {
                    var asm = AppDomain.CurrentDomain.GetAssemblies()
                        .FirstOrDefault(a => string.Equals(a.GetName().Name, "Rook", StringComparison.OrdinalIgnoreCase));
                    return asm != null && !asm.IsDynamic && !string.IsNullOrWhiteSpace(asm.Location)
                        ? Path.GetDirectoryName(asm.Location)
                        : null;
                },
                LoadedRookNativePath: () =>
                {
                    try { return PlugIn.PathFromId(RookNativePluginGuid); }
                    catch { return null; }
                },
                GhaAssemblyDir: () =>
                {
                    var loc = typeof(GhMediaFfmpegLocator).Assembly.Location;
                    return !string.IsNullOrWhiteSpace(loc) ? Path.GetDirectoryName(loc) : null;
                });
        }

        private static string? TryInvoke(Func<string?>? getter)
        {
            if (getter == null) return null;
            try { return getter(); }
            catch { return null; }
        }
    }
}
