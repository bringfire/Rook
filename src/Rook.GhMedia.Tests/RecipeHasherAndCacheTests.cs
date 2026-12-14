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
        public void RecipeHasher_PreventsTypeNullAndArrayFramingCollisions()
        {
            var hashNull = RecipeHasher.Compute("op", new Dictionary<string, object?> { ["v"] = null });
            var hashNullString = RecipeHasher.Compute("op", new Dictionary<string, object?> { ["v"] = "<null>" });
            var hashBareNullWord = RecipeHasher.Compute("op", new Dictionary<string, object?> { ["v"] = "null" });
            Assert.NotEqual(hashNull, hashNullString);
            Assert.NotEqual(hashNull, hashBareNullWord);

            var arrA = RecipeHasher.Compute("op", new Dictionary<string, object?>
            {
                ["items"] = new[] { "a,str:b", "c" },
            });
            var arrB = RecipeHasher.Compute("op", new Dictionary<string, object?>
            {
                ["items"] = new[] { "a", "b,str:c" },
            });
            var arrPipe = RecipeHasher.Compute("op", new Dictionary<string, object?>
            {
                ["items"] = new[] { "a|str:1:b", "c" },
            });
            var arrPipeSplit = RecipeHasher.Compute("op", new Dictionary<string, object?>
            {
                ["items"] = new[] { "a", "str:1:b|c" },
            });
            Assert.NotEqual(arrA, arrB);
            Assert.NotEqual(arrPipe, arrPipeSplit);

            var negZero = RecipeHasher.Compute("op", new Dictionary<string, object?> { ["x"] = -0.0 });
            var posZero = RecipeHasher.Compute("op", new Dictionary<string, object?> { ["x"] = 0.0 });
            Assert.Equal(negZero, posZero);

            Assert.Throws<ArgumentException>(() =>
                RecipeHasher.Compute("op", new Dictionary<string, object?> { ["x"] = double.NaN }));
            Assert.Throws<ArgumentException>(() =>
                RecipeHasher.Compute("op", new Dictionary<string, object?> { ["x"] = double.PositiveInfinity }));
        }

        [Fact]
        public void FormatCanonicalDouble_PreservesRelativePrecisionForTight500mmFrustum()
        {
            // At N=0.001 and 500mm lens under Rhino's 12mm film gate: half = 0.001 * (12 / 500) = 2.4e-5.
            double exactHalf = 0.001 * (12.0 / 500.0);
            string formatted = RecipeHasher.FormatCanonicalDouble(exactHalf);
            Assert.Equal("2.400000e-05", formatted);

            double nonExact = 0.000024123456;
            double quantized = RecipeHasher.QuantizeCanonicalDouble(nonExact);
            double relErr = Math.Abs(quantized - nonExact) / nonExact;
            Assert.True(relErr < 1e-6, $"Expected relative error < 1e-6, got {relErr}");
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

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RecipeCacheStore_ReopensVideoWithoutItsPoster(bool hasStartFrame)
        {
            var cachePath = Path.Combine(_tempDir, "cache.json");
            var video = Path.Combine(_tempDir, "clip.mp4");
            var poster = Path.Combine(_tempDir, "poster.png");
            var start = Path.Combine(_tempDir, "start.png");
            File.WriteAllText(video, "video");
            File.WriteAllText(poster, "preview");
            if (hasStartFrame)
                File.WriteAllText(start, "start");

            var token = new MediaToken(MediaKind.Video, "clip", Guid.NewGuid(), Role: "video",
                FilePath: video, PreviewImagePath: poster, ParentArtifactIds: new[] { Guid.NewGuid() },
                RolePaths: new Dictionary<string, string> { ["poster"] = poster, ["start_frame"] = start });
            new RecipeCacheStore(cachePath).Put("clip", token, "parents");
            File.Delete(poster);

            var reopened = new RecipeCacheStore(cachePath);
            Assert.True(reopened.TryGet("clip", out var hit));
            Assert.Equal(token.ArtifactId, hit!.Token.ArtifactId);
            Assert.Equal(token.EffectiveParentIds, hit.Token.EffectiveParentIds);
            Assert.Equal("parents", hit.ParentSignature);
            Assert.Equal(hasStartFrame ? start : null, hit.Token.PreviewImagePath);
            Assert.False(hit.Token.HasRole("poster"));
            Assert.Null(hit.Token.WithRole("poster", MediaKind.Image).FilePath);
            Assert.Equal(hasStartFrame, hit.Token.HasRole("start_frame"));
            Assert.True(new RecipeCacheStore(cachePath).TryGetForExecution("clip", out _));

            File.Delete(video);
            Assert.False(reopened.TryGet("clip", out _));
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
