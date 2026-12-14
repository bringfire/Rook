using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Client;
using Rook.GhMedia.Components;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Imaging;
using Rook.GhMedia.Tokens;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class Phase3ImagingAndComponentsTests : IDisposable
    {
        private readonly string _tempDir;

        public Phase3ImagingAndComponentsTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "rook-ghmedia-p3-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        [Fact]
        public void LocalImagePathValidator_RejectsUnsafeOrUnsupportedPaths_AndHashesContentOnSameSizeTimestamp()
        {
            var validPng = Path.Combine(_tempDir, "valid.png");
            CreateSolidPng(validPng, 4, 4, Color.FromArgb(255, 10, 20, 30));

            Assert.Equal(Path.GetFullPath(validPng), LocalImagePathValidator.ValidateLocalImagePath(validPng));

            Assert.Throws<ArgumentException>(() => LocalImagePathValidator.ValidateLocalImagePath("relative.png"));
            Assert.Throws<ArgumentException>(() => LocalImagePathValidator.ValidateLocalImagePath(@"\\server\share\img.png"));
            Assert.Throws<ArgumentException>(() => LocalImagePathValidator.ValidateLocalImagePath("//server/share/img.png"));
            Assert.Throws<ArgumentException>(() => LocalImagePathValidator.ValidateLocalImagePath(@"\??\C:\img.png"));
            Assert.Throws<ArgumentException>(() => LocalImagePathValidator.ValidateLocalImagePath(_tempDir));
            Assert.Throws<FileNotFoundException>(() => LocalImagePathValidator.ValidateLocalImagePath(Path.Combine(_tempDir, "missing.png")));

            var gifPath = Path.Combine(_tempDir, "anim.gif");
            File.WriteAllBytes(gifPath, new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 });
            var gifEx = Assert.Throws<ArgumentException>(() => LocalImagePathValidator.ValidateLocalImagePath(gifPath));
            Assert.Contains(".gif", gifEx.Message, StringComparison.OrdinalIgnoreCase);

            var emptyPath = Path.Combine(_tempDir, "empty.png");
            File.WriteAllBytes(emptyPath, Array.Empty<byte>());
            Assert.Throws<ArgumentException>(() => LocalImagePathValidator.ValidateLocalImagePath(emptyPath));

            // Directory junction reparse-point check
            var targetDir = Path.Combine(_tempDir, "target");
            Directory.CreateDirectory(targetDir);
            var targetImg = Path.Combine(targetDir, "pic.png");
            File.Copy(validPng, targetImg);
            var junctionDir = Path.Combine(_tempDir, "junction");
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionDir}\" \"{targetDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
            };
            using (var proc = Process.Start(psi)!)
            {
                proc.WaitForExit(5000);
            }
            if (Directory.Exists(junctionDir))
            {
                var junctionImg = Path.Combine(junctionDir, "pic.png");
                Assert.Throws<ArgumentException>(() => LocalImagePathValidator.ValidateLocalImagePath(junctionImg));
            }

            // Same size + same LastWriteTimeUtc content replacement must change content SHA-256
            var fixedStamp = new DateTime(2026, 1, 15, 12, 0, 0, DateTimeKind.Utc);
            var swapFile = Path.Combine(_tempDir, "swap.png");
            File.WriteAllBytes(swapFile, new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
            File.SetLastWriteTimeUtc(swapFile, fixedStamp);
            var shaA = LocalImagePathValidator.ComputeFileSha256Hex(swapFile);

            File.WriteAllBytes(swapFile, new byte[] { 1, 2, 3, 4, 5, 6, 7, 9 });
            File.SetLastWriteTimeUtc(swapFile, fixedStamp);
            var shaB = LocalImagePathValidator.ComputeFileSha256Hex(swapFile);
            Assert.NotEqual(shaA, shaB);
        }

        [Fact]
        public void ImageCompositor_ExactPixelMath_StraightAlpha_Rec709Mask_SplitAB_AndNegativeStride()
        {
            // 1) Straight source-over on semi-transparent overlay over transparent base + Rec. 709 luminance mask
            using var baseBmp = new Bitmap(2, 1, PixelFormat.Format32bppArgb);
            baseBmp.SetPixel(0, 0, Color.FromArgb(0, 0, 0, 0));         // fully transparent
            baseBmp.SetPixel(1, 0, Color.FromArgb(255, 100, 100, 100)); // opaque gray

            using var ovBmp = new Bitmap(2, 1, PixelFormat.Format32bppArgb);
            ovBmp.SetPixel(0, 0, Color.FromArgb(128, 200, 100, 50));
            ovBmp.SetPixel(1, 0, Color.FromArgb(255, 200, 0, 0));

            using var maskBmp = new Bitmap(2, 1, PixelFormat.Format32bppArgb);
            maskBmp.SetPixel(0, 0, Color.FromArgb(255, 255, 255, 255)); // L=1.0
            maskBmp.SetPixel(1, 0, Color.FromArgb(255, 255, 0, 0));     // pure red -> L=0.2126

            using var comp = ImageCompositor.Composite(baseBmp, ovBmp, maskBmp, CompositeBlendMode.Normal, 1.0, CompositeFitMode.Stretch);
            var p0 = comp.GetPixel(0, 0);
            Assert.Equal(128, p0.A);
            Assert.Equal(200, p0.R);
            Assert.Equal(100, p0.G);
            Assert.Equal(50, p0.B);

            var p1 = comp.GetPixel(1, 0);
            // a_eff = 0.2126: R = round(0.2126*200 + 0.7874*100) = round(121.26) = 121
            Assert.Equal(255, p1.A);
            Assert.InRange(p1.R, 120, 122);
            Assert.InRange(p1.G, 78, 80);

            // 2) Odd-width SplitAB half-open columns [0, k) vs [k, W) ignoring mask
            using var b3 = MakeSolidBitmap(5, 1, Color.FromArgb(255, 10, 20, 30));
            using var o3 = MakeSolidBitmap(5, 1, Color.FromArgb(255, 200, 210, 220));
            using var zeroMask = MakeSolidBitmap(5, 1, Color.FromArgb(255, 0, 0, 0));
            using var split = ImageCompositor.Composite(b3, o3, zeroMask, CompositeBlendMode.SplitAB, opacity: 0.4, CompositeFitMode.Stretch);
            // round(0.4 * 5) = 2 -> cols 0,1 = base, cols 2,3,4 = overlay
            Assert.Equal(10, split.GetPixel(0, 0).R);
            Assert.Equal(10, split.GetPixel(1, 0).R);
            Assert.Equal(200, split.GetPixel(2, 0).R);
            Assert.Equal(200, split.GetPixel(4, 0).R);

            // 3) Negative-stride bottom-up buffer support
            // Row 0 = blue, Row 1 = green stored bottom-up -> row 0 at bottom (offset 4), row 1 at top (offset 0).
            byte[] baseBottomUp = { 0, 255, 0, 255, 255, 0, 0, 255 };
            byte[] ovTopDown = { 0, 0, 255, 255, 0, 0, 0, 0 }; // row 0 opaque red, row 1 transparent
            var rawOut = ImageCompositor.CompositeRawBuffers(
                width: 1, height: 2,
                baseBottomUp, baseStride: -4,
                ovTopDown, ovStride: 4,
                maskBuf: null, maskStride: 0,
                CompositeBlendMode.Normal, 1.0);
            // Output row 0 should be red (overlay), output row 1 should be green (base row 1).
            Assert.Equal(255, rawOut[2]); // R of pixel 0
            Assert.Equal(255, rawOut[5]); // G of pixel 1
        }

        [Fact]
        public void ContactSheetBuilder_Enforces4096Px_10MiBPng_32ParentLimit_AndPreservesRepeatedCells()
        {
            // > 4096 px check before allocation (3 cols * 1400 + padding = 4248 > 4096)
            Assert.Throws<ArgumentOutOfRangeException>(() =>
                ContactSheetBuilder.ComputeLayout(imageCount: 3, columns: 3, padding: 12, cellWidth: 1400, 100, 100, false));

            // > 10 MiB PNG check before base64
            using var largeNoise = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
            Assert.Throws<InvalidOperationException>(() =>
                ImageCodecHelper.EncodePngWithSizeLimit(largeNoise, maxBytes: 50));

            // > 32 distinct parents rejected explicitly
            var parents33 = Enumerable.Range(0, 33).Select(_ => (Guid?)Guid.NewGuid()).ToList();
            var ex33 = Assert.Throws<InvalidOperationException>(() =>
                ImageCodecHelper.ValidateAndDeduplicateParentIds(parents33));
            Assert.Contains("32", ex33.Message);

            // 40 cells referencing 20 distinct parents succeeds and preserves ordered recipe identity
            var pool = Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()).ToArray();
            var tokens = Enumerable.Range(0, 40)
                .Select(i => new MediaToken(MediaKind.Image, $"cell-{pool[i % 20]:N}", ArtifactId: pool[i % 20]))
                .ToList();
            var deduped = ImageCodecHelper.ValidateAndDeduplicateParentIds(tokens.Select(t => t.ArtifactId));
            Assert.Equal(20, deduped.Count);

            var reordered = tokens.Skip(1).Concat(tokens.Take(1)).ToList();
            var h1 = RecipeHasher.Compute("contact_sheet", new Dictionary<string, object?> { ["columns"] = 4 }, tokens);
            var h2 = RecipeHasher.Compute("contact_sheet", new Dictionary<string, object?> { ["columns"] = 4 }, reordered);
            Assert.NotEqual(h1, h2);

            // Visual layout check: #14161B background & left-aligned partial row (3 images, 2 columns)
            using var imgA = MakeSolidBitmap(64, 64, Color.Red);
            using var imgB = MakeSolidBitmap(64, 64, Color.Green);
            using var imgC = MakeSolidBitmap(64, 64, Color.Blue);
            using var sheet = ContactSheetBuilder.Build(
                new[] { imgA, imgB, imgC },
                new[] { "A", "B", "C" },
                columns: 2, padding: 10, cellWidth: 64);

            Assert.Equal(ContactSheetBuilder.SheetBackground.ToArgb(), sheet.GetPixel(2, 2).ToArgb());
            // Empty bottom-right quadrant of row 1 keeps sheet background (#14161B)
            Assert.Equal(ContactSheetBuilder.SheetBackground.ToArgb(), sheet.GetPixel(10 + 64 + 20, sheet.Height - 20).ToArgb());
        }

        [Fact]
        public async Task PreviewSlotCoordinator_CancelsDelayedPriorGenerationWithoutAffectingSiblingSlots()
        {
            using var coordinator = new PreviewSlotCoordinator(maxConcurrency: 2);
            var published = new Dictionary<int, string>();
            var firstStarted = new ManualResetEventSlim(false);
            var allowFirstCheck = new ManualResetEventSlim(false);
            bool siblingCompleted = false;

            // Slow gen-1 on slot 0
            var task1 = coordinator.ScheduleAsync(0, async (ct, isCurrent) =>
            {
                firstStarted.Set();
                allowFirstCheck.Wait(TimeSpan.FromSeconds(5));
                await Task.Delay(20, CancellationToken.None);
                if (!ct.IsCancellationRequested && isCurrent())
                    published[0] = "stale-v1";
            });

            Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(5)));

            // Sibling slot 1 runs concurrently and must finish normally
            var siblingTask = coordinator.ScheduleAsync(1, (ct, isCurrent) =>
            {
                if (!ct.IsCancellationRequested && isCurrent())
                {
                    published[1] = "sibling-ok";
                    siblingCompleted = true;
                }
                return Task.CompletedTask;
            });

            // Replace slot 0 with gen-2
            var task2 = coordinator.ScheduleAsync(0, (ct, isCurrent) =>
            {
                if (!ct.IsCancellationRequested && isCurrent())
                    published[0] = "fresh-v2";
                return Task.CompletedTask;
            });

            allowFirstCheck.Set();
            await Task.WhenAll(task1, task2, siblingTask);

            Assert.True(siblingCompleted);
            Assert.Equal("fresh-v2", published[0]);
            Assert.Equal("sibling-ok", published[1]);
        }

        [Fact]
        public async Task MediaBlobResolver_ResolvesNewlyMaterializedCascadeIdAndRequestedRole()
        {
            var endFramePath = Path.Combine(_tempDir, "end_frame.png");
            var wrongVideoPath = Path.Combine(_tempDir, "video.mp4");
            CreateSolidPng(endFramePath, 8, 8, Color.Cyan);
            File.WriteAllBytes(wrongVideoPath, new byte[] { 0, 0, 0, 1 });

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "resolver-cache.json"));
            var artifactId = Guid.NewGuid();
            const string upstreamHash = "vid-recipe-hash-1";

            // Pre-Run planned token passed to downstream Composite / ContactSheet
            var plannedInput = new MediaToken(MediaKind.Video, upstreamHash, ArtifactId: null, Role: "end_frame");

            // Upstream finishes executing & writes materialized entry into RecipeCacheStore
            var materialized = new MediaToken(
                MediaKind.Video,
                upstreamHash,
                ArtifactId: artifactId,
                Role: "video",
                FilePath: wrongVideoPath,
                RolePaths: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["video"] = wrongVideoPath,
                    ["end_frame"] = endFramePath,
                });
            cache.Put(upstreamHash, materialized);

            var client = new StubMediaClient();
            var resolved = await MediaBlobResolver.ResolveMediaInputAsync(plannedInput, client, cache, CancellationToken.None);
            Assert.Equal(artifactId, resolved.ArtifactId);
            Assert.Equal("end_frame", resolved.Role);
            Assert.Equal(endFramePath, resolved.BlobPath);
        }

        [Fact]
        public void ContactSheetBuilder_BuildFromPaths_DecodesWideSourceExceeding4096Into512Cell()
        {
            var widePath = Path.Combine(_tempDir, "wide5000.png");
            CreateSolidPng(widePath, 5000, 100, Color.Orange);

            var probed = ImageCodecHelper.ReadImageDimensions(widePath);
            Assert.Equal((5000, 100), probed);

            var pngBytes = File.ReadAllBytes(widePath);
            using var scaled = ImageCodecHelper.DecodeScaledTo32bppArgbBitmap(pngBytes, maxEdge: 512, ".png");
            Assert.Equal(512, scaled.Width);
            Assert.Equal(10, scaled.Height);

            using var sheet = ContactSheetBuilder.BuildFromPaths(
                new[] { widePath, widePath },
                new[] { "Wide 1", "Wide 2" },
                columns: 2,
                padding: 10,
                cellWidth: 512);

            Assert.True(sheet.Width <= 4096);
            Assert.True(sheet.Height <= 4096);
            Assert.Equal(10 + 2 * 512 + 2 * 10, sheet.Width);
        }

        [Fact]
        public void ImageCodecHelper_RejectsOversizedPngHeaderBeforePixelDecode()
        {
            // Valid 1-bit grayscale compressed 10000x10000 PNG (100 MP > 67,108,864 pixel ceiling).
            var oversizedPng = CreateValidOversized1BitPng(10000, 10000);

            var exFull = Assert.Throws<InvalidOperationException>(() =>
                ImageCodecHelper.DecodeTo32bppArgbBitmap(oversizedPng, ".png"));
            Assert.Contains("exceed maximum decode limit", exFull.Message, StringComparison.OrdinalIgnoreCase);

            var exScaled = Assert.Throws<InvalidOperationException>(() =>
                ImageCodecHelper.DecodeScaledTo32bppArgbBitmap(oversizedPng, 512, ".png"));
            Assert.Contains("exceed maximum decode limit", exScaled.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task MediaBlobResolver_PrefersExplicitMaterializedArtifactIdOverSharedRecipeCache()
        {
            var pathA = Path.Combine(_tempDir, "artifactA.png");
            var pathB = Path.Combine(_tempDir, "artifactB.png");
            CreateSolidPng(pathA, 4, 4, Color.Red);
            CreateSolidPng(pathB, 4, 4, Color.Blue);

            var artifactA = Guid.NewGuid();
            var artifactB = Guid.NewGuid();
            const string sharedRecipe = "shared-recipe-hash-xyz";

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "shared-cache.json"));
            cache.Put(sharedRecipe, new MediaToken(MediaKind.Image, sharedRecipe, ArtifactId: artifactB, Role: "image", FilePath: pathB));

            var strippedFrozenA = new MediaToken(MediaKind.Image, sharedRecipe, ArtifactId: artifactA, Role: "image");
            var client = new MapArtifactClient(new Dictionary<Guid, string>
            {
                [artifactA] = pathA,
                [artifactB] = pathB,
            });

            var resolved = await MediaBlobResolver.ResolveMediaInputAsync(strippedFrozenA, client, cache, CancellationToken.None);
            Assert.Equal(artifactA, resolved.ArtifactId);
            Assert.Equal(pathA, resolved.BlobPath);
        }

        [Fact]
        public async Task MediaNodeRuntimeState_RefreshesThumbnailWhenFileReplacedAtSamePathWithNewIdentity()
        {
            var imgPath = Path.Combine(_tempDir, "inplace.png");
            CreateSolidPng(imgPath, 16, 16, Color.FromArgb(255, 240, 20, 20));

            using var state = new MediaNodeRuntimeState();
            var firstDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            state.EnsureThumbnailLoadedAsync(imgPath, a => a(), () => firstDone.TrySetResult(true), contentIdentity: "digest-v1");
            await firstDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var thumb1 = state.GetThumbnailForUiThread();
            Assert.NotNull(thumb1);
            var px1 = thumb1!.GetPixel(8, 8);
            Assert.True(px1.R > 200 && px1.B < 50);

            // Replace the exact same file path in-place with blue pixels and update content identity.
            CreateSolidPng(imgPath, 16, 16, Color.FromArgb(255, 20, 20, 240));
            var secondDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            state.EnsureThumbnailLoadedAsync(imgPath, a => a(), () => secondDone.TrySetResult(true), contentIdentity: "digest-v2");
            await secondDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var thumb2 = state.GetThumbnailForUiThread();
            Assert.NotNull(thumb2);
            var px2 = thumb2!.GetPixel(8, 8);
            Assert.True(px2.B > 200 && px2.R < 50);
        }

        [Fact]
        public async Task CompositeAndContactSheet_CacheHitDoesNotSubstituteDifferentFrozenArtifact()
        {
            var pathA = Path.Combine(_tempDir, "redA.png");
            var pathB = Path.Combine(_tempDir, "blueB.png");
            var pathOv = Path.Combine(_tempDir, "ov.png");
            CreateSolidPng(pathA, 8, 8, Color.FromArgb(255, 240, 20, 20));
            CreateSolidPng(pathB, 8, 8, Color.FromArgb(255, 20, 20, 240));
            CreateSolidPng(pathOv, 8, 8, Color.FromArgb(0, 0, 0, 0)); // transparent overlay

            var idA = Guid.NewGuid();
            var idB = Guid.NewGuid();
            var idOv = Guid.NewGuid();
            const string sharedBaseRecipe = "shared-upstream-base-recipe";
            const string ovRecipe = "shared-overlay-recipe";

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "comp-sheet-cache.json"));
            var outDir = Path.Combine(_tempDir, "out");
            Directory.CreateDirectory(outDir);

            var client = new RecordingImportClient(
                outDir,
                new Dictionary<Guid, string> { [idA] = pathA, [idB] = pathB, [idOv] = pathOv });

            // 1) Cache Composite & ContactSheet using artifact B sharing sharedBaseRecipe
            var tokB = new MediaToken(MediaKind.Image, sharedBaseRecipe, ArtifactId: idB, Role: "image", FilePath: pathB);
            var tokOv = new MediaToken(MediaKind.Image, ovRecipe, ArtifactId: idOv, Role: "image", FilePath: pathOv);

            var comp = new CompositeComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            comp.CreateAttributes();
            var compDaB = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new ImageTokenGoo(tokB),
                [1] = new ImageTokenGoo(tokOv),
                [3] = "Normal",
                [4] = 1.0,
                [5] = "Cover",
                [6] = false,
                [7] = false,
            });
            comp.RunTestSolvePass(new[] { compDaB });
            await comp.ExecuteNodeAsync(CancellationToken.None);

            var cachedCompIdB = comp.PendingOutputRecipeHashes.Count > 0 ? Guid.Empty : Guid.Empty;
            var compDaB2 = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new ImageTokenGoo(tokB),
                [1] = new ImageTokenGoo(tokOv),
                [3] = "Normal",
                [4] = 1.0,
                [5] = "Cover",
                [6] = false,
                [7] = false,
            });
            comp.RunTestSolvePass(new[] { compDaB2 });
            var compTokenB = Assert.IsType<ImageTokenGoo>(compDaB2.Outputs[0]).Value!;
            cachedCompIdB = compTokenB.ArtifactId!.Value;

            // Now feed stripped frozen token A (ArtifactId=idA, SAME upstream recipe hash & role!)
            var tokA = new MediaToken(MediaKind.Image, sharedBaseRecipe, ArtifactId: idA, Role: "image");
            var compDaA = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new ImageTokenGoo(tokA),
                [1] = new ImageTokenGoo(tokOv),
                [3] = "Normal",
                [4] = 1.0,
                [5] = "Cover",
                [6] = false,
                [7] = false,
            });
            comp.RunTestSolvePass(new[] { compDaA });
            var compPlannedA = Assert.IsType<ImageTokenGoo>(compDaA.Outputs[0]).Value!;
            Assert.Null(compPlannedA.ArtifactId); // Must NOT reuse B's cached ArtifactId!
            await comp.ExecuteNodeAsync(CancellationToken.None);

            var compDaA2 = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new ImageTokenGoo(tokA),
                [1] = new ImageTokenGoo(tokOv),
                [3] = "Normal",
                [4] = 1.0,
                [5] = "Cover",
                [6] = false,
                [7] = false,
            });
            comp.RunTestSolvePass(new[] { compDaA2 });
            var compResultA = Assert.IsType<ImageTokenGoo>(compDaA2.Outputs[0]).Value!;
            Assert.NotEqual(cachedCompIdB, compResultA.ArtifactId);
            using (var bmpA = ImageCodecHelper.DecodeFileTo32bppArgbBitmap(compResultA.FilePath!))
            {
                var px = bmpA.GetPixel(4, 4);
                Assert.True(px.R > 200 && px.B < 50, $"Expected Red from artifact A, got ({px.R},{px.G},{px.B})");
            }

            // 2) Same check for ContactSheetComponent
            var sheet = new ContactSheetComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            sheet.CreateAttributes();
            var sheetDaB = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new[] { new ImageTokenGoo(tokB) },
                [1] = 1,
                [3] = 4,
                [4] = 64,
                [5] = false,
                [6] = false,
            });
            sheet.RunTestSolvePass(new[] { sheetDaB });
            await sheet.ExecuteNodeAsync(CancellationToken.None);

            var sheetDaB2 = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new[] { new ImageTokenGoo(tokB) },
                [1] = 1,
                [3] = 4,
                [4] = 64,
                [5] = false,
                [6] = false,
            });
            sheet.RunTestSolvePass(new[] { sheetDaB2 });
            var sheetIdB = Assert.IsType<ImageTokenGoo>(sheetDaB2.Outputs[0]).Value!.ArtifactId!.Value;

            var sheetDaA = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new[] { new ImageTokenGoo(tokA) },
                [1] = 1,
                [3] = 4,
                [4] = 64,
                [5] = false,
                [6] = false,
            });
            sheet.RunTestSolvePass(new[] { sheetDaA });
            Assert.Null(Assert.IsType<ImageTokenGoo>(sheetDaA.Outputs[0]).Value!.ArtifactId);
            await sheet.ExecuteNodeAsync(CancellationToken.None);

            var sheetDaA2 = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new[] { new ImageTokenGoo(tokA) },
                [1] = 1,
                [3] = 4,
                [4] = 64,
                [5] = false,
                [6] = false,
            });
            sheet.RunTestSolvePass(new[] { sheetDaA2 });
            var sheetResultA = Assert.IsType<ImageTokenGoo>(sheetDaA2.Outputs[0]).Value!;
            Assert.NotEqual(sheetIdB, sheetResultA.ArtifactId);
            using (var sheetBmpA = ImageCodecHelper.DecodeFileTo32bppArgbBitmap(sheetResultA.FilePath!))
            {
                var px = sheetBmpA.GetPixel(sheetBmpA.Width / 2, sheetBmpA.Height / 2);
                Assert.True(px.R > 200 && px.B < 50, $"Expected Red from artifact A in sheet, got ({px.R},{px.G},{px.B})");
            }
        }

        [Fact]
        public async Task ConnectedCompositeToContactSheet_SwitchingFrozenInputNeverReusesStaleSheet()
        {
            var pathA = Path.Combine(_tempDir, "chain_redA.png");
            var pathB = Path.Combine(_tempDir, "chain_blueB.png");
            var pathOv = Path.Combine(_tempDir, "chain_ov.png");
            CreateSolidPng(pathA, 8, 8, Color.FromArgb(255, 240, 20, 20));
            CreateSolidPng(pathB, 8, 8, Color.FromArgb(255, 20, 20, 240));
            CreateSolidPng(pathOv, 8, 8, Color.FromArgb(0, 0, 0, 0));

            var idA = Guid.NewGuid();
            var idB = Guid.NewGuid();
            var idOv = Guid.NewGuid();
            const string sharedBaseRecipe = "chain-shared-base-recipe";
            const string ovRecipe = "chain-ov-recipe";

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "connected-chain-cache.json"));
            var outDir = Path.Combine(_tempDir, "connected-out");
            Directory.CreateDirectory(outDir);

            var recordedParents = new List<(Guid ArtifactId, Guid[] Parents)>();
            var innerClient = new RecordingImportClient(
                outDir,
                new Dictionary<Guid, string> { [idA] = pathA, [idB] = pathB, [idOv] = pathOv });
            var trackingClient = new LineageTrackingMediaClient(innerClient, recordedParents);

            var tokB = new MediaToken(MediaKind.Image, sharedBaseRecipe, ArtifactId: idB, Role: "image", FilePath: pathB);
            var tokA = new MediaToken(MediaKind.Image, sharedBaseRecipe, ArtifactId: idA, Role: "image");
            var tokOv = new MediaToken(MediaKind.Image, ovRecipe, ArtifactId: idOv, Role: "image", FilePath: pathOv);

            var comp = new CompositeComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = trackingClient,
                TestUiDispatcherOverride = a => a(),
            };
            comp.CreateAttributes();

            var sheet = new ContactSheetComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = trackingClient,
                TestUiDispatcherOverride = a => a(),
            };
            sheet.CreateAttributes();

            ListDataAccess SolveComposite(MediaToken baseTok)
            {
                var da = new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new ImageTokenGoo(baseTok),
                    [1] = new ImageTokenGoo(tokOv),
                    [3] = "Normal",
                    [4] = 1.0,
                    [5] = "Cover",
                    [6] = false,
                    [7] = false,
                });
                comp.RunTestSolvePass(new[] { da });
                return da;
            }

            ListDataAccess SolveSheet(MediaToken compOutToken)
            {
                var da = new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new[] { new ImageTokenGoo(compOutToken) },
                    [1] = 1,
                    [3] = 4,
                    [4] = 64,
                    [5] = false,
                    [6] = false,
                });
                sheet.RunTestSolvePass(new[] { da });
                return da;
            }

            // 1) Materialize B -> Composite -> Contact Sheet
            SolveComposite(tokB);
            await comp.ExecuteNodeAsync(CancellationToken.None);
            var compMatB = Assert.IsType<ImageTokenGoo>(SolveComposite(tokB).Outputs[0]).Value!;
            Assert.NotNull(compMatB.ArtifactId);

            SolveSheet(compMatB);
            await sheet.ExecuteNodeAsync(CancellationToken.None);
            var sheetMatB = Assert.IsType<ImageTokenGoo>(SolveSheet(compMatB).Outputs[0]).Value!;
            var sheetIdB = sheetMatB.ArtifactId!.Value;

            // 2) Switch upstream from B to frozen A (same sharedBaseRecipe), solve Composite -> planned output into ContactSheet
            var compPlanADa = SolveComposite(tokA);
            var compPlannedA = Assert.IsType<ImageTokenGoo>(compPlanADa.Outputs[0]).Value!;
            Assert.Null(compPlannedA.ArtifactId);
            Assert.False(string.IsNullOrWhiteSpace(compPlannedA.ExpectedCacheKey));
            Assert.Single(comp.PendingOutputRecipeHashes);

            var sheetPlanADa = SolveSheet(compPlannedA);
            var sheetPlannedA = Assert.IsType<ImageTokenGoo>(sheetPlanADa.Outputs[0]).Value!;
            Assert.Null(sheetPlannedA.ArtifactId);
            Assert.NotEqual(sheetIdB, sheetPlannedA.ArtifactId);
            Assert.True(sheet.HasStaleOrUncachedWork);
            Assert.Single(sheet.PendingOutputRecipeHashes);

            // 3) Run cascade in order (Composite then ContactSheet) without intermediate solve
            await comp.ExecuteNodeAsync(CancellationToken.None);
            await sheet.ExecuteNodeAsync(CancellationToken.None);

            // 4) Re-solve chain -> ContactSheet must emit new Red artifact descended from compA (not B)
            var compMatA = Assert.IsType<ImageTokenGoo>(SolveComposite(tokA).Outputs[0]).Value!;
            Assert.NotNull(compMatA.ArtifactId);
            Assert.NotEqual(compMatB.ArtifactId, compMatA.ArtifactId);

            var sheetMatA = Assert.IsType<ImageTokenGoo>(SolveSheet(compMatA).Outputs[0]).Value!;
            Assert.NotNull(sheetMatA.ArtifactId);
            Assert.NotEqual(sheetIdB, sheetMatA.ArtifactId);
            Assert.False(sheet.HasStaleOrUncachedWork);

            using (var sheetBmp = ImageCodecHelper.DecodeFileTo32bppArgbBitmap(sheetMatA.FilePath!))
            {
                var px = sheetBmp.GetPixel(sheetBmp.Width / 2, sheetBmp.Height / 2);
                Assert.True(px.R > 200 && px.B < 50, $"Expected Red from A through Composite->ContactSheet, got ({px.R},{px.G},{px.B})");
            }

            var sheetRecord = recordedParents.Last(r => r.ArtifactId == sheetMatA.ArtifactId!.Value);
            Assert.Contains(compMatA.ArtifactId!.Value, sheetRecord.Parents);
            Assert.DoesNotContain(compMatB.ArtifactId!.Value, sheetRecord.Parents);
        }

        [Fact]
        public void ImageCodecHelper_ScaledDecode_DoesNotFallbackToFullDecodeOnOutOfMemory()
        {
            var smallPath = Path.Combine(_tempDir, "oom_source.png");
            CreateSolidPng(smallPath, 16, 16, Color.Green);
            var bytes = File.ReadAllBytes(smallPath);

            bool fullDecoderInvoked = false;
            Assert.Throws<OutOfMemoryException>(() =>
                ImageCodecHelper.DecodeScaledTo32bppArgbBitmap(
                    bytes,
                    maxEdge: 512,
                    hintExtension: ".png",
                    wicDecoderOverride: (_, _, _) => throw new OutOfMemoryException("simulated WIC OOM"),
                    fullDecoderOverride: (_, _) =>
                    {
                        fullDecoderInvoked = true;
                        throw new InvalidOperationException("Full decoder must not be called on OOM.");
                    }));

            Assert.False(fullDecoderInvoked);
        }

        [Fact]
        public void ImageCodecHelper_FileThumbnail_PreservesOomAndBoundsRecoverableComFallback()
        {
            var smallPath = Path.Combine(_tempDir, "thumb_small.png");
            CreateSolidPng(smallPath, 32, 16, Color.FromArgb(255, 220, 40, 40));

            // 1) File metadata probe OOM must propagate directly (never fall back to GDI+ Image.FromStream)
            Assert.Throws<OutOfMemoryException>(() =>
                ImageCodecHelper.DecodeScaledFileTo32bppArgbBitmap(
                    smallPath,
                    maxEdge: 16,
                    wicProbeOverride: _ => throw new System.Runtime.InteropServices.COMException("E_OUTOFMEMORY", unchecked((int)0x8007000E)),
                    wicDecoderOverride: null));

            // 2) Scaled decode E_OUTOFMEMORY must propagate OutOfMemoryException without GDI+ full decode
            bool oomFallbackCalled = false;
            Assert.Throws<OutOfMemoryException>(() =>
                ImageCodecHelper.DecodeScaledFileTo32bppArgbBitmap(
                    smallPath,
                    maxEdge: 16,
                    wicProbeOverride: null,
                    wicDecoderOverride: (_, _, _) => throw new System.Runtime.InteropServices.COMException("E_OUTOFMEMORY", unchecked((int)0x8007000E)),
                    fullDecoderOverride: (_, _) =>
                    {
                        oomFallbackCalled = true;
                        throw new InvalidOperationException("Full decoder must not run on OOM.");
                    }));
            Assert.False(oomFallbackCalled);

            // 3) Recoverable non-OOM COMException on <=16MP PNG invokes bounded GDI+ fallback and downscales
            using (var scaled = ImageCodecHelper.DecodeScaledFileTo32bppArgbBitmap(
                smallPath,
                maxEdge: 16,
                wicProbeOverride: null,
                wicDecoderOverride: (_, _, _) => throw new System.Runtime.InteropServices.COMException("Transient WIC scaler failure", unchecked((int)0x88982F60))))
            {
                Assert.Equal(16, scaled.Width);
                Assert.Equal(8, scaled.Height);
                var px = scaled.GetPixel(8, 4);
                Assert.True(px.R > 200 && px.B < 60);
            }

            // 4) Recoverable non-OOM COMException on >16MP PNG (4097x4097 = 16,785,409 px) refuses fallback
            var over16MpPath = Path.Combine(_tempDir, "thumb_over16mp.png");
            File.WriteAllBytes(over16MpPath, CreateValidOversized1BitPng(4097, 4097));
            bool hugeFallbackCalled = false;
            Assert.Throws<InvalidOperationException>(() =>
                ImageCodecHelper.DecodeScaledFileTo32bppArgbBitmap(
                    over16MpPath,
                    maxEdge: 256,
                    wicProbeOverride: null,
                    wicDecoderOverride: (_, _, _) => throw new System.Runtime.InteropServices.COMException("Transient WIC scaler failure", unchecked((int)0x88982F60)),
                    fullDecoderOverride: (_, _) =>
                    {
                        hugeFallbackCalled = true;
                        throw new InvalidOperationException("Fallback must refuse >16MP image.");
                    }));
            Assert.False(hugeFallbackCalled);
        }

        [Fact]
        public async Task ImageAndVideoGenerate_SwitchingUpstreamComposite_NeverReusesStaleGeneratedArtifact()
        {
            var pathA = Path.Combine(_tempDir, "gen_redA.png");
            var pathB = Path.Combine(_tempDir, "gen_blueB.png");
            var pathOv = Path.Combine(_tempDir, "gen_ov.png");
            CreateSolidPng(pathA, 8, 8, Color.FromArgb(255, 240, 20, 20));
            CreateSolidPng(pathB, 8, 8, Color.FromArgb(255, 20, 20, 240));
            CreateSolidPng(pathOv, 8, 8, Color.FromArgb(0, 0, 0, 0));

            var idA = Guid.NewGuid();
            var idB = Guid.NewGuid();
            var idOv = Guid.NewGuid();
            const string sharedBaseRecipe = "gen-shared-base";
            const string ovRecipe = "gen-ov";

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "gen-chain-cache.json"));
            var outDir = Path.Combine(_tempDir, "gen-out");
            Directory.CreateDirectory(outDir);

            var client = new RecordingGenerativeClient(
                outDir,
                new Dictionary<Guid, string> { [idA] = pathA, [idB] = pathB, [idOv] = pathOv });

            var tokB = new MediaToken(MediaKind.Image, sharedBaseRecipe, ArtifactId: idB, Role: "image", FilePath: pathB);
            var tokA = new MediaToken(MediaKind.Image, sharedBaseRecipe, ArtifactId: idA, Role: "image");
            var tokOv = new MediaToken(MediaKind.Image, ovRecipe, ArtifactId: idOv, Role: "image", FilePath: pathOv);

            var comp = new CompositeComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            comp.CreateAttributes();

            ListDataAccess SolveComposite(MediaToken baseTok)
            {
                var da = new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new ImageTokenGoo(baseTok),
                    [1] = new ImageTokenGoo(tokOv),
                    [3] = "Normal",
                    [4] = 1.0,
                    [5] = "Cover",
                    [6] = false,
                    [7] = false,
                });
                comp.RunTestSolvePass(new[] { da });
                return da;
            }

            // Materialize Composite B & Composite A first so both exist with distinct ArtifactIds and same RecipeHash
            SolveComposite(tokB);
            await comp.ExecuteNodeAsync(CancellationToken.None);
            var compMatB = Assert.IsType<ImageTokenGoo>(SolveComposite(tokB).Outputs[0]).Value!;

            SolveComposite(tokA);
            await comp.ExecuteNodeAsync(CancellationToken.None);
            var compMatA = Assert.IsType<ImageTokenGoo>(SolveComposite(tokA).Outputs[0]).Value!;
            Assert.NotEqual(compMatB.ArtifactId, compMatA.ArtifactId);

            // 1) ImageGenerateComponent: cache B, then switch to A -> must NOT return B's generated artifact
            var imgGen = new ImageGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            imgGen.CreateAttributes();

            ListDataAccess SolveImgGen(MediaToken src)
            {
                var da = new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = "render architectural facade",
                    [1] = "auto",
                    [2] = new[] { new ImageTokenGoo(src) },
                    [7] = false,
                    [8] = false,
                });
                imgGen.RunTestSolvePass(new[] { da });
                return da;
            }

            SolveImgGen(compMatB);
            await imgGen.ExecuteNodeAsync(CancellationToken.None);
            var imgGenB = Assert.IsType<ImageTokenGoo>(SolveImgGen(compMatB).Outputs[0]).Value!;
            Assert.NotNull(imgGenB.ArtifactId);

            var imgGenPlanA = Assert.IsType<ImageTokenGoo>(SolveImgGen(compMatA).Outputs[0]).Value!;
            Assert.Null(imgGenPlanA.ArtifactId);
            Assert.True(imgGen.HasStaleOrUncachedWork);
            await imgGen.ExecuteNodeAsync(CancellationToken.None);

            var imgGenA = Assert.IsType<ImageTokenGoo>(SolveImgGen(compMatA).Outputs[0]).Value!;
            Assert.NotNull(imgGenA.ArtifactId);
            Assert.NotEqual(imgGenB.ArtifactId, imgGenA.ArtifactId);
            Assert.Equal(compMatA.ArtifactId, client.LastImageInputId);

            // 2) VideoGenerateComponent: cache B, then switch to A -> must NOT return B's generated video
            var vidGen = new VideoGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            vidGen.CreateAttributes();

            ListDataAccess SolveVidGen(MediaToken src)
            {
                var da = new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = "camera orbit",
                    [1] = "fal-ai/veo3.1/fast",
                    [2] = new ImageTokenGoo(src),
                    [4] = Array.Empty<IGH_Goo>(),
                    [5] = 4,
                    [6] = "16:9",
                    [7] = "720p",
                    [8] = false,
                    [9] = false,
                });
                vidGen.RunTestSolvePass(new[] { da });
                return da;
            }

            SolveVidGen(compMatB);
            await vidGen.ExecuteNodeAsync(CancellationToken.None);
            var vidGenB = Assert.IsType<VideoTokenGoo>(SolveVidGen(compMatB).Outputs[0]).Value!;
            Assert.NotNull(vidGenB.ArtifactId);

            var vidGenPlanA = Assert.IsType<VideoTokenGoo>(SolveVidGen(compMatA).Outputs[0]).Value!;
            Assert.Null(vidGenPlanA.ArtifactId);
            Assert.True(vidGen.HasStaleOrUncachedWork);
            await vidGen.ExecuteNodeAsync(CancellationToken.None);

            var vidGenA = Assert.IsType<VideoTokenGoo>(SolveVidGen(compMatA).Outputs[0]).Value!;
            Assert.NotNull(vidGenA.ArtifactId);
            Assert.NotEqual(vidGenB.ArtifactId, vidGenA.ArtifactId);
            Assert.Equal(compMatA.ArtifactId, client.LastVideoStartId);
        }

        [Theory]
        [InlineData(true, 9, 4)]
        [InlineData(false, 10, 5)]
        [InlineData(false, 12, 5)]
        public void GenerationComponents_ReopenExistingPinsAndFrozenArtifacts(bool image, int inputs, int outputs)
        {
            MediaComponentBase Create() => image ? new ImageGenerateComponent() : new VideoGenerateComponent();
            var legacy = Create();
            foreach (var param in legacy.Params.Input.Skip(inputs).ToArray()) legacy.Params.UnregisterInputParameter(param);
            foreach (var param in legacy.Params.Output.Skip(outputs).ToArray()) legacy.Params.UnregisterOutputParameter(param);
            var frozen = new MediaToken(image ? MediaKind.Image : MediaKind.Video, "saved", Guid.NewGuid());
            legacy.RestoreUpgradeBaseState(true, new[] { frozen }, null, null);
            var archive = new GH_IO.Serialization.GH_LooseChunk("Legacy");
            Assert.True(legacy.Write(archive));

            var reopened = Create();
            Assert.True(reopened.Read(archive));
            Assert.Equal(legacy.Params.Input.Select(p => p.InstanceGuid), reopened.Params.Input.Take(inputs).Select(p => p.InstanceGuid));
            Assert.Equal(legacy.Params.Output.Select(p => p.InstanceGuid), reopened.Params.Output.Take(outputs).Select(p => p.InstanceGuid));
            Assert.Equal(image ? 11 : 13, reopened.Params.Input.Count);
            if (!image) Assert.Equal("VertexPeople", reopened.Params.Input[12].Name);
            Assert.True(reopened.IsFrozen);
            Assert.Equal(frozen.ArtifactId, Assert.Single(reopened.CaptureBaseUpgradeState().FrozenTokensSnapshot)!.ArtifactId);
        }

        [Fact]
        public void NanoBanana3_OptionalGuidanceAndTransparencyAffectRecipesWithoutRunningOnOpen()
        {
            var client = new RecordingGenerativeClient(_tempDir, new());
            var component = new ImageGenerateComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(Path.Combine(_tempDir, "cache.json")),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            component.CreateAttributes();
            Assert.Equal("Run", component.Params.Input[7].Name);
            Assert.Equal("Freeze", component.Params.Input[8].Name);
            var source = new ImageTokenGoo(new MediaToken(MediaKind.Image, "planned-input"));
            string Solve(string prompt, bool transparent = false, int? layers = null, int? seed = null, string? model = null)
            {
                var da = new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = prompt, [1] = model ?? (layers.HasValue ? "nano-banana-3-layer-decomposition" : "nano-banana-3"),
                    [6] = seed,
                    [2] = new[] { source }, [7] = true, [9] = transparent, [10] = layers,
                });
                component.RunTestSolvePass(new[] { da });
                if (layers.HasValue)
                {
                    var tokens = Assert.IsAssignableFrom<IEnumerable<ImageTokenGoo>>(da.Outputs[4]);
                    Assert.Equal(layers.Value, tokens.Count());
                    Assert.Equal("image", tokens.First().Value.Role);
                    Assert.Equal($"layer_{layers.Value - 1}", tokens.Last().Value.Role);
                }
                return Assert.IsType<ImageTokenGoo>(da.Outputs[0]).Value.RecipeHash;
            }

            var unprompted = Solve("", layers: 3);
            Assert.NotEqual(unprompted, Solve("Separate foliage", layers: 3));
            Assert.NotEqual(unprompted, Solve("", layers: 4));
            Assert.NotEqual(Solve("Chair"), Solve("Chair", transparent: true));
            Assert.NotEqual(Solve("Chair", seed: 1), Solve("Chair", seed: 2));
            Assert.NotEqual(Solve("", layers: 3, seed: 1), Solve("", layers: 3, seed: 2));
            Assert.NotEqual(Solve("Chair", seed: 1, model: "google/nano-banana-3"),
                Solve("Chair", seed: 2, model: "google/nano-banana-3"));
            Assert.Empty(client.StartedImagePrompts);
        }

        [Fact]
        public async Task VertexVeo_KeepsPolicyInRecipeAndExecutionAndCountsUnpricedWork()
        {
            var client = new RecordingGenerativeClient(_tempDir, new()) { VideoEstimate = null };
            var component = new VideoGenerateComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(Path.Combine(_tempDir, "cache.json")),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            component.CreateAttributes();
            ListDataAccess Solve(string? people, string resolution = "720p")
            {
                var da = new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = "Camera glide", [1] = "vertex_ai/veo-3.1-fast-generate-001",
                    [5] = 8, [7] = resolution, [12] = people
                });
                component.RunTestSolvePass(new[] { da });
                return da;
            }

            Assert.Contains("VertexPeople", Assert.IsType<string>(Solve("allow_all").Outputs[4]));
            Assert.Contains("720p or 1080p", Assert.IsType<string>(Solve("disallow", "4k").Outputs[4]));
            var standard = Assert.IsType<VideoTokenGoo>(Solve(null).Outputs[0]).Value!.RecipeHash;
            Assert.Equal(standard, Assert.IsType<VideoTokenGoo>(Solve("allow_adult").Outputs[0]).Value!.RecipeHash);
            var restricted = Solve("disallow");
            Assert.NotEqual(standard, Assert.IsType<VideoTokenGoo>(restricted.Outputs[0]).Value!.RecipeHash);
            Assert.Contains("Google Cloud project", Assert.IsType<string>(restricted.Outputs[4]));
            Assert.Null(component.EstimatedPendingCostUsd);
            var plan = component.CaptureScopedExecutionPlan(null);
            Assert.Equal(1, plan.UnknownCostItems);
            Assert.Empty(client.StartedVideoPrompts);
            await plan.ExecuteSnapshotAsync(CancellationToken.None);
            Assert.Equal("disallow", client.LastVideoRequest!.PersonGeneration);
            Assert.Null(client.LastVideoRequest.MaxEstimatedCostUsd);
        }

        [Fact]
        public async Task Omni_EditUsesVideoTokenAndRejectsRepricingBeforeSubmission()
        {
            var client = new RecordingGenerativeClient(_tempDir, new());
            var component = new VideoGenerateComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(Path.Combine(_tempDir, "cache.json")),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            component.CreateAttributes();
            Assert.Equal("Run", component.Params.Input[8].Name);
            Assert.Equal("Freeze", component.Params.Input[9].Name);
            var clip = new VideoTokenGoo();
            Assert.True(clip.CastFrom(Guid.NewGuid().ToString("D")));
            Assert.Equal("video", clip.Value.Role);
            clip.Value = clip.Value with { FilePath = Path.Combine(_tempDir, "source.mp4") };
            var da = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = "Change to dusk", [1] = "omni", [8] = true, [10] = "edit", [11] = clip,
            });
            component.RunTestSolvePass(new[] { da });
            Assert.True(SpinWait.SpinUntil(() => component.EstimatedPendingCostUsd.HasValue, TimeSpan.FromSeconds(5)));
            var plan = component.CaptureScopedExecutionPlan(null);
            Assert.Equal(.10m, plan.EstimatedCostUsd);
            client.VideoEstimate = .25m;
            await Assert.ThrowsAsync<RookMediaClientException>(() => plan.ExecuteSnapshotAsync(CancellationToken.None));
            Assert.Empty(client.StartedVideoPrompts);
            await component.ExecuteNodeAsync(CancellationToken.None);
            Assert.Single(client.StartedVideoPrompts);
            Assert.Equal(clip.Value.ArtifactId, client.LastVideoStartId);
        }

        [Fact]
        public async Task CascadeTraversal_WalksThroughMediaPreview_AndDisambiguatesStreamFilterBranches()
        {
            var pathA = Path.Combine(_tempDir, "pass_redA.png");
            var pathB = Path.Combine(_tempDir, "pass_blueB.png");
            var pathOv = Path.Combine(_tempDir, "pass_ov.png");
            CreateSolidPng(pathA, 8, 8, Color.FromArgb(255, 240, 20, 20));
            CreateSolidPng(pathB, 8, 8, Color.FromArgb(255, 20, 20, 240));
            CreateSolidPng(pathOv, 8, 8, Color.FromArgb(0, 0, 0, 0));

            var idA = Guid.NewGuid();
            var idB = Guid.NewGuid();
            var idOv = Guid.NewGuid();
            const string sharedBase = "pass-shared-base";

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "pass-cache.json"));
            var outDir = Path.Combine(_tempDir, "pass-out");
            Directory.CreateDirectory(outDir);
            var client = new RecordingImportClient(
                outDir,
                new Dictionary<Guid, string> { [idA] = pathA, [idB] = pathB, [idOv] = pathOv });

            var compA = new CompositeComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };
            var compB = new CompositeComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };
            var preview = new MediaPreviewComponent { TestCacheStoreOverride = cache, TestUiDispatcherOverride = a => a() };
            var filterMux = new Grasshopper.Kernel.Parameters.Param_GenericObject();
            var sheet = new ContactSheetComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };

            compA.CreateAttributes();
            compB.CreateAttributes();
            preview.CreateAttributes();
            filterMux.CreateAttributes();
            sheet.CreateAttributes();

            // Simulate StreamFilter output param sourcing BOTH compA and compB -> MediaPreview -> ContactSheet
            filterMux.AddSource(compA.Params.Output[0]);
            filterMux.AddSource(compB.Params.Output[0]);
            preview.Params.Input[0].AddSource(filterMux);
            sheet.Params.Input[0].AddSource(preview.Params.Output[0]);

            var tokA = new MediaToken(MediaKind.Image, sharedBase, ArtifactId: idA, Role: "image", FilePath: pathA);
            var tokB = new MediaToken(MediaKind.Image, sharedBase, ArtifactId: idB, Role: "image", FilePath: pathB);
            var tokOv = new MediaToken(MediaKind.Image, "ov-r", ArtifactId: idOv, Role: "image", FilePath: pathOv);

            compA.RunTestSolvePass(new[] { new ListDataAccess(new Dictionary<int, object?> { [0] = new ImageTokenGoo(tokA), [1] = new ImageTokenGoo(tokOv), [3] = "Normal", [4] = 1.0, [5] = "Cover", [6] = false, [7] = false }) });
            compB.RunTestSolvePass(new[] { new ListDataAccess(new Dictionary<int, object?> { [0] = new ImageTokenGoo(tokB), [1] = new ImageTokenGoo(tokOv), [3] = "Normal", [4] = 1.0, [5] = "Cover", [6] = false, [7] = false }) });

            // compA and compB share identical raw RecipeHash but have different ExpectedCacheKeys
            var daCompA = new ListDataAccess(new Dictionary<int, object?> { [0] = new ImageTokenGoo(tokA), [1] = new ImageTokenGoo(tokOv), [3] = "Normal", [4] = 1.0, [5] = "Cover", [6] = false, [7] = false });
            compA.RunTestSolvePass(new[] { daCompA });
            var plannedA = Assert.IsType<ImageTokenGoo>(daCompA.Outputs[0]).Value!;

            // StreamFilter selected compA only and passed it through MediaPreview into ContactSheet
            var daPreview = new ListDataAccess(new Dictionary<int, object?> { [0] = new[] { new ImageTokenGoo(plannedA) } });
            preview.RunTestSolvePass(new[] { daPreview });

            var daSheet = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new[] { new ImageTokenGoo(plannedA) },
                [1] = 1, [3] = 4, [4] = 64, [5] = false, [6] = false,
            });
            sheet.RunTestSolvePass(new[] { daSheet });

            var plan = UpstreamCascadePlanner.BuildPlan(sheet);
            Assert.Contains(compA, plan.ExecutionOrder);
            Assert.Contains(sheet, plan.ExecutionOrder);
            Assert.DoesNotContain(compB, plan.ExecutionOrder);
            Assert.DoesNotContain(preview, plan.ExecutionOrder);

            // Execute compA and verify MediaPreview preserves plannedA.RecipeHash when hydrating cached token
            await compA.ExecuteNodeAsync(CancellationToken.None);
            var previewAfterDa = new ListDataAccess(new Dictionary<int, object?> { [0] = new[] { new ImageTokenGoo(plannedA) } });
            preview.RunTestSolvePass(new[] { previewAfterDa });
            var hydratedList = Assert.IsAssignableFrom<IReadOnlyList<MediaTokenGoo>>(previewAfterDa.Outputs[0]);
            Assert.Single(hydratedList);
            Assert.True(hydratedList[0].Value!.IsMaterialized);
            Assert.Equal(plannedA.RecipeHash, hydratedList[0].Value!.RecipeHash);
            Assert.Null(hydratedList[0].Value!.ExpectedCacheKey);
        }

        [Fact]
        public void ImageCodecHelper_CreateStreamOnHGlobal_EOutOfMemoryThrowsWithoutFallback()
        {
            var imgPath = Path.Combine(_tempDir, "hglobal_oom.png");
            CreateSolidPng(imgPath, 8, 8, Color.Navy);
            var bytes = File.ReadAllBytes(imgPath);
            const int eOutOfMemory = unchecked((int)0x8007000E);

            Assert.Throws<OutOfMemoryException>(() =>
                ImageCodecHelper.ReadDimensionsAndValidatePixelBudget(
                    bytes,
                    ".png",
                    streamHrOverride: () => eOutOfMemory));

            bool fullFallbackCalled = false;
            Assert.Throws<OutOfMemoryException>(() =>
                ImageCodecHelper.DecodeScaledTo32bppArgbBitmap(
                    bytes,
                    maxEdge: 16,
                    hintExtension: ".png",
                    wicDecoderOverride: null,
                    fullDecoderOverride: (_, _) =>
                    {
                        fullFallbackCalled = true;
                        throw new InvalidOperationException("Fallback must not run on E_OUTOFMEMORY.");
                    },
                    streamHrOverride: () => eOutOfMemory));
            Assert.False(fullFallbackCalled);
        }

        [Fact]
        public async Task DeletedUpstreamFile_TransientProvisionalAliasDoesNotBypassStaleIntermediateNode()
        {
            var pathA1 = Path.Combine(_tempDir, "alias_a1.png");
            var pathOv = Path.Combine(_tempDir, "alias_ov.png");
            CreateSolidPng(pathA1, 8, 8, Color.FromArgb(255, 20, 20, 240));
            CreateSolidPng(pathOv, 8, 8, Color.FromArgb(0, 0, 0, 0));

            var idOv = Guid.NewGuid();
            const string aHash = "planned-node-a-recipe";
            const string ovHash = "planned-node-ov-recipe";

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "transient-alias-cache.json"));
            var outDir = Path.Combine(_tempDir, "alias-out");
            Directory.CreateDirectory(outDir);
            var client = new RecordingImportClient(outDir, new Dictionary<Guid, string> { [idOv] = pathOv });

            var comp = new CompositeComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };
            var sheet = new ContactSheetComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };
            comp.CreateAttributes();
            sheet.CreateAttributes();

            // 1) Initial planned A -> B (Composite) -> C (ContactSheet) cascade
            var plannedA = new MediaToken(MediaKind.Image, aHash, Role: "image", FilePath: pathA1);
            var tokOv = new MediaToken(MediaKind.Image, ovHash, ArtifactId: idOv, Role: "image", FilePath: pathOv);

            var compPlanDa = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new ImageTokenGoo(plannedA),
                [1] = new ImageTokenGoo(tokOv),
                [3] = "Normal",
                [4] = 1.0,
                [5] = "Cover",
                [6] = false,
                [7] = false,
            });
            comp.RunTestSolvePass(new[] { compPlanDa });
            var plannedB = Assert.IsType<ImageTokenGoo>(compPlanDa.Outputs[0]).Value!;

            var sheetPlanDa = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new[] { new ImageTokenGoo(plannedB) },
                [1] = 1,
                [3] = 4,
                [4] = 64,
                [5] = false,
                [6] = false,
            });
            sheet.RunTestSolvePass(new[] { sheetPlanDa });

            // Materialize A, run B, then run C (stores transient alias for plannedB.ExpectedCacheKey)
            var envA1 = await client.ImportImageArtifactAsync(File.ReadAllBytes(pathA1), kind: "imported_image", role: "image");
            cache.Put(aHash, MediaToken.FromArtifactEnvelope(envA1, MediaKind.Image, aHash, primaryRole: "image"));
            await comp.ExecuteNodeAsync(CancellationToken.None);
            await sheet.ExecuteNodeAsync(CancellationToken.None);
            cache.ClearTransientAliases();

            // 2) Delete A1's backing file so A becomes uncached and emits plannedA again while B & C remain in cache
            File.Delete(envA1.FilePath!);
            File.Delete(pathA1);
            Assert.False(cache.TryGet(aHash, out _));

            var compPlanDa2 = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new ImageTokenGoo(new MediaToken(MediaKind.Image, aHash, Role: "image")),
                [1] = new ImageTokenGoo(tokOv),
                [3] = "Normal",
                [4] = 1.0,
                [5] = "Cover",
                [6] = false,
                [7] = false,
            });
            comp.RunTestSolvePass(new[] { compPlanDa2 });
            var plannedB2 = Assert.IsType<ImageTokenGoo>(compPlanDa2.Outputs[0]).Value!;
            Assert.Null(plannedB2.ArtifactId);
            Assert.Equal(plannedB.ExpectedCacheKey, plannedB2.ExpectedCacheKey);

            // C MUST NOT resolve B's old provisional ExpectedCacheKey via persistent CacheStore!
            var sheetPlanDa2 = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new[] { new ImageTokenGoo(plannedB2) },
                [1] = 1,
                [3] = 4,
                [4] = 64,
                [5] = false,
                [6] = false,
            });
            sheet.RunTestSolvePass(new[] { sheetPlanDa2 });
            var sheetOut2 = Assert.IsType<ImageTokenGoo>(sheetPlanDa2.Outputs[0]).Value!;
            Assert.Null(sheetOut2.ArtifactId);
            Assert.True(sheet.HasStaleOrUncachedWork);
        }

        [Fact]
        public void MediaPreview_HydratingMissingEndFrameSidecar_NeverExposesPrimaryVideoMp4()
        {
            var videoPath = Path.Combine(_tempDir, "clip.mp4");
            var posterPath = Path.Combine(_tempDir, "poster.png");
            File.WriteAllBytes(videoPath, new byte[] { 0x00, 0x00, 0x00, 0x18 });
            CreateSolidPng(posterPath, 8, 8, Color.Orange);

            const string vidRecipe = "video-no-endframe-recipe";
            var cachedVideo = new MediaToken(
                MediaKind.Video,
                vidRecipe,
                ArtifactId: Guid.NewGuid(),
                Role: "video",
                ArtifactKind: "generated_video",
                FilePath: videoPath,
                PreviewImagePath: posterPath,
                RolePaths: new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["video"] = videoPath,
                    ["poster"] = posterPath,
                });

            // Direct WithRole on missing sidecar must never retain the primary MP4 path
            var directMissingEnd = cachedVideo.WithRole("end_frame", MediaKind.Image);
            Assert.Null(directMissingEnd.FilePath);
            Assert.Null(directMissingEnd.PreviewImagePath);

            // MediaPreviewComponent hydrating a planned EndFrame input must keep it unmaterialized without .mp4 leakage
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "preview-sidecar-cache.json"));
            cache.Put(vidRecipe, cachedVideo);

            var plannedVideo = new MediaToken(MediaKind.Video, vidRecipe, Role: "video");
            var plannedEndFrame = plannedVideo.WithRole("end_frame", MediaKind.Image);

            var preview = new MediaPreviewComponent { TestCacheStoreOverride = cache, TestUiDispatcherOverride = a => a() };
            preview.CreateAttributes();
            var da = new ListDataAccess(new Dictionary<int, object?> { [0] = new[] { new ImageTokenGoo(plannedEndFrame) } });
            preview.RunTestSolvePass(new[] { da });

            var outList = Assert.IsAssignableFrom<IReadOnlyList<MediaTokenGoo>>(da.Outputs[0]);
            Assert.Single(outList);
            var outTok = outList[0].Value!;
            Assert.False(outTok.IsMaterialized);
            Assert.Null(outTok.FilePath);
            Assert.Null(outTok.PreviewImagePath);
        }

        [Theory]
        [InlineData("fal", "vertex_ai/veo-3.1-fast-generate-001", false)]
        [InlineData("fal", "vertex_ai/veo-3.1-fast-generate-001", true)]
        [InlineData("gemini", "vertex_ai/veo-3.1-fast-generate-001", false)]
        [InlineData("gemini", "fal-ai/wan/v2.7/text-to-video", false)]
        public void MixedVideoList_ShowsBothRoutesBeforeFirstCardRun(string provider, string directModel, bool directFirst)
        {
            bool vertex = RookMediaHttpClient.IsVertexVeo(directModel);
            var client = new RecordingGenerativeClient(_tempDir, new())
            {
                VideoEstimate = vertex ? null : .25m,
                VideoQuote = new MediaEstimateDto(true, 1m, 1m, null, "quote",
                    provider == "fal" ? "google/gemini-omni-flash/v1.2" : "gemini-omni-1.2-flash")
                    { PrimaryProvider = provider }
            };
            // Deliver both background estimates after the initial solve, as on the GH UI thread.
            var solveThread = Environment.CurrentManagedThreadId;
            var previews = new System.Collections.Concurrent.ConcurrentQueue<Action>();
            var component = new VideoGenerateComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(Path.Combine(_tempDir, "mixed.json")),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a =>
                {
                    if (Environment.CurrentManagedThreadId == solveThread) a();
                    else previews.Enqueue(a);
                },
                TestConfirmVideoOverride = _ => throw new InvalidOperationException("Provider was already shown")
            };
            component.CreateAttributes();
            ListDataAccess Item(string model) => new(new Dictionary<int, object?> { [0] = "Dusk", [1] = model });
            var omni = Item("omni");
            var direct = Item(directModel);
            component.RunTestSolvePass(directFirst ? new[] { direct, omni } : new[] { omni, direct });
            Assert.True(SpinWait.SpinUntil(() => previews.Count >= 2, TimeSpan.FromSeconds(5)));
            while (previews.TryDequeue(out var update)) update();
            component.TestUiDispatcherOverride = a => a();
            Assert.Contains(provider == "fal" ? "fal.ai" : "AI Studio", component.RuntimeState.ModelBadge);
            Assert.Contains(vertex ? "Vertex n/a" : "fal.ai", component.RuntimeState.ModelBadge);
            Assert.Equal(vertex ? 1m : 1.25m, component.EstimatedPendingCostUsd);
            Assert.Equal(vertex ? 1 : 0, component.UnknownCostItemCount);
            Assert.Empty(client.StartedVideoPrompts);

            component.OnRunOrCancelClicked();
            Assert.True(SpinWait.SpinUntil(() => component.RuntimeState.Phase == MediaNodePhase.Cached,
                TimeSpan.FromSeconds(5)), component.RuntimeState.StatusText);
            Assert.Equal(2, client.StartedVideoPrompts.Count);
        }

        [Theory]
        [InlineData("vertex_ai/veo-3.1-fast-generate-001", "Stopped locally · Vertex may still bill")]
        [InlineData("fal-ai/veo3.1/fast", "Cancelled")]
        public async Task VideoCancel_ExplainsLocalStopOnlyForSubmittedVertex(string model, string expected)
        {
            var client = new RecordingGenerativeClient(_tempDir, new()) { HoldVideoPolling = true };
            var component = new VideoGenerateComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(Path.Combine(_tempDir, "cancel.json")),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a()
            };
            component.CreateAttributes();
            ListDataAccess Solve()
            {
                var da = new ListDataAccess(new Dictionary<int, object?> { [0] = "Orbit", [1] = model });
                component.RunTestSolvePass(new[] { da });
                return da;
            }

            var initial = Assert.IsType<string>(Solve().Outputs[4]);
            bool vertex = model.StartsWith("vertex_ai/");
            Assert.Equal(vertex, initial.Contains("Cancel stops local monitoring only"));
            using var handle = new CascadeCancellationHandle();
            var plan = component.CaptureScopedExecutionPlan(null);
            var execution = component.ExecuteStepAsync(handle, plan.ExecuteSnapshotAsync, plan.FailureSignature, handle.Token);
            Assert.NotNull(component.GetActiveJobIdSnapshot());
            component.OnRunOrCancelClicked();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(expected, component.RuntimeState.StatusText);
            var refreshed = Assert.IsType<string>(Solve().Outputs[4]);
            if (vertex)
            {
                Assert.Contains(expected, refreshed);
                Assert.Equal(expected, component.RuntimeState.StatusText);
            }
            else Assert.DoesNotContain("Vertex", refreshed);
        }

        [Fact]
        public async Task Omni_StopsOnProviderChangeEvenAtTheSamePriceAndUsesFreshQuoteOnRerun()
        {
            var quote = new MediaEstimateDto(true, 1m, 1m, null, "first", "gemini-omni-1.2-flash")
                { PrimaryProvider = "gemini" };
            var client = new RecordingGenerativeClient(_tempDir, new()) { VideoQuote = quote };
            var component = new VideoGenerateComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(Path.Combine(_tempDir, "plan-cache.json")),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
                TestConfirmVideoOverride = _ => throw new InvalidOperationException("Unexpected confirmation")
            };
            component.CreateAttributes();
            ListDataAccess Solve()
            {
                var da = new ListDataAccess(new Dictionary<int, object?> { [0] = "Dusk", [1] = "omni" });
                component.RunTestSolvePass(new[] { da });
                return da;
            }
            Solve();
            Assert.True(SpinWait.SpinUntil(() => component.EstimatedPendingCostUsd == 1m, TimeSpan.FromSeconds(5)));
            Assert.Contains("Google AI Studio", Assert.IsType<string>(Solve().Outputs[4]));
            var plan = component.CaptureScopedExecutionPlan(null);
            client.VideoQuote = quote with { PrimaryProvider = "fal", Model = "google/gemini-omni-flash/v1.2", EstimateFingerprint = "second" };
            var error = await Assert.ThrowsAsync<RookMediaClientException>(() => plan.ExecuteSnapshotAsync(CancellationToken.None));
            Assert.Contains("Google AI Studio", error.Message);
            Assert.Contains("fal.ai", error.Message);
            Assert.Empty(client.StartedVideoPrompts);

            Assert.Contains("fal.ai", Assert.IsType<string>(Solve().Outputs[4]));
            Assert.Contains("fal.ai", component.RuntimeState.ModelBadge);
            await component.ExecuteNodeAsync(CancellationToken.None);
            Assert.Single(client.StartedVideoPrompts);
            Assert.Equal("second", client.LastVideoRequest!.EstimateFingerprint);
            Assert.Equal(1m, client.LastVideoRequest.MaxEstimatedCostUsd);
        }

        [Fact]
        public async Task Omni_ExplicitProviderMismatchShowsReasonAndCanBeDeclinedBeforeSubmit()
        {
            var client = new RecordingGenerativeClient(_tempDir, new())
            {
                VideoQuote = new MediaEstimateDto(true, 1m, 1m, null, "quote", "google/gemini-omni-flash/v1.2")
                {
                    PrimaryProvider = "fal",
                    RouteNote = "Google AI Studio is unavailable. At most six reference images."
                }
            };
            var notices = new List<string>();
            var component = new VideoGenerateComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(Path.Combine(_tempDir, "route-cache.json")),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
                TestConfirmVideoOverride = note => { notices.Add(note); return false; }
            };
            component.CreateAttributes();
            component.RunTestSolvePass(new[] { new ListDataAccess(new Dictionary<int, object?>
                { [0] = "Dusk", [1] = "gemini-omni-1.2-flash" }) });
            Assert.Empty(notices);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => component.ExecuteNodeAsync(CancellationToken.None));
            var notice = Assert.Single(notices);
            Assert.Contains("fal.ai", notice);
            Assert.Contains("six reference images", notice);
            Assert.Empty(client.StartedVideoPrompts);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Omni_ConfirmsClipNoticeOnlyAtExecutionBeforeSubmit(bool approve)
        {
            var client = new RecordingGenerativeClient(_tempDir, new())
            {
                VideoQuote = new MediaEstimateDto(true, 1m, 1m, null, "quote", "google/gemini-omni-flash/v1.2")
                    { PrimaryProvider = "fal", ClipUploadNote = "Audio adjustment" }
            };
            var notices = new List<string>();
            var component = new VideoGenerateComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(Path.Combine(_tempDir, "clip-cache.json")),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
                TestConfirmVideoOverride = note =>
                {
                    Assert.Empty(client.StartedVideoPrompts);
                    notices.Add(note);
                    return approve;
                }
            };
            component.CreateAttributes();
            component.RunTestSolvePass(new[] { new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = "Dusk", [1] = "omni", [4] = Array.Empty<IGH_Goo>(), [5] = 4,
                [6] = "16:9", [7] = "720p", [8] = false, [9] = false, [10] = "edit",
                [11] = new VideoTokenGoo(new MediaToken(MediaKind.Video, "source-clip", ArtifactId: Guid.NewGuid(),
                    Role: "video", FilePath: Path.Combine(_tempDir, "source.mp4")))
            }) });
            Assert.Empty(notices);
            if (approve)
            {
                await component.ExecuteNodeAsync(CancellationToken.None);
                Assert.Single(client.StartedVideoPrompts);
            }
            else
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => component.ExecuteNodeAsync(CancellationToken.None));
                Assert.Empty(client.StartedVideoPrompts);
            }
            var notice = Assert.Single(notices);
            Assert.Contains("Audio adjustment", notice);
            Assert.Contains("fal.ai", notice);
        }

        private sealed class RecordingGenerativeClient : IRookMediaClient
        {
            private readonly RecordingImportClient _importClient;
            private readonly string _outDir;
            private readonly Dictionary<Guid, string> _generatedPaths = new();
            public Guid? LastImageInputId { get; private set; }
            public Guid? LastVideoStartId { get; private set; }
            public decimal? VideoEstimate { get; set; } = .10m;
            public VideoJobStartRequestDto? LastVideoRequest { get; private set; }
            public MediaEstimateDto? VideoQuote { get; set; }
            public bool HoldVideoPolling { get; set; }
            public List<string> StartedImagePrompts { get; } = new();
            public List<string> StartedVideoPrompts { get; } = new();

            public RecordingGenerativeClient(string outDir, Dictionary<Guid, string> initialArtifacts)
            {
                _outDir = outDir;
                _importClient = new RecordingImportClient(outDir, initialArtifacts);
            }

            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
            {
                if (_generatedPaths.TryGetValue(artifactId, out var genPath))
                {
                    return Task.FromResult(new ArtifactEnvelopeDto(
                        artifactId,
                        "generated_image",
                        genPath,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["image"] = genPath,
                            ["video"] = genPath,
                            ["poster"] = genPath,
                            ["end_frame"] = genPath,
                        },
                        Array.Empty<Guid>(),
                        new Dictionary<string, string?>()));
                }
                return _importClient.GetArtifactAsync(artifactId, ct);
            }

            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(
                byte[] imageBytes,
                string kind = "mask",
                string role = "image",
                IReadOnlyList<Guid>? parentIds = null,
                IReadOnlyDictionary<string, object?>? metadata = null,
                CancellationToken ct = default)
                => _importClient.ImportImageArtifactAsync(imageBytes, kind, role, parentIds, metadata, ct);

            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default)
                => Task.FromResult(new MediaEstimateDto(true, 0.02m, 0.02m, "q", "e", request.Model));

            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default)
            {
                StartedImagePrompts.Add(request.Prompt);
                LastImageInputId = request.InputImage?.ArtifactId;
                var artId = Guid.NewGuid();
                var path = Path.Combine(_outDir, $"{artId:N}.png");
                CreateSolidPng(path, 8, 8, Color.Magenta);
                _generatedPaths[artId] = path;
                return Task.FromResult(new JobSubmitDto(artId, "queued"));
            }

            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobStatusDto(jobId, "complete", 100.0, "ok", jobId, null));

            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobResultDto(jobId, "complete", jobId, new Dictionary<string, string>()));

            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default)
                => Task.FromResult((request.Model is "omni" or "gemini-omni-1.2-flash") && VideoQuote != null ? VideoQuote :
                    new MediaEstimateDto(true, VideoEstimate, VideoEstimate, "vq", "ve", request.Model));

            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default)
            {
                LastVideoRequest = request;
                StartedVideoPrompts.Add(request.Prompt ?? string.Empty);
                LastVideoStartId = request.StartFrame?.ArtifactId;
                var artId = Guid.NewGuid();
                var path = Path.Combine(_outDir, $"{artId:N}.png");
                CreateSolidPng(path, 8, 8, Color.Cyan);
                _generatedPaths[artId] = path;
                return Task.FromResult(new JobSubmitDto(artId, "queued"));
            }

            public async Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default)
            {
                if (HoldVideoPolling) await Task.Delay(Timeout.Infinite, ct);
                return new JobStatusDto(jobId, "complete", 100.0, "ok", jobId, null);
            }

            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobResultDto(jobId, "complete", jobId, new Dictionary<string, string>()));

            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
        }

        private sealed class LineageTrackingMediaClient : IRookMediaClient
        {
            private readonly IRookMediaClient _inner;
            private readonly List<(Guid ArtifactId, Guid[] Parents)> _log;

            public LineageTrackingMediaClient(IRookMediaClient inner, List<(Guid ArtifactId, Guid[] Parents)> log)
            {
                _inner = inner;
                _log = log;
            }

            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
                => _inner.GetArtifactAsync(artifactId, ct);

            public async Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(
                byte[] imageBytes,
                string kind = "mask",
                string role = "image",
                IReadOnlyList<Guid>? parentIds = null,
                IReadOnlyDictionary<string, object?>? metadata = null,
                CancellationToken ct = default)
            {
                var env = await _inner.ImportImageArtifactAsync(imageBytes, kind, role, parentIds, metadata, ct).ConfigureAwait(false);
                _log.Add((env.ArtifactId, env.ParentIds.ToArray()));
                return env;
            }

            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => _inner.CaptureViewportAsync(request, ct);
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => _inner.CaptureDepthAsync(request, ct);
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => _inner.ImportImageFromPathAsync(filePath, kind, metadata, expectedSha256, ct);
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => _inner.ListImageModelsAsync(ct);
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default) => _inner.EstimateImageAsync(request, ct);
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default) => _inner.StartImageJobAsync(request, ct);
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => _inner.GetImageJobStatusAsync(jobId, ct);
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => _inner.GetImageJobResultAsync(jobId, ct);
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => _inner.CancelImageJobAsync(jobId, ct);
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => _inner.ListVideoModelsAsync(ct);
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default) => _inner.EstimateVideoAsync(request, ct);
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default) => _inner.StartVideoJobAsync(request, ct);
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => _inner.GetVideoJobStatusAsync(jobId, ct);
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => _inner.GetVideoJobResultAsync(jobId, ct);
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => _inner.CancelVideoJobAsync(jobId, ct);
        }

        private sealed class RecordingImportClient : IRookMediaClient
        {
            private readonly string _outDir;
            private readonly Dictionary<Guid, string> _artifacts;
            public RecordingImportClient(string outDir, Dictionary<Guid, string> artifacts)
            {
                _outDir = outDir;
                _artifacts = artifacts;
            }

            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
                => Task.FromResult(new ArtifactEnvelopeDto(
                    artifactId,
                    "imported_image",
                    _artifacts[artifactId],
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["image"] = _artifacts[artifactId] },
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?>()));

            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(
                byte[] imageBytes,
                string kind = "mask",
                string role = "image",
                IReadOnlyList<Guid>? parentIds = null,
                IReadOnlyDictionary<string, object?>? metadata = null,
                CancellationToken ct = default)
            {
                var id = Guid.NewGuid();
                var path = Path.Combine(_outDir, $"{id:N}.png");
                File.WriteAllBytes(path, imageBytes);
                _artifacts[id] = path;
                return Task.FromResult(new ArtifactEnvelopeDto(
                    id,
                    kind,
                    path,
                    new Dictionary<string, string>(StringComparer.Ordinal) { [role] = path },
                    parentIds?.ToArray() ?? Array.Empty<Guid>(),
                    new Dictionary<string, string?>()));
            }

            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
        }

        private sealed class ListDataAccess : IGH_DataAccess
        {
            private readonly Dictionary<int, object?> _inputs;
            public Dictionary<int, object?> Outputs { get; } = new();
            public int Iteration => 0;
            public ListDataAccess(Dictionary<int, object?> inputs) => _inputs = inputs;
            public void IncrementIteration() { }
            public void DisableGapLogic() { }
            public void DisableGapLogic(int paramIndex) { }
            public void AbortComponentSolution() { }
            public GH_Path ParameterTargetPath(int paramIndex) => new(0);
            public int ParameterTargetIndex(int paramIndex) => 0;
            public bool GetData<T>(int index, ref T destination)
            {
                if (_inputs.TryGetValue(index, out var val) && val is T typed)
                {
                    destination = typed;
                    return true;
                }
                return false;
            }
            public bool GetData<T>(string name, ref T destination) => false;
            public bool GetDataList<T>(int index, List<T> list)
            {
                if (_inputs.TryGetValue(index, out var val) && val is System.Collections.IEnumerable seq)
                {
                    foreach (var item in seq)
                    {
                        if (item is T typed) list.Add(typed);
                        else if (item == null && default(T) == null) list.Add(default!);
                    }
                    return list.Count > 0;
                }
                return false;
            }
            public bool GetDataList<T>(string name, List<T> list) => false;
            public bool GetDataTree<T>(int index, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool GetDataTree<T>(string name, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool SetData(int paramIndex, object? data) { Outputs[paramIndex] = data; return true; }
            public bool SetData(int paramIndex, object? data, int itemIndexOverride) { Outputs[paramIndex] = data; return true; }
            public bool SetData(string paramName, object? data) => true;
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data) { Outputs[paramIndex] = data; return true; }
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data, int listIndexOverride) { Outputs[paramIndex] = data; return true; }
            public bool SetDataList(string paramName, System.Collections.IEnumerable data) => true;
            public bool SetDataTree(int paramIndex, IGH_DataTree tree) { Outputs[paramIndex] = tree; return true; }
            public bool SetDataTree(int paramIndex, IGH_Structure tree) { Outputs[paramIndex] = tree; return true; }
            public bool BlitData<Q>(int paramIndex, GH_Structure<Q> tree, bool overwrite) where Q : IGH_Goo => true;
            public int Util_CountNullRefs<T>(List<T> L) => 0;
            public int Util_CountNonNullRefs<T>(List<T> L) => L.Count;
            public int Util_FirstNonNullItem<T>(List<T> L) => 0;
            public bool Util_EnsureNonNullCount<T>(List<T> L, int N) => true;
            public List<T> Util_RemoveNullRefs<T>(List<T> L) => L;
        }

        private sealed class MapArtifactClient : IRookMediaClient
        {
            private readonly Dictionary<Guid, string> _paths;
            public MapArtifactClient(Dictionary<Guid, string> paths) => _paths = paths;
            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
                => Task.FromResult(new ArtifactEnvelopeDto(
                    artifactId,
                    "imported_image",
                    _paths[artifactId],
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["image"] = _paths[artifactId] },
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?>()));
            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
        }

        private static byte[] CreateValidOversized1BitPng(uint width, uint height)
        {
            byte[] idatPayload;
            using (var idatMs = new MemoryStream())
            {
                using (var z = new System.IO.Compression.ZLibStream(idatMs, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                {
                    int rowBytes = 1 + (int)((width + 7) / 8);
                    var zeroRow = new byte[rowBytes];
                    for (uint y = 0; y < height; y++)
                        z.Write(zeroRow, 0, rowBytes);
                }
                idatPayload = idatMs.ToArray();
            }

            using var ms = new MemoryStream();
            ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
            WritePngChunk(ms, "IHDR"u8, new byte[]
            {
                (byte)(width >> 24), (byte)(width >> 16), (byte)(width >> 8), (byte)width,
                (byte)(height >> 24), (byte)(height >> 16), (byte)(height >> 8), (byte)height,
                1, 0, 0, 0, 0, // 1-bit grayscale
            });
            WritePngChunk(ms, "IDAT"u8, idatPayload);
            WritePngChunk(ms, "IEND"u8, ReadOnlySpan<byte>.Empty);
            return ms.ToArray();
        }

        private static void WritePngChunk(Stream s, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            var len = (uint)data.Length;
            s.Write(new[] { (byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len });
            s.Write(type);
            s.Write(data);
            uint crc = 0xFFFFFFFFu;
            crc = UpdateCrc32(crc, type);
            crc = UpdateCrc32(crc, data);
            crc ^= 0xFFFFFFFFu;
            s.Write(new[] { (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc });
        }

        private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> bytes)
        {
            foreach (byte b in bytes)
            {
                crc ^= b;
                for (int k = 0; k < 8; k++)
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
            }
            return crc;
        }

        private sealed class StubMediaClient : IRookMediaClient
        {
            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
        }

        private static Bitmap MakeSolidBitmap(int w, int h, Color c)
        {
            var bmp = new Bitmap(w, h, PixelFormat.Format32bppArgb);
            using var g = Graphics.FromImage(bmp);
            g.Clear(c);
            return bmp;
        }

        private static void CreateSolidPng(string path, int w, int h, Color c)
        {
            using var bmp = MakeSolidBitmap(w, h, c);
            bmp.Save(path, ImageFormat.Png);
        }

        [Fact]
        public async Task ImageGenerate_FourPrompts_DownstreamSelectingOne_ExecutesAndCountsOnlyOne()
        {
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "demand-cache.json"));
            var outDir = Path.Combine(_tempDir, "demand-out");
            Directory.CreateDirectory(outDir);
            var client = new RecordingGenerativeClient(outDir, new Dictionary<Guid, string>());

            var imgGen = new ImageGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            var listItem = new Grasshopper.Kernel.Parameters.Param_GenericObject();
            var sheet = new ContactSheetComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            imgGen.CreateAttributes();
            listItem.CreateAttributes();
            sheet.CreateAttributes();

            listItem.AddSource(imgGen.Params.Output[0]);
            sheet.Params.Input[0].AddSource(listItem);

            var imgDas = Enumerable.Range(0, 4).Select(i => (IGH_DataAccess)new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = $"prompt-{i}",
                [1] = "auto",
                [7] = false,
                [8] = false,
            })).ToList();
            imgGen.RunTestSolvePass(imgDas);

            var selectedToken = Assert.IsType<ImageTokenGoo>(((ListDataAccess)imgDas[0]).Outputs[0]).Value!;
            sheet.RunTestSolvePass(new[]
            {
                new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new[] { new ImageTokenGoo(selectedToken) },
                    [1] = 1,
                    [3] = 4,
                    [4] = 64,
                    [5] = false,
                    [6] = false,
                })
            });

            var plan = UpstreamCascadePlanner.BuildPlan(sheet);
            Assert.Equal(1, plan.TotalPaidUncachedItems);
            Assert.Equal(2, plan.TotalUncachedItems);
            Assert.False(plan.RequiresBatchConfirmation());

            await UpstreamCascadePlanner.ExecutePlanAsync(plan, confirmBatch: _ => false);
            var ranPrompt = Assert.Single(client.StartedImagePrompts);
            Assert.Equal("prompt-0", ranPrompt);
        }

        [Fact]
        public async Task LegacyOriginMainPromptOnlyCacheEntry_HitsAndMigratesForImageAndVideo()
        {
            var imgPath = Path.Combine(_tempDir, "legacy_img.png");
            var vidPosterPath = Path.Combine(_tempDir, "legacy_poster.png");
            CreateSolidPng(imgPath, 8, 8, Color.Gold);
            CreateSolidPng(vidPosterPath, 8, 8, Color.Teal);

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "legacy-cache.json"));
            var outDir = Path.Combine(_tempDir, "legacy-out");
            Directory.CreateDirectory(outDir);
            var client = new RecordingGenerativeClient(outDir, new Dictionary<Guid, string>());

            // Independently construct literal origin/main format string (NOT calling ComputeLegacyV1).
            static string Sha256Hex(string raw)
                => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();

            string imgLegacyRaw = "op=image_generate\naspect_ratio=<null>\nmodel=fal-ai/flux-2\nprompt=legacy brutalist courtyard\nresolution=<null>\nseed=<null>\n";
            string imgLegacyHash = Sha256Hex(imgLegacyRaw);
            var imgLegacyId = Guid.NewGuid();
            cache.Put(imgLegacyHash, new MediaToken(MediaKind.Image, imgLegacyHash, ArtifactId: imgLegacyId, Role: "image", FilePath: imgPath));

            var imgGen = new ImageGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            imgGen.CreateAttributes();
            var daImg = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = "legacy brutalist courtyard",
                [1] = "auto",
                [7] = false,
                [8] = false,
            });
            imgGen.RunTestSolvePass(new[] { daImg });
            var outImg = Assert.IsType<ImageTokenGoo>(daImg.Outputs[0]).Value!;
            Assert.Equal(imgLegacyId, outImg.ArtifactId);
            Assert.False(imgGen.HasStaleOrUncachedWork);
            await imgGen.ExecuteNodeAsync(CancellationToken.None);
            Assert.Empty(client.StartedImagePrompts);

            string vidLegacyRaw = "op=video_generate\naspect_ratio=16:9\nduration=4\nmode=t2v\nmodel=fal-ai/veo3.1/fast\nprompt=legacy drone orbit\nresolution=720p\n";
            string vidLegacyHash = Sha256Hex(vidLegacyRaw);
            var vidLegacyId = Guid.NewGuid();
            cache.Put(vidLegacyHash, new MediaToken(MediaKind.Video, vidLegacyHash, ArtifactId: vidLegacyId, Role: "video", FilePath: vidPosterPath, PreviewImagePath: vidPosterPath));

            var vidGen = new VideoGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            vidGen.CreateAttributes();
            var daVid = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = "legacy drone orbit",
                [1] = "fal-ai/veo3.1/fast",
                [5] = 4,
                [6] = "16:9",
                [7] = "720p",
                [8] = false,
                [9] = false,
            });
            vidGen.RunTestSolvePass(new[] { daVid });
            var outVid = Assert.IsType<VideoTokenGoo>(daVid.Outputs[0]).Value!;
            Assert.Equal(vidLegacyId, outVid.ArtifactId);
            Assert.False(vidGen.HasStaleOrUncachedWork);
            await vidGen.ExecuteNodeAsync(CancellationToken.None);
            Assert.Empty(client.StartedVideoPrompts);
        }

        [Fact]
        public void Composite_SplitAB_DropsMaskBeforeDependencyCollectionRecipeAndDecode()
        {
            var basePath = Path.Combine(_tempDir, "split_base.png");
            var ovPath = Path.Combine(_tempDir, "split_ov.png");
            CreateSolidPng(basePath, 8, 8, Color.Red);
            CreateSolidPng(ovPath, 8, 8, Color.Blue);

            var baseId = Guid.NewGuid();
            var ovId = Guid.NewGuid();
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "split-cache.json"));
            var client = new RecordingImportClient(
                Path.Combine(_tempDir, "split-out"),
                new Dictionary<Guid, string> { [baseId] = basePath, [ovId] = ovPath });

            var paidMaskProducer = new ImageGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            var compWithMask = new CompositeComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };
            var compNoMask = new CompositeComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };
            paidMaskProducer.CreateAttributes();
            compWithMask.CreateAttributes();
            compNoMask.CreateAttributes();

            compWithMask.Params.Input[2].AddSource(paidMaskProducer.Params.Output[0]);

            var daPaid = new ListDataAccess(new Dictionary<int, object?> { [0] = "paid mask prompt", [1] = "auto", [7] = false, [8] = false });
            paidMaskProducer.RunTestSolvePass(new[] { daPaid });
            var plannedMask = Assert.IsType<ImageTokenGoo>(daPaid.Outputs[0]).Value!;

            var tokBase = new MediaToken(MediaKind.Image, "split-base", ArtifactId: baseId, Role: "image", FilePath: basePath);
            var tokOv = new MediaToken(MediaKind.Image, "split-ov", ArtifactId: ovId, Role: "image", FilePath: ovPath);

            var daWithMask = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new ImageTokenGoo(tokBase),
                [1] = new ImageTokenGoo(tokOv),
                [2] = new ImageTokenGoo(plannedMask),
                [3] = "SplitAB",
                [4] = 0.5,
                [5] = "Cover",
                [6] = false,
                [7] = false,
            });
            var daNoMask = new ListDataAccess(new Dictionary<int, object?>
            {
                [0] = new ImageTokenGoo(tokBase),
                [1] = new ImageTokenGoo(tokOv),
                [3] = "SplitAB",
                [4] = 0.5,
                [5] = "Cover",
                [6] = false,
                [7] = false,
            });

            compWithMask.RunTestSolvePass(new[] { daWithMask });
            compNoMask.RunTestSolvePass(new[] { daNoMask });

            var tokOutWith = Assert.IsType<ImageTokenGoo>(daWithMask.Outputs[0]).Value!;
            var tokOutNo = Assert.IsType<ImageTokenGoo>(daNoMask.Outputs[0]).Value!;
            Assert.Equal(tokOutNo.RecipeHash, tokOutWith.RecipeHash);

            var plan = UpstreamCascadePlanner.BuildPlan(compWithMask);
            Assert.DoesNotContain(paidMaskProducer, plan.ExecutionOrder);
            Assert.Single(plan.ExecutionOrder);
            Assert.Equal(0, plan.TotalPaidUncachedItems);
        }

        [Fact]
        public void GeometricMaskV2_RasterCache_IsBoundedAndClearedOnRemoval()
        {
            var mask = new GeometricMaskComponentV2
            {
                TestUiDispatcherOverride = a => a(),
            };
            mask.CreateAttributes();

            for (int i = 0; i < 24; i++)
                mask.PutBoundedRaster($"mask-hash-{i}", new byte[] { (byte)i });

            Assert.True(mask.InMemoryRasterCacheCount <= 16);

            mask.PruneRasterCacheToPending(new HashSet<string>(new[] { "mask-hash-23" }, StringComparer.Ordinal));
            Assert.Equal(1, mask.InMemoryRasterCacheCount);

            mask.ClearRasterCache();
            Assert.Equal(0, mask.InMemoryRasterCacheCount);
        }

        [Fact]
        public async Task Composite_OversizedBase_RejectsBeforeDecodingOverlayOrMask()
        {
            var hugeBasePath = Path.Combine(_tempDir, "huge_base.png");
            var corruptOvPath = Path.Combine(_tempDir, "corrupt_ov.png");
            File.WriteAllBytes(hugeBasePath, CreateValidOversized1BitPng(4100, 16));
            // Non-empty corrupt overlay passes MediaBlobResolver's existence check and fails decoding if touched;
            // Base dimension probe must throw ArgumentOutOfRangeException BEFORE reaching Overlay decode.
            File.WriteAllBytes(corruptOvPath, new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });

            var baseId = Guid.NewGuid();
            var ovId = Guid.NewGuid();
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "oversize-base-cache.json"));
            var outDir = Path.Combine(_tempDir, "oversize-out");
            Directory.CreateDirectory(outDir);
            var client = new RecordingImportClient(
                outDir,
                new Dictionary<Guid, string> { [baseId] = hugeBasePath, [ovId] = corruptOvPath });

            var comp = new CompositeComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            comp.CreateAttributes();

            comp.RunTestSolvePass(new[]
            {
                new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new ImageTokenGoo(new MediaToken(MediaKind.Image, "huge-b", ArtifactId: baseId, Role: "image", FilePath: hugeBasePath)),
                    [1] = new ImageTokenGoo(new MediaToken(MediaKind.Image, "corrupt-o", ArtifactId: ovId, Role: "image", FilePath: corruptOvPath)),
                    [3] = "Normal",
                    [4] = 1.0,
                    [5] = "Cover",
                    [6] = false,
                    [7] = false,
                })
            });

            var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
                comp.ExecuteNodeAsync(CancellationToken.None));
            Assert.Contains("exceed 4096 px", ex.Message);
        }

        [Fact]
        public async Task CompositeAndContactSheet_PreviewErrorsSurfaceOnComponentWithoutUnobservedExceptions()
        {
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "preview-err-cache.json"));
            var outDir = Path.Combine(_tempDir, "preview-err-out");
            Directory.CreateDirectory(outDir);

            // 1) Composite preview failure (oversized 4100x16 base)
            var hugePath = Path.Combine(_tempDir, "prev_huge.png");
            var smallPath = Path.Combine(_tempDir, "prev_small.png");
            File.WriteAllBytes(hugePath, CreateValidOversized1BitPng(4100, 16));
            CreateSolidPng(smallPath, 8, 8, Color.Green);
            var hugeId = Guid.NewGuid();
            var smallId = Guid.NewGuid();
            var client = new MapArtifactClient(new Dictionary<Guid, string> { [hugeId] = hugePath, [smallId] = smallPath });

            var comp = new CompositeComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            comp.CreateAttributes();
            comp.RunTestSolvePass(new[]
            {
                new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new ImageTokenGoo(new MediaToken(MediaKind.Image, "p-huge", ArtifactId: hugeId, Role: "image", FilePath: hugePath)),
                    [1] = new ImageTokenGoo(new MediaToken(MediaKind.Image, "p-small", ArtifactId: smallId, Role: "image", FilePath: smallPath)),
                    [3] = "Normal",
                    [4] = 1.0,
                    [5] = "Cover",
                    [6] = false,
                    [7] = false,
                })
            });
            await comp.FlushPreviewsForTestAsync();
            Assert.Equal(MediaNodePhase.Error, comp.RuntimeState.Phase);
            Assert.False(string.IsNullOrWhiteSpace(comp.LastErrorMessage));

            // 2) ContactSheet preview failure: width passes (512 px), but computed height for 9 x 512px rows exceeds 4096 px.
            var tallSheet = new ContactSheetComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            tallSheet.CreateAttributes();
            var cellTok = new MediaToken(MediaKind.Image, "p-cell", ArtifactId: smallId, Role: "image", FilePath: smallPath);
            var cells = Enumerable.Range(0, 9).Select(_ => new ImageTokenGoo(cellTok)).ToArray();

            tallSheet.RunTestSolvePass(new[]
            {
                new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = cells,
                    [1] = 1,   // 1 column -> 9 rows * 512 = 4608 > 4096
                    [3] = 0,
                    [4] = 512,
                    [5] = false,
                    [6] = false,
                })
            });
            await tallSheet.FlushPreviewsForTestAsync();
            Assert.Equal(MediaNodePhase.Error, tallSheet.RuntimeState.Phase);
            Assert.False(string.IsNullOrWhiteSpace(tallSheet.LastErrorMessage));
        }

        [Fact]
        public async Task CompositeAndContactSheet_SwitchingSlotToCachedRecipeBeforePreviewFails_DoesNotMarkCachedSolveErrored()
        {
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "race-cache.json"));
            var outDir = Path.Combine(_tempDir, "race-out");
            Directory.CreateDirectory(outDir);

            var cachedPath = Path.Combine(_tempDir, "race_cached.png");
            var ovPath = Path.Combine(_tempDir, "race_ov.png");
            CreateSolidPng(cachedPath, 8, 8, Color.White);
            CreateSolidPng(ovPath, 8, 8, Color.Black);

            var slowFailId = Guid.NewGuid();
            var cachedId = Guid.NewGuid();
            var ovId = Guid.NewGuid();
            var failStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var client = new DeferredFailArtifactClient(
                new Dictionary<Guid, string> { [cachedId] = cachedPath, [ovId] = ovPath },
                slowFailId,
                failStarted,
                releaseFail);

            var tokSlowBad = new MediaToken(MediaKind.Image, "race-bad", ArtifactId: slowFailId, Role: "image");
            var tokGood = new MediaToken(MediaKind.Image, "race-good", ArtifactId: cachedId, Role: "image", FilePath: cachedPath);
            var tokOv = new MediaToken(MediaKind.Image, "race-ov", ArtifactId: ovId, Role: "image", FilePath: ovPath);

            // 1) CompositeComponent: pre-cache Good+Ov+Normal, start slow failing preview on slot 0, switch slot 0 to cached before failure lands.
            var compCachedSig = RecipeHasher.ComputeParentSignature(new (Guid?, string?)[] { (cachedId, "image"), (ovId, "image"), (null, "null") });
            var compGoodRecipe = RecipeHasher.Compute("composite", new Dictionary<string, object?>
            {
                ["blend_mode"] = "Normal",
                ["opacity"] = 1.0,
                ["fit_mode"] = "Cover",
            }, new MediaToken?[] { tokGood, tokOv, null });
            var compGoodKey = RecipeHasher.ComputeMaterializedCacheKey(compGoodRecipe, compCachedSig);
            cache.Put(compGoodKey, new MediaToken(MediaKind.Image, compGoodRecipe, ArtifactId: cachedId, Role: "image", FilePath: cachedPath), compCachedSig);

            var comp = new CompositeComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = client, TestUiDispatcherOverride = a => a() };
            comp.CreateAttributes();
            comp.RunTestSolvePass(new[]
            {
                new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new ImageTokenGoo(tokSlowBad),
                    [1] = new ImageTokenGoo(tokOv),
                    [3] = "Normal",
                    [4] = 1.0,
                    [5] = "Cover",
                    [6] = false,
                    [7] = false,
                })
            });
            Assert.True(await failStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            // Switch slot 0 to the cached recipe BEFORE releasing the slow failure.
            comp.RunTestSolvePass(new[]
            {
                new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new ImageTokenGoo(tokGood),
                    [1] = new ImageTokenGoo(tokOv),
                    [3] = "Normal",
                    [4] = 1.0,
                    [5] = "Cover",
                    [6] = false,
                    [7] = false,
                })
            });

            // 2) ContactSheetComponent: repeat same scenario cleanly.
            var sheetFailStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sheetClient = new DeferredFailArtifactClient(
                new Dictionary<Guid, string> { [cachedId] = cachedPath },
                slowFailId,
                sheetFailStarted,
                releaseFail);

            var sheetCachedSig = RecipeHasher.ComputeParentSignature(new (Guid?, string?)[] { (cachedId, "image") });
            var sheetGoodRecipe = RecipeHasher.Compute("contact_sheet", new Dictionary<string, object?>
            {
                ["columns"] = 1,
                ["padding"] = 0,
                ["cell_width"] = 64,
                ["labels"] = new string?[] { null },
            }, new MediaToken?[] { tokGood });
            var sheetGoodKey = RecipeHasher.ComputeMaterializedCacheKey(sheetGoodRecipe, sheetCachedSig);
            cache.Put(sheetGoodKey, new MediaToken(MediaKind.Image, sheetGoodRecipe, ArtifactId: cachedId, Role: "image", FilePath: cachedPath), sheetCachedSig);

            var sheet = new ContactSheetComponent { TestCacheStoreOverride = cache, TestMediaClientOverride = sheetClient, TestUiDispatcherOverride = a => a() };
            sheet.CreateAttributes();
            sheet.RunTestSolvePass(new[]
            {
                new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new[] { new ImageTokenGoo(tokSlowBad) },
                    [1] = 1,
                    [3] = 0,
                    [4] = 64,
                    [5] = false,
                    [6] = false,
                })
            });
            Assert.True(await sheetFailStarted.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            sheet.RunTestSolvePass(new[]
            {
                new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = new[] { new ImageTokenGoo(tokGood) },
                    [1] = 1,
                    [3] = 0,
                    [4] = 64,
                    [5] = false,
                    [6] = false,
                })
            });

            releaseFail.TrySetResult(true);
            await Task.Delay(50);

            Assert.Equal(MediaNodePhase.Cached, comp.RuntimeState.Phase);
            Assert.Null(comp.LastErrorMessage);
            Assert.Equal(MediaNodePhase.Cached, sheet.RuntimeState.Phase);
            Assert.Null(sheet.LastErrorMessage);
        }

        [Fact]
        public void ContactSheet_MissingLeadingImageToken_PreservesOriginalLabelAlignment()
        {
            var tokB = new MediaToken(MediaKind.Image, "sheet-tok-b", ArtifactId: Guid.NewGuid(), Role: "image");

            string SolveSheet(object?[] images, string[] labels)
            {
                var comp = new ContactSheetComponent { TestUiDispatcherOverride = a => a() };
                comp.CreateAttributes();
                var da = new ListDataAccess(new Dictionary<int, object?>
                {
                    [0] = images,
                    [1] = 2,
                    [2] = labels,
                    [3] = 4,
                    [4] = 64,
                    [5] = false,
                    [6] = false,
                });
                comp.RunTestSolvePass(new[] { da });
                return Assert.IsType<ImageTokenGoo>(da.Outputs[0]).Value!.RecipeHash;
            }

            var holeWithLabelsAB = SolveSheet(new object?[] { null, new ImageTokenGoo(tokB) }, new[] { "A", "B" });
            var singleWithLabelB = SolveSheet(new object?[] { new ImageTokenGoo(tokB) }, new[] { "B" });
            var singleWithLabelA = SolveSheet(new object?[] { new ImageTokenGoo(tokB) }, new[] { "A" });

            Assert.Equal(singleWithLabelB, holeWithLabelsAB);
            Assert.NotEqual(singleWithLabelA, holeWithLabelsAB);
        }

        private sealed class DeferredFailArtifactClient : IRookMediaClient
        {
            private readonly Dictionary<Guid, string> _paths;
            private readonly Guid _failId;
            private readonly TaskCompletionSource<bool> _started;
            private readonly TaskCompletionSource<bool> _release;

            public DeferredFailArtifactClient(
                Dictionary<Guid, string> paths,
                Guid failId,
                TaskCompletionSource<bool> started,
                TaskCompletionSource<bool> release)
            {
                _paths = paths;
                _failId = failId;
                _started = started;
                _release = release;
            }

            public async Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
            {
                if (artifactId == _failId)
                {
                    _started.TrySetResult(true);
                    await _release.Task.ConfigureAwait(false);
                    throw new InvalidOperationException("deferred preview failure");
                }
                return new ArtifactEnvelopeDto(
                    artifactId,
                    "imported_image",
                    _paths[artifactId],
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["image"] = _paths[artifactId] },
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?>());
            }

            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(byte[] imageBytes, string kind = "mask", string role = "image", IReadOnlyList<Guid>? parentIds = null, IReadOnlyDictionary<string, object?>? metadata = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => throw new NotImplementedException();
            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => throw new NotImplementedException();
        }
    }
}
