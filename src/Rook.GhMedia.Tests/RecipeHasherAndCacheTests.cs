using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Tokens;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class RecipeHasherAndCacheTests : IDisposable
    {
        private readonly string _tempDir;

        public RecipeHasherAndCacheTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "rook-ghmedia-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void RecipeHasher_IsDeterministicKeyOrderInvariant_AndStableAcrossUpstreamMaterialization()
        {
            var plannedUpstream = new MediaToken(MediaKind.Image, "abc123", ArtifactId: null, Role: "image");
            var materializedUpstream = plannedUpstream with { ArtifactId = Guid.NewGuid(), FilePath = @"C:\tmp\img.png" };

            var hashPlanned = RecipeHasher.Compute("image_generate", new Dictionary<string, object?>
            {
                ["prompt"] = "modern timber pavilion",
                ["model"] = "nano-banana-pro",
                ["seed"] = 42,
            }, new[] { plannedUpstream });

            var hashMaterialized = RecipeHasher.Compute("image_generate", new Dictionary<string, object?>
            {
                ["seed"] = 42,
                ["model"] = "nano-banana-pro",
                ["prompt"] = "modern timber pavilion",
            }, new[] { materializedUpstream });

            var hashDifferentPrompt = RecipeHasher.Compute("image_generate", new Dictionary<string, object?>
            {
                ["seed"] = 42,
                ["model"] = "nano-banana-pro",
                ["prompt"] = "concrete brutalist pavilion",
            }, new[] { materializedUpstream });

            Assert.Equal(hashPlanned, hashMaterialized);
            Assert.NotEqual(hashPlanned, hashDifferentPrompt);
        }

        [Fact]
        public void RecipeCacheStore_MergesAcrossInstances_AndEvictsWhenBackingFileDeleted()
        {
            var cachePath = Path.Combine(_tempDir, "cache.json");
            var mediaA = Path.Combine(_tempDir, "a.png");
            var mediaB = Path.Combine(_tempDir, "b.png");
            File.WriteAllBytes(mediaA, new byte[] { 1, 2, 3 });
            File.WriteAllBytes(mediaB, new byte[] { 4, 5, 6 });

            var store1 = new RecipeCacheStore(cachePath);
            var store2 = new RecipeCacheStore(cachePath);

            store1.Put("hash-a", new MediaToken(MediaKind.Image, "hash-a", Guid.NewGuid(), FilePath: mediaA));
            store2.Put("hash-b", new MediaToken(MediaKind.Image, "hash-b", Guid.NewGuid(), FilePath: mediaB));

            var reloaded = new RecipeCacheStore(cachePath);
            Assert.True(reloaded.TryGet("hash-a", out _));
            Assert.True(reloaded.TryGet("hash-b", out _));

            File.Delete(mediaA);
            Assert.False(reloaded.TryGet("hash-a", out _));
            Assert.True(reloaded.TryGet("hash-b", out _));
        }

        [Fact]
        public async Task RunCoalescedAsync_ExecutesBarrierSynchronizedConcurrentSameKeyWorkOnlyOnce()
        {
            var store = new RecipeCacheStore(Path.Combine(_tempDir, "coalesce.json"));
            int count = 0;
            using var gate = new ManualResetEventSlim(false);

            async Task RunOne()
            {
                await Task.Run(() => gate.Wait());
                await store.RunCoalescedAsync("same-key", async () =>
                {
                    Interlocked.Increment(ref count);
                    await Task.Delay(50);
                });
            }

            var tasks = new[] { RunOne(), RunOne(), RunOne(), RunOne() };
            gate.Set();
            await Task.WhenAll(tasks);

            Assert.Equal(1, count);
        }
    }
}
