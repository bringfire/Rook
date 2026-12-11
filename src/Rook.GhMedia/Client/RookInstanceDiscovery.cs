using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;

namespace Rook.GhMedia.Client
{
    public sealed record RookDiscoveredInstance(
        Uri BaseUri,
        int Port,
        int ProcessId,
        string? HostGenerationId,
        string DiscoveryFilePath);

    /// <summary>
    /// Discovers the RookNative HTTP server running in the same Rhino process (or a specified PID).
    /// Probes %LOCALAPPDATA%\Rook\discovery\instance-{PID}-native.json first, then legacy %TEMP%\rook\instance-{PID}-native.json.
    /// </summary>
    public static class RookInstanceDiscovery
    {
        public static Uri? ExplicitBaseUriOverride { get; set; }

        public static RookDiscoveredInstance? DiscoverForCurrentProcess(
            string? localAppDataOverride = null,
            string? tempRootOverride = null)
            => DiscoverForPid(Process.GetCurrentProcess().Id, localAppDataOverride, tempRootOverride);

        public static RookDiscoveredInstance? DiscoverForPid(
            int pid,
            string? localAppDataOverride = null,
            string? tempRootOverride = null)
        {
            if (ExplicitBaseUriOverride is { } overrideUri)
            {
                return new RookDiscoveredInstance(
                    overrideUri,
                    overrideUri.Port,
                    pid,
                    HostGenerationId: null,
                    DiscoveryFilePath: "<override>");
            }

            if (pid <= 0)
                return null;

            foreach (var candidatePath in GetCandidatePaths(pid, localAppDataOverride, tempRootOverride))
            {
                if (!File.Exists(candidatePath))
                    continue;

                if (TryParseDiscoveryFile(candidatePath, pid, out var instance))
                    return instance;
            }

            return null;
        }

        public static IReadOnlyList<string> GetCandidatePaths(
            int pid,
            string? localAppDataOverride = null,
            string? tempRootOverride = null)
        {
            var fileName = $"instance-{pid}-native.json";
            var paths = new List<string>(2);

            var localAppData = localAppDataOverride
                ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                paths.Add(Path.Combine(localAppData, "Rook", "discovery", fileName));
            }

            var tempRoot = tempRootOverride ?? Path.GetTempPath();
            if (!string.IsNullOrWhiteSpace(tempRoot))
            {
                paths.Add(Path.Combine(tempRoot, "rook", fileName));
            }

            return paths;
        }

        internal static bool TryParseDiscoveryFile(
            string path,
            int expectedPid,
            out RookDiscoveredInstance? instance)
        {
            instance = null;
            try
            {
                var json = File.ReadAllText(path);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    return false;

                if (!root.TryGetProperty("port", out var portEl)
                    || portEl.ValueKind != JsonValueKind.Number
                    || !portEl.TryGetInt32(out var port)
                    || port <= 0
                    || port > 65535)
                {
                    return false;
                }

                var host = "127.0.0.1";
                if (root.TryGetProperty("host", out var hostEl) && hostEl.ValueKind == JsonValueKind.String)
                {
                    var rawHost = hostEl.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(rawHost))
                    {
                        if (!IsLoopbackHost(rawHost!))
                            return false;
                        host = rawHost!;
                    }
                }

                if (root.TryGetProperty("processId", out var pidEl)
                    && pidEl.ValueKind == JsonValueKind.Number
                    && pidEl.TryGetInt32(out var filePid)
                    && filePid > 0
                    && filePid != expectedPid)
                {
                    return false;
                }

                string? genId = null;
                if (root.TryGetProperty("hostGenerationId", out var genEl) && genEl.ValueKind == JsonValueKind.String)
                    genId = genEl.GetString();

                var uri = new Uri($"http://{host}:{port}/", UriKind.Absolute);
                instance = new RookDiscoveredInstance(uri, port, expectedPid, genId, path);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsLoopbackHost(string host)
        {
            if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
                return true;
            if (IPAddress.TryParse(host, out var ip))
                return IPAddress.IsLoopback(ip);
            return false;
        }
    }
}
