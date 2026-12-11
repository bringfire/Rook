using System;
using System.IO;
using System.Text.Json;
using Rook.GhMedia.Client;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class RookInstanceDiscoveryTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _localAppData;
        private readonly string _tempRoot;

        public RookInstanceDiscoveryTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "rook-ghmedia-disc-" + Guid.NewGuid().ToString("N"));
            _localAppData = Path.Combine(_tempDir, "localappdata");
            _tempRoot = Path.Combine(_tempDir, "temp");
            Directory.CreateDirectory(Path.Combine(_localAppData, "Rook", "discovery"));
            Directory.CreateDirectory(Path.Combine(_tempRoot, "rook"));
        }

        public void Dispose()
        {
            RookInstanceDiscovery.ExplicitBaseUriOverride = null;
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void DiscoverForPid_PrefersSharedLocalAppDataOverLegacyTemp()
        {
            const int pid = 42424;
            var primary = Path.Combine(_localAppData, "Rook", "discovery", $"instance-{pid}-native.json");
            var legacy = Path.Combine(_tempRoot, "rook", $"instance-{pid}-native.json");

            File.WriteAllText(primary, JsonSerializer.Serialize(new
            {
                host = "127.0.0.1",
                port = 51234,
                processId = pid,
                hostGenerationId = "gen-primary",
            }));
            File.WriteAllText(legacy, JsonSerializer.Serialize(new
            {
                host = "127.0.0.1",
                port = 59999,
                processId = pid,
                hostGenerationId = "gen-legacy",
            }));

            var found = RookInstanceDiscovery.DiscoverForPid(pid, _localAppData, _tempRoot);
            Assert.NotNull(found);
            Assert.Equal(51234, found!.Port);
            Assert.Equal("gen-primary", found.HostGenerationId);
            Assert.Equal(new Uri("http://127.0.0.1:51234/"), found.BaseUri);
        }

        [Fact]
        public void DiscoverForPid_FallsBackToLegacyTempWhenSharedMissing()
        {
            const int pid = 42425;
            var legacy = Path.Combine(_tempRoot, "rook", $"instance-{pid}-native.json");
            File.WriteAllText(legacy, JsonSerializer.Serialize(new
            {
                host = "127.0.0.1",
                port = 52001,
                processId = pid,
            }));

            var found = RookInstanceDiscovery.DiscoverForPid(pid, _localAppData, _tempRoot);
            Assert.NotNull(found);
            Assert.Equal(52001, found!.Port);
        }

        [Fact]
        public void DiscoverForPid_RejectsNonLoopbackHostAndMismatchedPid()
        {
            const int pid = 42426;
            var primary = Path.Combine(_localAppData, "Rook", "discovery", $"instance-{pid}-native.json");
            File.WriteAllText(primary, JsonSerializer.Serialize(new
            {
                host = "192.168.1.50",
                port = 52002,
                processId = pid,
            }));

            Assert.Null(RookInstanceDiscovery.DiscoverForPid(pid, _localAppData, _tempRoot));

            File.WriteAllText(primary, JsonSerializer.Serialize(new
            {
                host = "127.0.0.1",
                port = 52002,
                processId = 99999,
            }));

            Assert.Null(RookInstanceDiscovery.DiscoverForPid(pid, _localAppData, _tempRoot));
        }
    }
}
