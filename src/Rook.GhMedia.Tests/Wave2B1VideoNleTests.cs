using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GH_IO.Serialization;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Data;
using Grasshopper.Kernel.Types;
using Rook.GhMedia.Client;
using Rook.GhMedia.Components;
using Rook.GhMedia.Execution;
using Rook.GhMedia.Imaging;
using Rook.GhMedia.Tokens;
using Rook.GhMedia.UI;
using Rook.GhMedia.Video;
using Xunit;

namespace Rook.GhMedia.Tests
{
    [CollectionDefinition("SequentialVideoTests", DisableParallelization = true)]
    public class SequentialVideoTestsCollection { }

    [Collection("SequentialVideoTests")]
    public class Wave2B1VideoNleTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _repoFfmpeg;
        private readonly string _smokeH264;
        private readonly string _smokeVp9;

        public Wave2B1VideoNleTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "rook-wave2b1-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);

            var repoRoot = FindRepoRoot();
            _repoFfmpeg = Path.Combine(repoRoot, "third_party", "ffmpeg", "ffmpeg.exe");
            _smokeH264 = Path.Combine(repoRoot, "third_party", "ffmpeg", "fixtures", "sidecar-smoke-h264.mp4");
            _smokeVp9 = Path.Combine(repoRoot, "third_party", "ffmpeg", "fixtures", "sidecar-smoke-vp9.webm");

            GhMediaFfmpegLocator.TestFfmpegPathOverride = () => _repoFfmpeg;
            GhMediaFfmpegJobRunner.TestPreviewsRootOverride = () => Path.Combine(_tempDir, "test-previews");
            VideoFreezeStore.TestStoreRootOverride = () => Path.Combine(_tempDir, "test-freeze-store");
            ImageCodecHelper.TestOnScaledFileDecodeInvoked = null;
        }

        public void Dispose()
        {
            GhMediaFfmpegLocator.TestFfmpegPathOverride = null;
            GhMediaFfmpegJobRunner.TestPreviewsRootOverride = null;
            VideoFreezeStore.TestStoreRootOverride = null;
            ImageCodecHelper.TestOnScaledFileDecodeInvoked = null;
            VideoMetadataCache.Shared.TestProbeOverride = null;
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }

        private static string FindRepoRoot()
        {
            var cur = new DirectoryInfo(AppContext.BaseDirectory);
            while (cur != null)
            {
                if (File.Exists(Path.Combine(cur.FullName, "third_party", "ffmpeg", "ffmpeg.exe")))
                    return cur.FullName;
                cur = cur.Parent;
            }
            throw new DirectoryNotFoundException("Could not locate Rook repository root containing third_party/ffmpeg/ffmpeg.exe.");
        }

        // ---------------------------------------------------------------------
        // T1: Middle-of-file edit + Cold->Warm Cascade + Solve-Generation Race
        // ---------------------------------------------------------------------

        [Fact]
        public async Task T1_ColdCascadeToWarmSolve_MiddleOfFileEdit_AndGenerationBoundVerificationRace()
        {
            var clipPath = Path.Combine(_tempDir, "sample.mp4");
            File.Copy(_smokeH264, clipPath);

            var cachePath = Path.Combine(_tempDir, "t1-cache.json");
            var cache = new RecipeCacheStore(cachePath);
            var client = new RecordingMediaClient(_tempDir);

            var loadVid = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            var frameExt = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };

            loadVid.CreateAttributes();
            frameExt.CreateAttributes();

            // 1) Initial external solve -> local slot stays pending (opaque cold key).
            var daLoad1 = new SimpleDataAccess(new object?[] { clipPath, false, false });
            loadVid.RunTestSolvePass(new[] { daLoad1 });
            var pendingVidGoo = Assert.IsType<VideoTokenGoo>(daLoad1.Outputs[0]);
            Assert.NotNull(pendingVidGoo.Value);
            Assert.Null(pendingVidGoo.Value!.ContentSha256);
            Assert.True(loadVid.HasStaleOrUncachedWork);

            var daFrame1 = new SimpleDataAccess(new object?[] { pendingVidGoo, null, "Normalized", false, false });
            frameExt.RunTestSolvePass(new[] { daFrame1 });
            var plannedImgGoo = Assert.IsType<ImageTokenGoo>(daFrame1.Outputs[0]);
            Assert.True(frameExt.HasStaleOrUncachedWork);

            // Wire mock image generate downstream consumer using plannedImgGoo.
            var imgGen = new ImageGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            imgGen.CreateAttributes();
            var daGen1 = new SimpleDataAccess(new object?[] { "a chair", "gemini-2.5-flash-image", new[] { plannedImgGoo }, null, "1:1", null, null, false, false });
            imgGen.RunTestSolvePass(new[] { daGen1 });
            Assert.False(imgGen.HasValidationError);
            Assert.True(imgGen.HasStaleOrUncachedWork);

            // Wire explicit upstream DAG without requiring native RhinoApp / GH_Document static initialization.
            frameExt.Params.Input[0].AddSource(loadVid.Params.Output[0]);
            imgGen.Params.Input[2].AddSource(frameExt.Params.Output[0]);

            var plan = UpstreamCascadePlanner.BuildPlan(imgGen);
            Assert.Equal(3, plan.ExecutionOrder.Count);
            using (var handle = new CascadeCancellationHandle())
            {
                await UpstreamCascadePlanner.ExecutePlanAsync(plan, null, cascadeHandle: handle);
            }

            Assert.Single(client.ImportedImages);
            Assert.Equal("imported_image", client.ImportedImages[0].Kind);
            Assert.Empty(client.ImportedImages[0].ParentIds);
            Assert.Single(client.StartedImageJobs);

            // Re-solve warm synchronously (promotes LoadVideo, hits FrameExtract & ImageGenerate caches).
            var daLoad2 = new SimpleDataAccess(new object?[] { clipPath, false, false });
            loadVid.RunTestSolvePass(new[] { daLoad2 });
            var warmVidGoo = Assert.IsType<VideoTokenGoo>(daLoad2.Outputs[0]);
            Assert.False(string.IsNullOrWhiteSpace(warmVidGoo.Value?.ContentSha256));
            Assert.False(loadVid.HasStaleOrUncachedWork);

            var daFrame2 = new SimpleDataAccess(new object?[] { warmVidGoo, null, "Normalized", false, false });
            frameExt.RunTestSolvePass(new[] { daFrame2 });
            Assert.False(frameExt.HasStaleOrUncachedWork);
            var warmImgGoo = Assert.IsType<ImageTokenGoo>(daFrame2.Outputs[0]);
            Assert.True(warmImgGoo.Value!.IsMaterialized);

            var daGen2 = new SimpleDataAccess(new object?[] { "a chair", "gemini-2.5-flash-image", new[] { warmImgGoo }, null, "1:1", null, null, false, false });
            imgGen.RunTestSolvePass(new[] { daGen2 });
            Assert.False(imgGen.HasValidationError);
            Assert.False(imgGen.HasStaleOrUncachedWork);

            var warmPlan = UpstreamCascadePlanner.BuildPlan(imgGen);
            Assert.Empty(warmPlan.Steps);
            Assert.Single(client.ImportedImages);
            Assert.Single(client.StartedImageJobs);

            // 2) Middle-of-file local edit on >256 KiB file preserving exact length + CreationTime + LastWriteTimeUtc.
            var bigClip = Path.Combine(_tempDir, "big-clip.webm");
            CreateClipLargerThan256KiB(bigClip);
            var origCreation = File.GetCreationTimeUtc(bigClip);
            var origMtime = File.GetLastWriteTimeUtc(bigClip);
            var bigInfo = new FileInfo(bigClip);
            Assert.True(bigInfo.Length > 256 * 1024, $"Expected >256 KiB test clip, got {bigInfo.Length}");

            string? promotedShaA = await SolveAndAwaitBackgroundVerifyAsync(loadVid, bigClip);
            Assert.NotNull(promotedShaA);

            // Flip 1 byte strictly in the middle (past first 64 KiB, well before last 64 KiB) preserving length & timestamps.
            byte[] allBytes = File.ReadAllBytes(bigClip);
            int midOffset = allBytes.Length / 2;
            Assert.True(midOffset > 65536 && allBytes.Length - midOffset > 65536);
            allBytes[midOffset] ^= 0x5A;
            File.WriteAllBytes(bigClip, allBytes);
            File.SetCreationTimeUtc(bigClip, origCreation);
            File.SetLastWriteTimeUtc(bigClip, origMtime);

            string? promotedShaB = await SolveAndAwaitBackgroundVerifyAsync(loadVid, bigClip);
            Assert.NotNull(promotedShaB);
            Assert.NotEqual(promotedShaA, promotedShaB);

            // 3) Generation-bound race: Verify A (gen 1) IGNORES ct and completes late AFTER Solve B (gen 2) begins -> Verify A must still be discarded cleanly!
            var raceGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var raceStartedA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            int callNo = 0;
            VideoMetadataCache.Shared.TestProbeOverride = async (path, ct) =>
            {
                int n = Interlocked.Increment(ref callNo);
                if (n == 1)
                {
                    raceStartedA.TrySetResult(true);
                    await raceGate.Task.ConfigureAwait(false); // Completes late without throwing OperationCanceledException!
                    return new VideoProbeAndHashResult(path, new string('a', 64), new VideoProbeResult(1.0, 0.0, 64, 64, 3.0, 12288.0), null);
                }
                return new VideoProbeAndHashResult(path, new string('b', 64), new VideoProbeResult(2.0, 0.0, 64, 64, 6.0, 12288.0), null);
            };

            var raceLoad = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            raceLoad.CreateAttributes();
            int expireCalls = 0;
            raceLoad.TestExpireSolutionHook = () => Interlocked.Increment(ref expireCalls);

            // Start Gen 1 (Verify A hangs on raceGate)
            var daRace1 = new SimpleDataAccess(new object?[] { clipPath, false, false });
            raceLoad.RunTestSolvePass(new[] { daRace1 });
            var taskA = raceLoad.TestLastBackgroundVerificationTask;
            Assert.NotNull(taskA);
            await raceStartedA.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Capture plan while Gen 1 is pending, then start Gen 2 (cancelling Gen 1 UI waiter) -> captured Gen 1 Run plan must still succeed!
            var capturedPlanGen1 = raceLoad.CaptureScopedExecutionPlan(null);

            // Before Verify A finishes, external Solve Gen 2 runs -> Verify B finishes immediately with 'b'*64
            var daRace2 = new SimpleDataAccess(new object?[] { clipPath, false, false });
            raceLoad.RunTestSolvePass(new[] { daRace2 });
            var taskB = raceLoad.TestLastBackgroundVerificationTask;
            Assert.NotNull(taskB);
            await taskB!.WaitAsync(TimeSpan.FromSeconds(5));

            // Consume Verify B's self-verify solve -> must have sha 'b'*64
            var daRace2Verified = new SimpleDataAccess(new object?[] { clipPath, false, false });
            raceLoad.RunTestSolvePass(new[] { daRace2Verified });
            var tokB = Assert.IsType<VideoTokenGoo>(daRace2Verified.Outputs[0]).Value!;
            Assert.Equal(new string('b', 64), tokB.ContentSha256);

            int expiresAfterB = Volatile.Read(ref expireCalls);
            // Release old Verify A -> late non-cancelled completion MUST NOT trigger another self-expire or promote 'a'*64!
            raceGate.TrySetResult(true);
            await taskA!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(expiresAfterB, Volatile.Read(ref expireCalls));

            // Execute previously captured Gen 1 Run plan cleanly despite earlier UI cancellation
            using (RecipeCacheStore.BeginTransientAliasScope())
            {
                await capturedPlanGen1.ExecuteSnapshotAsync(CancellationToken.None);
            }
            Assert.Equal(0, VideoMetadataCache.Shared.InFlightCount);
            VideoMetadataCache.Shared.TestProbeOverride = null;
        }

        [Fact]
        public async Task T1B_CorruptVideo_NoEndlessLoop_PromotesValidSibling_AndConcurrentCascadesPublishAliases()
        {
            var goodClip = Path.Combine(_tempDir, "t1b-good.mp4");
            var corruptClip = Path.Combine(_tempDir, "t1b-corrupt.mp4");
            File.Copy(_smokeH264, goodClip);
            File.WriteAllText(corruptClip, "corrupt-not-a-valid-mp4");

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "t1b-cache.json"));
            var client = new RecordingMediaClient(_tempDir);
            var lv = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            lv.CreateAttributes();
            int expireCount = 0;
            lv.TestExpireSolutionHook = () => Interlocked.Increment(ref expireCount);

            // Initial solve with [goodClip, corruptClip]
            lv.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { goodClip, false, false }),
                new SimpleDataAccess(new object?[] { corruptClip, false, false }),
            });
            if (lv.TestLastBackgroundVerificationTask != null)
                await lv.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1, expireCount);

            // Promoted solve emits good slot 0 AND surfaces validation error on slot 1 without starting another loop
            GhMediaFfmpegJobRunner.ResetTestFfmpegInvocationCount();
            var s0 = new SimpleDataAccess(new object?[] { goodClip, false, false });
            var s1 = new SimpleDataAccess(new object?[] { corruptClip, false, false });
            lv.RunTestSolvePass(new[] { s0, s1 });
            Assert.NotNull(Assert.IsType<VideoTokenGoo>(s0.Outputs[0]).Value?.ContentSha256);
            Assert.True(lv.HasValidationError);
            Assert.Equal(1, expireCount);

            // Solve 3 with unchanged [goodClip, corruptClip]: goodClip is NOT stuck behind corruptClip (verifies again cleanly),
            // while corruptClip hits remembered failure without running FFmpeg!
            GhMediaFfmpegJobRunner.ResetTestFfmpegInvocationCount();
            lv.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { goodClip, false, false }),
                new SimpleDataAccess(new object?[] { corruptClip, false, false }),
            });
            if (lv.TestLastBackgroundVerificationTask != null)
                await lv.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            var s3Good = new SimpleDataAccess(new object?[] { goodClip, false, false });
            var s3Corrupt = new SimpleDataAccess(new object?[] { corruptClip, false, false });
            lv.RunTestSolvePass(new[] { s3Good, s3Corrupt });
            Assert.NotNull(Assert.IsType<VideoTokenGoo>(s3Good.Outputs[0]).Value?.ContentSha256);
            Assert.True(lv.HasValidationError);

            // Re-solving unchanged corruptClip ALONE hits remembered failure with ZERO FFmpeg spawns & zero new expire!
            int expireBeforeAlone = Volatile.Read(ref expireCount);
            GhMediaFfmpegJobRunner.ResetTestFfmpegInvocationCount();
            var lvAlone = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            lvAlone.CreateAttributes();
            int aloneExpires = 0;
            lvAlone.TestExpireSolutionHook = () => Interlocked.Increment(ref aloneExpires);
            lvAlone.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { corruptClip, false, false }) });
            if (lvAlone.TestLastBackgroundVerificationTask != null)
                await lvAlone.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1, aloneExpires);
            GhMediaFfmpegJobRunner.ResetTestFfmpegInvocationCount();
            lvAlone.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { corruptClip, false, false }) });
            lvAlone.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { corruptClip, false, false }) });
            Assert.Equal(0, GhMediaFfmpegJobRunner.TestFfmpegInvocationCount);
            Assert.Equal(1, aloneExpires);

            // Transient probe failure retries cleanly on explicit Run button AND Run pin rising edge!
            int transientAttempts = 0;
            VideoMetadataCache.Shared.TestProbeOverride = (path, ct) =>
            {
                if (Interlocked.Increment(ref transientAttempts) == 1)
                    throw new InvalidOperationException("Transient FFmpeg busy failure");
                return Task.FromResult(new VideoProbeAndHashResult(
                    path,
                    new string('d', 64),
                    new VideoProbeResult(1.0, 0.0, 64, 64, 3.0, 12288.0),
                    null));
            };
            var retryBtnLoad = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            retryBtnLoad.CreateAttributes();
            int btnExpires = 0;
            retryBtnLoad.TestExpireSolutionHook = () => Interlocked.Increment(ref btnExpires);
            retryBtnLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { goodClip, false, false }) });
            if (retryBtnLoad.TestLastBackgroundVerificationTask != null)
                await retryBtnLoad.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            retryBtnLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { goodClip, false, false }) });
            Assert.True(retryBtnLoad.HasValidationError);
            retryBtnLoad.OnRunOrCancelClicked();
            Assert.False(retryBtnLoad.HasValidationError);
            retryBtnLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { goodClip, false, false }) });
            if (retryBtnLoad.TestLastBackgroundVerificationTask != null)
                await retryBtnLoad.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            var btnRecovered = new SimpleDataAccess(new object?[] { goodClip, false, false });
            retryBtnLoad.RunTestSolvePass(new[] { btnRecovered });
            Assert.Equal(new string('d', 64), Assert.IsType<VideoTokenGoo>(btnRecovered.Outputs[0]).Value?.ContentSha256);

            // Run pin rising edge also clears transient failure
            transientAttempts = 0;
            var retryPinLoad = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            retryPinLoad.CreateAttributes();
            retryPinLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { goodClip, false, false }) });
            if (retryPinLoad.TestLastBackgroundVerificationTask != null)
                await retryPinLoad.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            retryPinLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { goodClip, false, false }) });
            Assert.True(retryPinLoad.HasValidationError);
            retryPinLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { goodClip, true, false }) }); // Run pin rising edge!
            Assert.False(retryPinLoad.HasValidationError);
            retryPinLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { goodClip, true, false }) });
            if (retryPinLoad.TestLastBackgroundVerificationTask != null)
                await retryPinLoad.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            var pinRecovered = new SimpleDataAccess(new object?[] { goodClip, true, false });
            retryPinLoad.RunTestSolvePass(new[] { pinRecovered });
            Assert.Equal(new string('d', 64), Assert.IsType<VideoTokenGoo>(pinRecovered.Outputs[0]).Value?.ContentSha256);
            VideoMetadataCache.Shared.TestProbeOverride = null;

            // Concurrent cascades hitting same COLD unmaterialized FrameExtract provisional key:
            // provisionalKey is NEVER persisted in RecipeCacheStore, so BOTH AsyncLocal scopes succeed ONLY via PutTransientAlias outside RunCoalescedAsync!
            var coldLoad = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            coldLoad.CreateAttributes();
            var daColdLoad = new SimpleDataAccess(new object?[] { goodClip, false, false });
            coldLoad.RunTestSolvePass(new[] { daColdLoad });
            var coldVidTok = Assert.IsType<VideoTokenGoo>(daColdLoad.Outputs[0]).Value!;
            Assert.Null(coldVidTok.ContentSha256);
            Assert.Null(coldVidTok.ArtifactId);

            var fe = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            fe.CreateAttributes();
            fe.Params.Input[0].AddSource(coldLoad.Params.Output[0]);
            fe.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { new VideoTokenGoo(coldVidTok), 0.5, "Normalized", false, false }) });
            var provisionalKey = Assert.Single(fe.PendingOutputRecipeHashes);
            var loadPlan = coldLoad.CaptureScopedExecutionPlan(null);
            var fePlan = fe.CaptureScopedExecutionPlan(null);

            async Task<(bool HasInExecutionScope, bool ExistsInPersistentCache)> RunCascadeAsync()
            {
                using (RecipeCacheStore.BeginTransientAliasScope())
                {
                    await loadPlan.ExecuteSnapshotAsync(CancellationToken.None);
                    await fePlan.ExecuteSnapshotAsync(CancellationToken.None);
                    bool inExec = cache.TryGetForExecution(provisionalKey, out var entry) && entry?.Token.IsMaterialized == true;
                    bool persisted = cache.TryGet(provisionalKey, out _);
                    return (inExec, persisted);
                }
            }

            var both = await Task.WhenAll(RunCascadeAsync(), RunCascadeAsync());
            Assert.True(both[0].HasInExecutionScope);
            Assert.True(both[1].HasInExecutionScope);
            Assert.False(both[0].ExistsInPersistentCache);
            Assert.False(both[1].ExistsInPersistentCache);
        }

        // ---------------------------------------------------------------------
        // T2: 2-Slot Unmaterialized VideoGenerate -> FrameExtract + Held Handle TOCTOU
        // ---------------------------------------------------------------------

        [Fact]
        public async Task T2_TwoSlotUnmaterialized_VideoGenerateToFrameExtract_ScopingAndToctou()
        {
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "t2-cache.json"));
            var client = new RecordingMediaClient(_tempDir, cannedVideoPath: _smokeH264);

            var vidGen = new VideoGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            var frameExt = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            var consumer = new ImageGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            vidGen.CreateAttributes();
            frameExt.CreateAttributes();
            consumer.CreateAttributes();

            frameExt.Params.Input[0].AddSource(vidGen.Params.Output[0]);
            consumer.Params.Input[2].AddSource(frameExt.Params.Output[0]);

            // 2 pending VideoGenerate slots
            var daV0 = new SimpleDataAccess(new object?[] { "slot zero", "fal-ai/veo3.1/fast", null, null, null, 4, "16:9", "720p", false, false, "auto" });
            var daV1 = new SimpleDataAccess(new object?[] { "slot one", "fal-ai/veo3.1/fast", null, null, null, 4, "16:9", "720p", false, false, "auto" });
            vidGen.RunTestSolvePass(new[] { daV0, daV1 });
            Assert.False(vidGen.HasValidationError);
            var vidTok0 = Assert.IsType<VideoTokenGoo>(daV0.Outputs[0]);
            var vidTok1 = Assert.IsType<VideoTokenGoo>(daV1.Outputs[0]);
            Assert.Null(vidTok0.Value!.ArtifactId);
            Assert.Null(vidTok1.Value!.ArtifactId);

            // FrameExtract handles BOTH pending unmaterialized VideoTokens without any "no file path" error!
            var daF0 = new SimpleDataAccess(new object?[] { vidTok0, 0.5, "Normalized", false, false });
            var daF1 = new SimpleDataAccess(new object?[] { vidTok1, 0.5, "Normalized", false, false });
            frameExt.RunTestSolvePass(new[] { daF0, daF1 });
            Assert.False(frameExt.HasValidationError);
            var imgTok1 = Assert.IsType<ImageTokenGoo>(daF1.Outputs[0]);

            // Downstream ImageGenerate consumes ONLY slot 1 (list item selected)
            var daC1 = new SimpleDataAccess(new object?[] { "restyle slot1", "gemini-2.5-flash-image", new[] { imgTok1 }, null, "1:1", null, null, false, false });
            consumer.RunTestSolvePass(new[] { daC1 });
            Assert.False(consumer.HasValidationError);

            var plan = UpstreamCascadePlanner.BuildPlan(consumer);
            Assert.Equal(3, plan.ExecutionOrder.Count);
            Assert.Equal(1, plan.Steps[0].UncachedItems); // Only 1 of 2 VideoGenerate slots!

            using (var handle = new CascadeCancellationHandle())
            {
                await UpstreamCascadePlanner.ExecutePlanAsync(plan, null, cascadeHandle: handle);
            }

            Assert.Single(client.StartedVideoJobs);
            Assert.Equal("slot one", client.StartedVideoJobs[0].Prompt);
            Assert.Single(client.ImportedImages);
            Assert.Contains(client.CreatedVideoArtifactIds[0], client.ImportedImages[0].ParentIds);

            // Held-handle TOCTOU: solve with verified local clip SHA, mutate clip before ExecuteNodeAsync -> explicit error
            var toctouClip = Path.Combine(_tempDir, "toctou.mp4");
            File.Copy(_smokeH264, toctouClip);
            var realSha = await ComputeShaAsync(toctouClip);
            var staleShaTok = new MediaToken(
                MediaKind.Video,
                LoadVideoComponent.ComputeSourceRecipeHash(realSha),
                Role: "video",
                ArtifactKind: "imported_video",
                FilePath: toctouClip)
            {
                ContentSha256 = realSha,
            };

            var feToctou = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            feToctou.CreateAttributes();
            var daToc = new SimpleDataAccess(new object?[] { new VideoTokenGoo(staleShaTok), 0.1, "Normalized", false, false });
            feToctou.RunTestSolvePass(new[] { daToc });

            // Mutate file on disk between SolveInstance and ExecuteNodeAsync
            File.Copy(_smokeVp9, toctouClip, overwrite: true);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => feToctou.ExecuteNodeAsync(CancellationToken.None));
            Assert.Contains("changed on disk", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        // ---------------------------------------------------------------------
        // T3: Exact Half-Open PTS, InvariantCulture, Synthetic VFR WebM, 45s Hold, 100s Gate
        // ---------------------------------------------------------------------

        [Fact]
        public async Task T3_FfmpegService_HalfOpenPts_VfrWebm_LongHold_100sDecoderCount_AndPtsLimits()
        {
            // 1) Culture invariance (fr-FR uses comma decimal separator)
            var origCulture = CultureInfo.CurrentCulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var probe = await FfmpegVideoService.ProbeAsync(_smokeH264, CancellationToken.None);
                Assert.True(probe.DurationSec > 0.9 && probe.DurationSec < 1.1);
                Assert.Equal(64, probe.Width);
                Assert.Equal(64, probe.Height);
                Assert.Equal(12288.0, probe.Tbn);

                // Exact half-open [p_i, p_{i+1}) boundaries around frame 1 (pts = 4096, tbn = 12288 -> 0.3333333333...)
                var f0 = await FfmpegVideoService.ExtractFullResPngBytesAsync(_smokeH264, probe, VideoExtractMode.Seconds, 0.333333333, CancellationToken.None);
                Assert.Equal(0L, f0.PtsTicks);

                var f0BitBelow = await FfmpegVideoService.ExtractFullResPngBytesAsync(_smokeH264, probe, VideoExtractMode.Seconds, Math.BitDecrement(4096.0 / 12288.0), CancellationToken.None);
                Assert.Equal(0L, f0BitBelow.PtsTicks);

                var f1Exact = await FfmpegVideoService.ExtractFullResPngBytesAsync(_smokeH264, probe, VideoExtractMode.Seconds, 4096.0 / 12288.0, CancellationToken.None);
                Assert.Equal(4096L, f1Exact.PtsTicks);

                var f1Above = await FfmpegVideoService.ExtractFullResPngBytesAsync(_smokeH264, probe, VideoExtractMode.Seconds, 0.333333334, CancellationToken.None);
                Assert.Equal(4096L, f1Above.PtsTicks);

                // Exact half-open tick rounding in BOTH directions (12800, 90000, and non-zero start timebases)
                Assert.Equal(2559L, FfmpegVideoService.ComputeHalfOpenMaxPtsTick(0.0, 0.19999999999999998, 12800.0));
                Assert.Equal(2560L, FfmpegVideoService.ComputeHalfOpenMaxPtsTick(0.0, 0.2, 12800.0));
                Assert.Equal(45044L, FfmpegVideoService.ComputeHalfOpenMaxPtsTick(0.0, Math.BitDecrement(45045.0 / 90000.0), 90000.0));
                Assert.Equal(45045L, FfmpegVideoService.ComputeHalfOpenMaxPtsTick(0.0, 45045.0 / 90000.0, 90000.0));
                Assert.Equal(3249L, FfmpegVideoService.ComputeHalfOpenMaxPtsTick(1.25, Math.BitDecrement(2.0), 1000.0));
                Assert.Equal(3250L, FfmpegVideoService.ComputeHalfOpenMaxPtsTick(1.25, 2.0, 1000.0));

                // Extract 0.85s H.264 & 0.95s VP9 -> matches frame 2 (last frame)
                var h264Tail = await FfmpegVideoService.ExtractFullResPngBytesAsync(_smokeH264, probe, VideoExtractMode.Seconds, 0.85, CancellationToken.None);
                var h264Frame2 = await FfmpegVideoService.ExtractFullResPngBytesAsync(_smokeH264, probe, VideoExtractMode.Frame, 2, CancellationToken.None);
                Assert.Equal(h264Frame2.PtsTicks, h264Tail.PtsTicks);
                Assert.Equal(2, h264Frame2.FrameIndex);

                var vp9Probe = await FfmpegVideoService.ProbeAsync(_smokeVp9, CancellationToken.None);
                var vp9Tail = await FfmpegVideoService.ExtractFullResPngBytesAsync(_smokeVp9, vp9Probe, VideoExtractMode.Seconds, 0.95, CancellationToken.None);
                var vp9Frame2 = await FfmpegVideoService.ExtractFullResPngBytesAsync(_smokeVp9, vp9Probe, VideoExtractMode.Frame, 2, CancellationToken.None);
                Assert.Equal(vp9Frame2.PtsTicks, vp9Tail.PtsTicks);
            }
            finally
            {
                CultureInfo.CurrentCulture = origCulture;
            }

            // 2) SyntheticWebmVfrFixtureBuilder:
            //    StartTimeSec = 1.250s, frames at 1.250s (0ms), 3.250s (+2000ms), 6.750s (+5500ms)
            //    DurationSec = 10.50s => EndPts = 11.750s (5.00s held final frame)
            var vfrPath = Path.Combine(_tempDir, "synthetic-vfr-offset.webm");
            SyntheticWebmVfrFixtureBuilder.BuildFromSmokeVp9(
                _smokeVp9,
                vfrPath,
                clusterStartMs: 1250,
                frameOffsetsMs: new short[] { 0, 2000, 5500 },
                durationMs: 10500.0);

            var vfrProbe = await FfmpegVideoService.ProbeAsync(vfrPath, CancellationToken.None);
            Assert.InRange(vfrProbe.StartTimeSec, 1.245, 1.255);
            Assert.InRange(vfrProbe.DurationSec, 10.45, 10.55);

            // Normalized 0.25 -> elapsed = 2.625s -> targetPts = 3.875s in [3.250, 6.750) -> frame 1 (ActualTimeSec = 2.000s)!
            var vfrMid = await FfmpegVideoService.ExtractFullResPngBytesAsync(vfrPath, vfrProbe, VideoExtractMode.Normalized, 0.25, CancellationToken.None);
            Assert.InRange(vfrMid.ActualTimeSec, 1.99, 2.01);

            // Real FFmpeg extraction at non-zero start=1.25s + Math.BitDecrement(2.0) must select frame 0 (0.000s), whereas 2.0 selects frame 1 (2.000s)!
            var vfrBefore2 = await FfmpegVideoService.ExtractFullResPngBytesAsync(vfrPath, vfrProbe, VideoExtractMode.Seconds, Math.BitDecrement(2.0), CancellationToken.None);
            Assert.True(vfrBefore2.ActualTimeSec < 0.01);
            var vfrAt2 = await FfmpegVideoService.ExtractFullResPngBytesAsync(vfrPath, vfrProbe, VideoExtractMode.Seconds, 2.0, CancellationToken.None);
            Assert.InRange(vfrAt2.ActualTimeSec, 1.99, 2.01);

            // Normalized 1.0 -> held tail frame 2 (pts_time = 6.750s, ActualTimeSec = 5.500s)
            var vfrTail = await FfmpegVideoService.ExtractFullResPngBytesAsync(vfrPath, vfrProbe, VideoExtractMode.Normalized, 1.0, CancellationToken.None);
            Assert.InRange(vfrTail.ActualTimeSec, 5.49, 5.51);

            // VFR Frame mode at sparse index 2 works cleanly with NO false FPS upper bound error
            var vfrF2 = await FfmpegVideoService.ExtractFullResPngBytesAsync(vfrPath, vfrProbe, VideoExtractMode.Frame, 2, CancellationToken.None);
            Assert.Equal(2, vfrF2.FrameIndex);

            // 3) Valid 50s WebM with 45s held final slide (frames at 0, 1.0, 5.0s -> all -sseof up to -30s miss -> fallback succeeds!)
            var longHoldPath = Path.Combine(_tempDir, "held-45s.webm");
            SyntheticWebmVfrFixtureBuilder.BuildFromSmokeVp9(
                _smokeVp9,
                longHoldPath,
                clusterStartMs: 0,
                frameOffsetsMs: new short[] { 0, 1000, 5000 },
                durationMs: 50000.0);
            var holdProbe = await FfmpegVideoService.ProbeAsync(longHoldPath, CancellationToken.None);
            var holdTail = await FfmpegVideoService.ExtractFullResPngBytesAsync(longHoldPath, holdProbe, VideoExtractMode.Normalized, 1.0, CancellationToken.None);
            Assert.InRange(holdTail.ActualTimeSec, 4.99, 5.01);

            // 4) 100s (300-frame) multi-cluster VP9 clip: 0.1s decodes <= 10 frames + late seek (95.5s) succeeds
            var clip100s = Path.Combine(_tempDir, "loop100s.webm");
            CreateLoopedClip(clip100s, clusterCount: 100);
            var probe100 = await FfmpegVideoService.ProbeAsync(clip100s, CancellationToken.None);
            Assert.True(probe100.DurationSec >= 90.0);

            var early = await FfmpegVideoService.ExtractFullResPngBytesAsync(
                clip100s,
                probe100,
                VideoExtractMode.Seconds,
                0.1,
                CancellationToken.None,
                collectDecoderStats: true);
            Assert.NotNull(early.DecodedFramesCount);
            Assert.InRange(early.DecodedFramesCount!.Value, 1, 10);

            var late = await FfmpegVideoService.ExtractFullResPngBytesAsync(
                clip100s,
                probe100,
                VideoExtractMode.Seconds,
                95.5,
                CancellationToken.None);
            Assert.True(late.ActualTimeSec >= 94.0);

            // 5) Oversize pts.txt (>8 MiB) rejected & 64 KiB tail reader parses trailing line cleanly
            var overPts = Path.Combine(_tempDir, "oversize-pts.txt");
            using (var fs = new FileStream(overPts, FileMode.Create, FileAccess.Write))
            {
                fs.SetLength(FfmpegVideoService.MaxPtsMetadataFileBytes + 1024);
            }
            Assert.Throws<InvalidOperationException>(() => FfmpegVideoService.TryReadLastPtsMetadata(overPts, out _, out _, out _));

            var bigOkPts = Path.Combine(_tempDir, "big-ok-pts.txt");
            var pad = new string('#', 100_000) + "\nframe:77   pts:98304     pts_time:8\n";
            File.WriteAllText(bigOkPts, pad, Encoding.UTF8);
            Assert.True(FfmpegVideoService.TryReadLastPtsMetadata(bigOkPts, out long pTicks, out double pTime, out int fNum));
            Assert.Equal(77, fNum);
            Assert.Equal(98304L, pTicks);
            Assert.Equal(8.0, pTime);
        }

        // ---------------------------------------------------------------------
        // T4: Attached-Document / Active-Scheduler Scrub Gesture + Real Disk JSON Reload
        // ---------------------------------------------------------------------

        [Fact]
        public async Task T4_InteractiveScrubGesture_ConsequentialSolveIsolation_AndDiskCacheScalarReload()
        {
            var clipPath = Path.Combine(_tempDir, "scrub-clip.mp4");
            File.Copy(_smokeH264, clipPath);
            var cacheFile = Path.Combine(_tempDir, "t4-cache.json");
            var cache = new RecipeCacheStore(cacheFile);
            var client = new RecordingMediaClient(_tempDir);

            var frameExt = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
                TestPreviewDebounceDelayMs = 15,
            };
            frameExt.CreateAttributes();
            var attrs = Assert.IsType<FrameExtractAttributes>(frameExt.Attributes);

            var sha = await ComputeShaAsync(clipPath);
            var vidTok = new MediaToken(
                MediaKind.Video,
                LoadVideoComponent.ComputeLocalSourceRecipeHash(clipPath),
                Role: "video",
                ArtifactKind: "imported_video",
                FilePath: clipPath)
            {
                ContentSha256 = sha,
            };

            // Wire upstream + consequential downstream solve hook so SafeExpireSolution drives real re-solve!
            var imgGen = new ImageGenerateComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            imgGen.CreateAttributes();

            int consequentialResolves = 0;
            var undoHistory = new Stack<double>();
            frameExt.TestOnScrubUndoRecorded = (prevT, _) => undoHistory.Push(prevT);
            frameExt.TestExpireSolutionHook = () =>
            {
                consequentialResolves++;
                var daF = new SimpleDataAccess(new object?[] { new VideoTokenGoo(vidTok), null, "Normalized", false, false });
                frameExt.RunTestSolvePass(new[] { daF });
                var outImg = Assert.IsType<ImageTokenGoo>(daF.Outputs[0]);
                var daG = new SimpleDataAccess(new object?[] { "scrub downstream", "gemini-2.5-flash-image", new[] { outImg }, null, "1:1", null, null, false, false });
                imgGen.RunTestSolvePass(new[] { daG });
            };

            // Initial solve + filmstrip load
            var daInit = new SimpleDataAccess(new object?[] { new VideoTokenGoo(vidTok), null, "Normalized", false, false });
            frameExt.RunTestSolvePass(new[] { daInit });
            if (frameExt.TestLastPreviewOrFilmstripTask != null)
                await frameExt.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));

            attrs.Pivot = new PointF(100f, 100f);
            attrs.ExpireLayout();
            attrs.PerformLayout();

            // Drive real GH_CanvasMouseEvent across ScrubTrackRect: Down(0.1) -> Move(0.4) -> Move(0.85) -> Up(0.85)
            var track = attrs.ScrubTrackRect;
            float x10 = track.X + track.Width * 0.10f;
            float x40 = track.X + track.Width * 0.40f;
            float x85 = track.X + track.Width * 0.85f;
            float midY = track.Y + track.Height * 0.5f;

            var downRes = attrs.RespondToMouseDown(null!, new GH_CanvasMouseEvent(new Point((int)x10, (int)midY), new PointF(x10, midY), MouseButtons.Left, 0, 1));
            Assert.Equal(GH_ObjectResponse.Capture, downRes);
            Assert.True(attrs.IsScrubbing);
            Assert.Equal(0, consequentialResolves); // No ExpireSolution during drag!

            attrs.RespondToMouseMove(null!, new GH_CanvasMouseEvent(new Point((int)x40, (int)midY), new PointF(x40, midY), MouseButtons.Left, 0, 0));
            Assert.InRange(frameExt.EffectiveDisplayPlayheadNormalized, 0.38, 0.42);
            Assert.Contains("0.40s", frameExt.BuildScrubReadoutText(), StringComparison.Ordinal);

            attrs.RespondToMouseMove(null!, new GH_CanvasMouseEvent(new Point((int)x85, (int)midY), new PointF(x85, midY), MouseButtons.Left, 0, 0));
            Assert.Empty(client.ImportedImages);
            Assert.Empty(client.StartedImageJobs);

            var upRes = attrs.RespondToMouseUp(null!, new GH_CanvasMouseEvent(new Point((int)x85, (int)midY), new PointF(x85, midY), MouseButtons.Left, 0, 1));
            Assert.Equal(GH_ObjectResponse.Release, upRes);
            Assert.False(attrs.IsScrubbing);
            Assert.InRange(frameExt.InteractivePlayheadT, 0.84, 0.86);
            Assert.Equal(1, consequentialResolves); // Commit actually drove consequential re-solve!

            if (frameExt.TestLastDebouncePreviewTask != null)
                await frameExt.TestLastDebouncePreviewTask.WaitAsync(TimeSpan.FromSeconds(15));

            // Still ZERO artifact uploads and ZERO paid API submits after scrub + debounce preview!
            Assert.Empty(client.ImportedImages);
            Assert.Empty(client.StartedImageJobs);

            // Undo recorded prior playhead position (0.0); verify round-trip back to 0.0 and commit 0.85 for Run test
            Assert.Single(undoHistory);
            Assert.InRange(undoHistory.Peek(), 0.0, 0.01);
            attrs.SimulateDragGestureForTest(0.1, new[] { 0.4 }, 0.85);

            // Wired Position overrides scrub completely and makes pointer clicks no-ops
            var dummySource = new Grasshopper.Kernel.Parameters.Param_Number();
            frameExt.Params.Input[1].AddSource(dummySource);
            Assert.True(frameExt.IsParametricControlled);
            var blockedRes = attrs.RespondToMouseDown(null!, new GH_CanvasMouseEvent(new Point((int)x10, (int)midY), new PointF(x10, midY), MouseButtons.Left, 0, 1));
            Assert.Equal(GH_ObjectResponse.Ignore, blockedRes);
            frameExt.Params.Input[1].RemoveAllSources();

            // Explicit Run triggers 1 PNG import at committed 0.85
            await frameExt.ExecuteNodeAsync(CancellationToken.None);
            Assert.Single(client.ImportedImages);

            // Real disk JSON persistence reload: open a BRAND-NEW RecipeCacheStore + BRAND-NEW FrameExtractComponent
            // with the REAL locator active, asserting ZERO FFmpeg invocations!
            GhMediaFfmpegJobRunner.ResetTestFfmpegInvocationCount();
            GhMediaFfmpegLocator.TestFfmpegPathOverride = () => _repoFfmpeg;

            var reloadedCache = new RecipeCacheStore(cacheFile);
            var reloadedFrame = new FrameExtractComponent
            {
                TestCacheStoreOverride = reloadedCache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            reloadedFrame.CreateAttributes();
            var daReload = new SimpleDataAccess(new object?[] { new VideoTokenGoo(vidTok), 0.85, "Normalized", false, false });
            reloadedFrame.RunTestSolvePass(new[] { daReload });
            if (reloadedFrame.TestLastPreviewOrFilmstripTask != null)
                await reloadedFrame.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(0, GhMediaFfmpegJobRunner.TestFfmpegInvocationCount);
            Assert.False(reloadedFrame.HasStaleOrUncachedWork);
            double recoveredTime = Assert.IsType<double>(daReload.Outputs[1]);
            int recoveredIdx = Assert.IsType<int>(daReload.Outputs[2]);
            double recoveredDur = Assert.IsType<double>(daReload.Outputs[3]);
            Assert.True(recoveredTime >= 0.65); // frame 2 on 3fps smoke (~0.667s)
            Assert.Equal(-1, recoveredIdx);
            Assert.InRange(recoveredDur, 0.9, 1.1);
            Assert.Single(client.ImportedImages); // No extra imports!

            // P2 #4: Reload verified local VideoToken WITHOUT FilePath after archiving -> extracts a brand-new uncached position cleanly!
            GhMediaFfmpegLocator.TestFfmpegPathOverride = () => _repoFfmpeg;
            var verifiedLoad = new LoadVideoComponent
            {
                TestCacheStoreOverride = reloadedCache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            verifiedLoad.CreateAttributes();
            var verifiedLocalTok = await SolveAndAwaitTokenAsync(verifiedLoad, clipPath);
            var strippedArch = new GH_LooseChunk("VerifiedReloadTok");
            new VideoTokenGoo(verifiedLocalTok).Write(strippedArch);
            var reloadedGoo = new VideoTokenGoo();
            Assert.True(reloadedGoo.Read(strippedArch));
            Assert.Null(reloadedGoo.Value!.FilePath);

            var frameNewPos = new FrameExtractComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(cacheFile),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            frameNewPos.CreateAttributes();
            frameNewPos.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { reloadedGoo, 0.35, "Normalized", false, false }) });
            await frameNewPos.ExecuteNodeAsync(CancellationToken.None);
            Assert.Equal(2, client.ImportedImages.Count);
        }

        private static async Task<MediaToken> SolveAndAwaitTokenAsync(LoadVideoComponent lv, string path)
        {
            lv.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { path, false, false }) });
            if (lv.TestLastBackgroundVerificationTask != null)
                await lv.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            var da2 = new SimpleDataAccess(new object?[] { path, false, false });
            lv.RunTestSolvePass(new[] { da2 });
            return Assert.IsType<VideoTokenGoo>(da2.Outputs[0]).Value!;
        }

        // ---------------------------------------------------------------------
        // T5: Archive Hygiene, Locator, Pre-Allocation Dimensions, Resolver, Freeze & Pager
        // ---------------------------------------------------------------------

        [Fact]
        public async Task T5_Security_ArchiveHygiene_Locator_PreDecodeDimensions_Resolver_AndFreeze()
        {
            // 1) Archive hygiene: component Write + pending + verified local VideoTokenGoo serialize ZERO path or filename!
            var secretPath = Path.Combine(_tempDir, "super-secret-client-clip.mp4");
            File.Copy(_smokeH264, secretPath);
            var archiveCache = new RecipeCacheStore(Path.Combine(_tempDir, "t5-archive-cache.json"));
            var archiveClient = new RecordingMediaClient(_tempDir);
            var lvArch = new LoadVideoComponent
            {
                TestCacheStoreOverride = archiveCache,
                TestMediaClientOverride = archiveClient,
                TestUiDispatcherOverride = a => a(),
            };
            lvArch.CreateAttributes();
            lvArch.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { secretPath, false, false }) });
            if (lvArch.TestLastBackgroundVerificationTask != null)
                await lvArch.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            var daVerified = new SimpleDataAccess(new object?[] { secretPath, false, false });
            lvArch.RunTestSolvePass(new[] { daVerified });
            var verifiedGoo = Assert.IsType<VideoTokenGoo>(daVerified.Outputs[0]);

            typeof(LoadVideoComponent)
                .GetField("_browsedVideoPath", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .SetValue(lvArch, secretPath);

            var compArchive = new GH_LooseChunk("LoadVideoSave");
            lvArch.Write(compArchive);
            Assert.False(compArchive.ItemExists("RookMedia_BrowsedVideoPath"));
            var frozenJson = compArchive.GetString("RookMedia_FrozenVideoSlotsJson");
            Assert.DoesNotContain("super-secret-client-clip", frozenJson, StringComparison.OrdinalIgnoreCase);

            var gooArch = new GH_LooseChunk("VerifiedTokSave");
            verifiedGoo.Write(gooArch);
            var serializedVerified = gooArch.GetString("TokenJson");
            Assert.DoesNotContain(secretPath, serializedVerified, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("super-secret-client-clip", serializedVerified, StringComparison.OrdinalIgnoreCase);

            // UNC path must fail validation in MediaBlobResolver before filesystem probing
            var uncTok = new MediaToken(MediaKind.Video, "unc-test", Role: "video", FilePath: @"\\evil-server\share\clip.mp4");
            await Assert.ThrowsAsync<ArgumentException>(() => MediaBlobResolver.ResolveMediaInputAsync(uncTok, archiveClient, archiveCache, CancellationToken.None));

            // Malicious ContentSha256 traversal key must remain contained inside filmstrips root
            var probeSmoke = await FfmpegVideoService.ProbeAsync(_smokeH264, CancellationToken.None);
            var evilFilmstripPaths = await FfmpegVideoService.EnsureFilmstripAsync(_smokeH264, "../../../../escape-attempt", probeSmoke, CancellationToken.None);
            var expectedFilmstripRoot = Path.GetFullPath(Path.Combine(GhMediaFfmpegJobRunner.GetPreviewsRootDir(), "filmstrips")) + Path.DirectorySeparatorChar;
            Assert.All(evilFilmstripPaths, p => Assert.StartsWith(expectedFilmstripRoot, Path.GetFullPath(p), StringComparison.OrdinalIgnoreCase));

            // 2) GhMediaFfmpegLocator: Rhino 9 manifest.txt pinning (1.9.2 exists on disk, manifest pins 1.9.1 rollback!)
            GhMediaFfmpegLocator.TestFfmpegPathOverride = null;
            var fakeAppData = Path.Combine(_tempDir, "AppData");
            var pkgBase = Path.Combine(fakeAppData, "McNeel", "Rhinoceros", "packages", "9.0", "Rook");
            var v91Ffmpeg = Path.Combine(pkgBase, "1.9.1", "ffmpeg", "ffmpeg.exe");
            var v92Ffmpeg = Path.Combine(pkgBase, "1.9.2", "ffmpeg", "ffmpeg.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(v91Ffmpeg)!);
            Directory.CreateDirectory(Path.GetDirectoryName(v92Ffmpeg)!);
            File.Copy(_repoFfmpeg, v91Ffmpeg);
            File.Copy(_repoFfmpeg, v92Ffmpeg);
            File.WriteAllText(Path.Combine(pkgBase, "manifest.txt"), "1.9.1\n");

            var resolvedR9 = GhMediaFfmpegLocator.ResolveFfmpegPath(
                new FfmpegLocatorEnvironment(9, fakeAppData, null, null, null),
                capabilityVerifierOverride: _ => true);
            Assert.Equal(Path.GetFullPath(v91Ffmpeg), resolvedR9, ignoreCase: true);

            // Reject traversal token in manifest.txt
            Assert.Null(GhMediaFfmpegLocator.ReadValidatedManifestVersion(CreateTempTextFile("bad-manifest.txt", "../evil")));

            // Rhino 8 AppData layout with TestFfmpegPathOverride == null
            var r8Ffmpeg = Path.Combine(fakeAppData, "McNeel", "Rhinoceros", "8.0", "Plug-ins", "RookNative", "ffmpeg", "ffmpeg.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(r8Ffmpeg)!);
            File.Copy(_repoFfmpeg, r8Ffmpeg);
            var resolvedR8 = GhMediaFfmpegLocator.ResolveFfmpegPath(
                new FfmpegLocatorEnvironment(8, fakeAppData, null, null, null),
                capabilityVerifierOverride: _ => true);
            Assert.Equal(Path.GetFullPath(r8Ffmpeg), resolvedR8, ignoreCase: true);

            // Missing filter rejection
            Assert.False(GhMediaFfmpegLocator.VerifyFiltersStdout("Filters:\n ... scale V->V Scale\n"));

            GhMediaFfmpegLocator.TestFfmpegPathOverride = () => _repoFfmpeg;

            // 3) Tall compressible 64x4096 PNG (< 4 MiB) rejected BEFORE bitmap decoder runs!
            var tallPng = Path.Combine(_tempDir, "tall-64x4096.png");
            using (var bmp = new Bitmap(64, 4096, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp)) g.Clear(Color.Black);
                bmp.Save(tallPng, ImageFormat.Png);
            }
            Assert.True(new FileInfo(tallPng).Length < FfmpegVideoService.MaxPreviewPngBytes);

            int decoderInvocations = 0;
            ImageCodecHelper.TestOnScaledFileDecodeInvoked = () => Interlocked.Increment(ref decoderInvocations);
            Assert.Throws<InvalidOperationException>(() => FfmpegVideoService.LoadValidatedPreviewBitmap(tallPng));
            Assert.Equal(0, decoderInvocations);

            // Real canvas FrameExtract UpdatePreviewFromTokens AND REAL PAGER CLICK paths MUST reject tall 64x4096 PNG before decoder runs!
            var validSmallPng = Path.Combine(_tempDir, "valid-64x64.png");
            using (var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp)) g.Clear(Color.CadetBlue);
                bmp.Save(validSmallPng, ImageFormat.Png);
            }

            var tallCache = new RecipeCacheStore(Path.Combine(_tempDir, "t5-tall-cache.json"));
            var goodPageArtId = Guid.NewGuid();
            var goodPageVid = new MediaToken(MediaKind.Video, "good-vid-recipe", ArtifactId: goodPageArtId, Role: "video", ArtifactKind: "imported_video", FilePath: null);
            var goodPlannedHash = RecipeHasher.Compute("frame_extract", new Dictionary<string, object?>
            {
                ["mode"] = "Normalized",
                ["pos"] = (0.25).ToString("R", CultureInfo.InvariantCulture),
            }, new[] { goodPageVid });
            var goodParentSig = RecipeHasher.ComputeParentSignature(new[] { ((Guid?)goodPageArtId, (string?)"video") });
            var goodMatKey = RecipeHasher.ComputeMaterializedCacheKey(goodPlannedHash, goodParentSig);
            tallCache.Put(
                goodMatKey,
                new MediaToken(MediaKind.Image, goodPlannedHash, ArtifactId: Guid.NewGuid(), Role: "image", ArtifactKind: "imported_image", PreviewImagePath: validSmallPng),
                goodParentSig);

            var tallArtId = Guid.NewGuid();
            var tallVid = new MediaToken(MediaKind.Video, "tall-vid-recipe", ArtifactId: tallArtId, Role: "video", ArtifactKind: "imported_video", FilePath: null);
            var tallPlannedHash = RecipeHasher.Compute("frame_extract", new Dictionary<string, object?>
            {
                ["mode"] = "Normalized",
                ["pos"] = (0.25).ToString("R", CultureInfo.InvariantCulture),
            }, new[] { tallVid });
            var tallParentSig = RecipeHasher.ComputeParentSignature(new[] { ((Guid?)tallArtId, (string?)"video") });
            var tallMatKey = RecipeHasher.ComputeMaterializedCacheKey(tallPlannedHash, tallParentSig);
            tallCache.Put(
                tallMatKey,
                new MediaToken(MediaKind.Image, tallPlannedHash, ArtifactId: Guid.NewGuid(), Role: "image", ArtifactKind: "imported_image", PreviewImagePath: tallPng),
                tallParentSig);

            var badPosterFrame = new FrameExtractComponent
            {
                TestCacheStoreOverride = tallCache,
                TestMediaClientOverride = archiveClient,
                TestUiDispatcherOverride = a => a(),
            };
            badPosterFrame.CreateAttributes();
            var badPosterAttrs = Assert.IsType<FrameExtractAttributes>(badPosterFrame.Attributes);
            badPosterAttrs.Pivot = new PointF(50f, 50f);
            badPosterAttrs.ExpireLayout();
            badPosterAttrs.PerformLayout();

            var daGoodPage = new SimpleDataAccess(new object?[] { new VideoTokenGoo(goodPageVid), 0.25, "Normalized", false, false });
            var daTall = new SimpleDataAccess(new object?[] { new VideoTokenGoo(tallVid), 0.25, "Normalized", false, false });
            badPosterFrame.RunTestSolvePass(new[] { daGoodPage, daTall });
            if (badPosterFrame.RuntimeState.TestLastThumbnailLoadTask != null)
                await badPosterFrame.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(badPosterFrame.RuntimeState.GetThumbnailForUiThread()); // Page 0 loaded cleanly!

            // Reset decoder invocation counter, then click '>' pager button to move from Page 0 -> Page 1 (64x4096 bomb)!
            Interlocked.Exchange(ref decoderInvocations, 0);
            badPosterAttrs.RespondToMouseDown(null!, new GH_CanvasMouseEvent(
                new Point((int)badPosterAttrs.NextPageRect.X + 4, (int)badPosterAttrs.NextPageRect.Y + 4),
                new PointF(badPosterAttrs.NextPageRect.X + 4, badPosterAttrs.NextPageRect.Y + 4),
                MouseButtons.Left, 0, 1));
            if (badPosterFrame.RuntimeState.TestLastThumbnailLoadTask != null)
                await badPosterFrame.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, badPosterFrame.RuntimeState.CurrentPageIndex);
            Assert.Equal(0, decoderInvocations);
            Assert.Null(badPosterFrame.RuntimeState.GetThumbnailForUiThread());

            // Non-null ArtifactId + spoofed UNC FilePath must NOT touch UNC path and resolves cleanly from Gallery endpoint
            var spoofClient = new RecordingMediaClient(_tempDir, cannedVideoPath: _smokeH264);
            var spoofVidId = spoofClient.RegisterRolelessVideo(_smokeH264, "imported_video");
            var spoofTok = new MediaToken(MediaKind.Video, "spoof-unc-gallery", ArtifactId: spoofVidId, Role: "video", FilePath: @"\\evil-server\share\spoof.mp4");
            var resolvedSpoof = await MediaBlobResolver.ResolveMediaInputAsync(spoofTok, spoofClient, tallCache, CancellationToken.None);
            Assert.Equal(spoofVidId, resolvedSpoof.ArtifactId);
            Assert.Equal(_smokeH264, resolvedSpoof.BlobPath);

            // FrameExtract must reject Video-kind tokens carrying a non-"video" role + spoofed path!
            var wrongRoleFrame = new FrameExtractComponent
            {
                TestCacheStoreOverride = tallCache,
                TestMediaClientOverride = spoofClient,
                TestUiDispatcherOverride = a => a(),
            };
            wrongRoleFrame.CreateAttributes();
            var wrongRoleTok = new MediaToken(MediaKind.Video, "wrong-role-video", ArtifactId: spoofVidId, Role: "end_frame", FilePath: @"\\evil-server\share\spoof.mp4");
            var daWrongRole = new SimpleDataAccess(new object?[] { new VideoTokenGoo(wrongRoleTok), 0.25, "Normalized", false, false });
            wrongRoleFrame.RunTestSolvePass(new[] { daWrongRole });
            Assert.True(wrongRoleFrame.HasValidationError);
            Assert.Contains("role", Assert.IsType<string>(daWrongRole.Outputs[5]), StringComparison.OrdinalIgnoreCase);

            // Video-kind token with empty Role: "" must normalize to "video" cleanly across preview/execution without touching spoofed UNC path!
            var emptyRoleClient = new RecordingMediaClient(_tempDir, cannedVideoPath: _smokeH264);
            var emptyRoleVidId = emptyRoleClient.RegisterRolelessVideo(_smokeH264, "imported_video");
            var emptyRoleFrame = new FrameExtractComponent
            {
                TestCacheStoreOverride = tallCache,
                TestMediaClientOverride = emptyRoleClient,
                TestUiDispatcherOverride = a => a(),
            };
            emptyRoleFrame.CreateAttributes();
            var emptyRoleTok = new MediaToken(MediaKind.Video, "empty-role-video", ArtifactId: emptyRoleVidId, Role: "", FilePath: @"\\evil-server\share\spoof.mp4");
            var daEmptyRole = new SimpleDataAccess(new object?[] { new VideoTokenGoo(emptyRoleTok), 0.5, "Normalized", false, false });
            emptyRoleFrame.RunTestSolvePass(new[] { daEmptyRole });
            Assert.False(emptyRoleFrame.HasValidationError);
            if (emptyRoleFrame.TestLastPreviewOrFilmstripTask != null)
                await emptyRoleFrame.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));
            if (emptyRoleFrame.RuntimeState.TestLastThumbnailLoadTask != null)
                await emptyRoleFrame.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(emptyRoleFrame.RuntimeState.GetThumbnailForUiThread());

            // Warm HD (>512px) extracted frame retains bounded <=512px card thumbnail with 0 FFmpeg calls
            var hdPngPath = Path.Combine(_tempDir, "hd-1920x1080.png");
            using (var bmp = new Bitmap(1920, 1080, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp)) g.Clear(Color.DarkSlateBlue);
                bmp.Save(hdPngPath, ImageFormat.Png);
            }
            var hdClient = new RecordingMediaClient(_tempDir);
            var hdScaledPreview = FfmpegVideoService.SaveScaledPreviewPngFromFullResBytes(
                "hd-warm-preview-key",
                File.ReadAllBytes(hdPngPath));
            var hdPreviewDims = ImageCodecHelper.ReadImageDimensions(hdScaledPreview);
            Assert.True(hdPreviewDims.Width <= FfmpegVideoService.MaxPreviewEdgePx && hdPreviewDims.Height <= FfmpegVideoService.MaxPreviewEdgePx);

            var hdArtId = Guid.NewGuid();
            var hdVid = new MediaToken(MediaKind.Video, "hd-vid-recipe", ArtifactId: hdArtId, Role: "video", ArtifactKind: "imported_video");
            var hdPlanned = RecipeHasher.Compute("frame_extract", new Dictionary<string, object?>
            {
                ["mode"] = "Normalized",
                ["pos"] = (0.5).ToString("R", CultureInfo.InvariantCulture),
            }, new[] { hdVid });
            var hdParentSig = RecipeHasher.ComputeParentSignature(new[] { ((Guid?)hdArtId, (string?)"video") });
            var hdMatKey = RecipeHasher.ComputeMaterializedCacheKey(hdPlanned, hdParentSig);
            tallCache.Put(
                hdMatKey,
                new MediaToken(MediaKind.Image, hdPlanned, ArtifactId: Guid.NewGuid(), Role: "image", ArtifactKind: "imported_image", FilePath: hdPngPath, PreviewImagePath: hdScaledPreview),
                hdParentSig);

            GhMediaFfmpegJobRunner.ResetTestFfmpegInvocationCount();
            var hdWarmFrame = new FrameExtractComponent
            {
                TestCacheStoreOverride = tallCache,
                TestMediaClientOverride = hdClient,
                TestUiDispatcherOverride = a => a(),
            };
            hdWarmFrame.CreateAttributes();
            var daHdWarm = new SimpleDataAccess(new object?[] { new VideoTokenGoo(hdVid), 0.5, "Normalized", false, false });
            hdWarmFrame.RunTestSolvePass(new[] { daHdWarm });
            if (hdWarmFrame.RuntimeState.TestLastThumbnailLoadTask != null)
                await hdWarmFrame.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(hdWarmFrame.RuntimeState.GetThumbnailForUiThread());
            Assert.Equal(0, GhMediaFfmpegJobRunner.TestFfmpegInvocationCount);

            // Evict/delete the 64-file preview PNG cache: cache MUST keep materialized HD image entry and regenerate bounded card thumbnail with 0 FFmpeg!
            File.Delete(hdScaledPreview);
            var hdWarmFrameRegen = new FrameExtractComponent
            {
                TestCacheStoreOverride = tallCache,
                TestMediaClientOverride = hdClient,
                TestUiDispatcherOverride = a => a(),
            };
            hdWarmFrameRegen.CreateAttributes();
            var daHdWarmRegen = new SimpleDataAccess(new object?[] { new VideoTokenGoo(hdVid), 0.5, "Normalized", false, false });
            hdWarmFrameRegen.RunTestSolvePass(new[] { daHdWarmRegen });
            Assert.Equal("Cached", Assert.IsType<string>(daHdWarmRegen.Outputs[5]));
            if (hdWarmFrameRegen.TestLastPreviewOrFilmstripTask != null)
                await hdWarmFrameRegen.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(10));
            if (hdWarmFrameRegen.RuntimeState.TestLastThumbnailLoadTask != null)
                await hdWarmFrameRegen.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
            var regenThumb = hdWarmFrameRegen.RuntimeState.GetThumbnailForUiThread();
            Assert.NotNull(regenThumb);
            Assert.True(regenThumb!.Width <= FfmpegVideoService.MaxPreviewEdgePx && regenThumb.Height <= FfmpegVideoService.MaxPreviewEdgePx);
            Assert.Equal(0, GhMediaFfmpegJobRunner.TestFfmpegInvocationCount);

            // 4) Unified IsVideoArtifactKind across RookMediaHttpClient & MediaBlobResolver
            Assert.True(RookMediaHttpClient.IsVideoArtifactKind("imported_video"));
            Assert.True(RookMediaHttpClient.IsVideoArtifactKind("generated_video"));
            Assert.False(RookMediaHttpClient.IsVideoArtifactKind("imported_image"));
        }

        [Fact]
        public async Task T5B_ProbeFilenameDecoy_ResolverEnvelope_AndPositionalFreezeHole()
        {
            // Filename decoy 1920x1080-review.mp4 on 64x64 clip probes 64x64 cleanly
            var decoyPath = Path.Combine(_tempDir, "1920x1080-review.mp4");
            File.Copy(_smokeH264, decoyPath);
            var probe = await FfmpegVideoService.ProbeAsync(decoyPath, CancellationToken.None);
            Assert.Equal(64, probe.Width);
            Assert.Equal(64, probe.Height);

            // Corrupted / non-media input throws explicitly (exit 1 without valid streams must NOT pass!)
            var corruptPath = Path.Combine(_tempDir, "not-a-video.mp4");
            File.WriteAllText(corruptPath, "not actually an mp4 container");
            await Assert.ThrowsAsync<InvalidOperationException>(() => FfmpegVideoService.ProbeAsync(corruptPath, CancellationToken.None));

            // MediaBlobResolver on role-less imported_video envelope
            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "t5b-cache.json"));
            var client = new RecordingMediaClient(_tempDir, cannedVideoPath: _smokeH264);
            var importedVidId = client.RegisterRolelessVideo(_smokeH264, "imported_video");
            var vidToken = new MediaToken(MediaKind.Video, "r1", ArtifactId: importedVidId, Role: "video");
            var resolved = await MediaBlobResolver.ResolveMediaInputAsync(vidToken, client, cache, CancellationToken.None);
            Assert.Equal(importedVidId, resolved.ArtifactId);
            Assert.Equal("video", resolved.Role);
            Assert.Equal(_smokeH264, resolved.BlobPath);

            // Corrupted Freeze digest/extension rejection
            var badFreezeArchive = new GH_LooseChunk("BadFreeze");
            badFreezeArchive.SetBoolean("RookMedia_IsFrozenButton", true);
            badFreezeArchive.SetString("RookMedia_FrozenVideoSlotsJson",
                "[{\"Token\":{\"Kind\":2,\"RecipeHash\":\"x\"},\"ContentSha256\":\"../../etc/passwd\",\"Extension\":\".exe\",\"DurationSec\":1,\"Fps\":3,\"Dimensions\":\"64x64\"}]");
            var loadCheck = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            loadCheck.CreateAttributes();
            loadCheck.Read(badFreezeArchive);
            var daBad = new SimpleDataAccess(new object?[] { null, false, false });
            loadCheck.RunTestSolvePass(new[] { daBad });
            Assert.Contains("Frozen", Assert.IsType<string>(daBad.Outputs[5]));

            // Positional [clipA, null, clipB] Freeze across source deletion + Archive reload
            var clipA = Path.Combine(_tempDir, "freeze-a.mp4");
            var clipB = Path.Combine(_tempDir, "freeze-b.webm");
            File.Copy(_smokeH264, clipA);
            File.Copy(_smokeVp9, clipB);

            var loadFreeze = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            loadFreeze.CreateAttributes();

            // Solve 3 positional slots [clipA, "", clipB] & verify
            var s0 = new SimpleDataAccess(new object?[] { clipA, false, false });
            var s1 = new SimpleDataAccess(new object?[] { null, false, false });
            var s2 = new SimpleDataAccess(new object?[] { clipB, false, false });
            loadFreeze.RunTestSolvePass(new[] { s0, s1, s2 });
            if (loadFreeze.TestLastBackgroundVerificationTask != null)
                await loadFreeze.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            loadFreeze.RunTestSolvePass(new[] {
                new SimpleDataAccess(new object?[] { clipA, false, false }),
                new SimpleDataAccess(new object?[] { null, false, false }),
                new SimpleDataAccess(new object?[] { clipB, false, false }),
            });

            // Enable Freeze -> awaits async copy off UI thread, verify newly created files in isolated store, then delete sources!
            var freezeStoreDir = VideoFreezeStore.GetStoreRoot();
            Assert.True(!Directory.Exists(freezeStoreDir) || Directory.GetFiles(freezeStoreDir).Length == 0);
            var expectedFreezeA = Path.Combine(freezeStoreDir, $"{Assert.IsType<VideoTokenGoo>(s0.Outputs[0]).Value?.ContentSha256 ?? await ComputeShaAsync(clipA)}.mp4");
            var expectedFreezeB = Path.Combine(freezeStoreDir, $"{Assert.IsType<VideoTokenGoo>(s2.Outputs[0]).Value?.ContentSha256 ?? await ComputeShaAsync(clipB)}.webm");

            loadFreeze.OnFreezeToggled();
            if (loadFreeze.TestLastFreezeCopyTask != null)
                await loadFreeze.TestLastFreezeCopyTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(File.Exists(expectedFreezeA));
            Assert.True(File.Exists(expectedFreezeB));
            File.Delete(clipA);
            File.Delete(clipB);

            var archiveFreeze = new GH_LooseChunk("FreezeSave");
            loadFreeze.Write(archiveFreeze);

            var reopenedLoad = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            reopenedLoad.CreateAttributes();
            reopenedLoad.Read(archiveFreeze);

            var r0 = new SimpleDataAccess(new object?[] { clipA, false, false });
            var r1 = new SimpleDataAccess(new object?[] { null, false, false });
            var r2 = new SimpleDataAccess(new object?[] { clipB, false, false });
            reopenedLoad.RunTestSolvePass(new[] { r0, r1, r2 });
            if (reopenedLoad.TestLastFreezeVerifyTask != null)
                await reopenedLoad.TestLastFreezeVerifyTask.WaitAsync(TimeSpan.FromSeconds(15));

            r0 = new SimpleDataAccess(new object?[] { clipA, false, false });
            r1 = new SimpleDataAccess(new object?[] { null, false, false });
            r2 = new SimpleDataAccess(new object?[] { clipB, false, false });
            reopenedLoad.RunTestSolvePass(new[] { r0, r1, r2 });

            var tok0 = Assert.IsType<VideoTokenGoo>(r0.Outputs[0]).Value!;
            Assert.NotNull(tok0.FilePath);
            Assert.True(File.Exists(tok0.FilePath!));
            Assert.Contains("no cached item", Assert.IsType<string>(r1.Outputs[5]), StringComparison.OrdinalIgnoreCase);
            var tok2 = Assert.IsType<VideoTokenGoo>(r2.Outputs[0]).Value!;
            Assert.NotNull(tok2.FilePath);
            Assert.True(File.Exists(tok2.FilePath!));

            // Freeze input PIN rising edge on [clipA2, null, clipB2] + edited original file on disk ->
            // FrameExtract STILL extracts cleanly from intact frozen copy!
            var clipA2 = Path.Combine(_tempDir, "freeze-pin-a.mp4");
            var clipB2 = Path.Combine(_tempDir, "freeze-pin-b.webm");
            File.Copy(_smokeH264, clipA2);
            File.Copy(_smokeVp9, clipB2);

            var pinFreeze = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            pinFreeze.CreateAttributes();
            pinFreeze.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { clipA2, false, false }),
                new SimpleDataAccess(new object?[] { null, false, false }),
                new SimpleDataAccess(new object?[] { clipB2, false, false }),
            });
            if (pinFreeze.TestLastBackgroundVerificationTask != null)
                await pinFreeze.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            pinFreeze.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { clipA2, false, false }),
                new SimpleDataAccess(new object?[] { null, false, false }),
                new SimpleDataAccess(new object?[] { clipB2, false, false }),
            });

            // Now raise Freeze pin to true on all slots: must retain _lastReplayableSlots across copy & verify!
            pinFreeze.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { clipA2, false, true }),
                new SimpleDataAccess(new object?[] { null, false, true }),
                new SimpleDataAccess(new object?[] { clipB2, false, true }),
            });
            if (pinFreeze.TestLastFreezeCopyTask != null)
                await pinFreeze.TestLastFreezeCopyTask.WaitAsync(TimeSpan.FromSeconds(15));

            // Corrupt/overwrite the ORIGINAL clipA2 on disk AFTER Freeze copied the intact clip!
            File.WriteAllBytes(clipA2, Encoding.UTF8.GetBytes("edited-corrupted-original-file"));
            var pf0 = new SimpleDataAccess(new object?[] { clipA2, false, true });
            var pf1 = new SimpleDataAccess(new object?[] { null, false, true });
            var pf2 = new SimpleDataAccess(new object?[] { clipB2, false, true });
            pinFreeze.RunTestSolvePass(new[] { pf0, pf1, pf2 });

            var pinFrozenTok0 = Assert.IsType<VideoTokenGoo>(pf0.Outputs[0]).Value!;
            Assert.NotNull(pinFrozenTok0.FilePath);
            Assert.NotEqual(Path.GetFullPath(clipA2), Path.GetFullPath(pinFrozenTok0.FilePath!));
            Assert.Equal("Frozen", Assert.IsType<string>(pf0.Outputs[5]));
            Assert.Contains("no cached item", Assert.IsType<string>(pf1.Outputs[5]), StringComparison.OrdinalIgnoreCase);

            var frameFrozenExt = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            frameFrozenExt.CreateAttributes();
            frameFrozenExt.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { new VideoTokenGoo(pinFrozenTok0), 0.5, "Normalized", false, false }) });
            await frameFrozenExt.ExecuteNodeAsync(CancellationToken.None);
            Assert.Single(client.ImportedImages);
            if (frameFrozenExt.TestLastPreviewOrFilmstripTask != null)
                await frameFrozenExt.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));
            if (frameFrozenExt.RuntimeState.TestLastThumbnailLoadTask != null)
                await frameFrozenExt.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));

            // Reopen a Freeze-PIN .gh archive after deleting originals: MUST preserve _frozenVideoSlots cleanly!
            File.Delete(clipA2);
            File.Delete(clipB2);
            var pinArchive = new GH_LooseChunk("PinFreezeSave");
            pinFreeze.Write(pinArchive);
            var reopenedPinFreeze = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            reopenedPinFreeze.CreateAttributes();
            reopenedPinFreeze.Read(pinArchive);
            reopenedPinFreeze.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { clipA2, false, true }),
                new SimpleDataAccess(new object?[] { null, false, true }),
                new SimpleDataAccess(new object?[] { clipB2, false, true }),
            });
            if (reopenedPinFreeze.TestLastFreezeVerifyTask != null)
                await reopenedPinFreeze.TestLastFreezeVerifyTask.WaitAsync(TimeSpan.FromSeconds(15));
            var rp0 = new SimpleDataAccess(new object?[] { clipA2, false, true });
            var rp1 = new SimpleDataAccess(new object?[] { null, false, true });
            var rp2 = new SimpleDataAccess(new object?[] { clipB2, false, true });
            reopenedPinFreeze.RunTestSolvePass(new[] { rp0, rp1, rp2 });
            var replayedPinTok0 = Assert.IsType<VideoTokenGoo>(rp0.Outputs[0]).Value!;
            Assert.Equal("Frozen", Assert.IsType<string>(rp0.Outputs[5]));
            Assert.NotNull(replayedPinTok0.FilePath);
            Assert.Equal("Frozen", Assert.IsType<string>(rp2.Outputs[5]));

            // Internalize frozen replay token (Write/Read strips FilePath) -> FrameExtract still extracts a new position from Freeze store!
            var internalizedFrozenChunk = new GH_LooseChunk("InternalizedFrozenTok");
            new VideoTokenGoo(replayedPinTok0).Write(internalizedFrozenChunk);
            var internalizedFrozenGoo = new VideoTokenGoo();
            Assert.True(internalizedFrozenGoo.Read(internalizedFrozenChunk));
            Assert.Null(internalizedFrozenGoo.Value!.FilePath);
            Assert.NotNull(internalizedFrozenGoo.Value!.ContentSha256);

            var frameInternalizedFrozen = new FrameExtractComponent
            {
                TestCacheStoreOverride = new RecipeCacheStore(Path.Combine(_tempDir, "empty-frozen-extract-cache.json")),
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            frameInternalizedFrozen.CreateAttributes();
            frameInternalizedFrozen.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { internalizedFrozenGoo, 0.25, "Normalized", false, false }) });
            await frameInternalizedFrozen.ExecuteNodeAsync(CancellationToken.None);
            Assert.Equal(2, client.ImportedImages.Count);
            if (frameInternalizedFrozen.TestLastPreviewOrFilmstripTask != null)
                await frameInternalizedFrozen.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));
            if (frameInternalizedFrozen.RuntimeState.TestLastThumbnailLoadTask != null)
                await frameInternalizedFrozen.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));

            // Rising Run pin retries a frozen replay failure after restoring the frozen store file (same Length & LastWriteTimeUtc!)
            var brokenPinStorePath = replayedPinTok0.FilePath!;
            var origStoreMtime = File.GetLastWriteTimeUtc(brokenPinStorePath);
            var backupBytes = File.ReadAllBytes(brokenPinStorePath);
            var sameLenCorrupt = (byte[])backupBytes.Clone();
            sameLenCorrupt[sameLenCorrupt.Length / 2] ^= 0x5A;
            File.WriteAllBytes(brokenPinStorePath, sameLenCorrupt);
            File.SetLastWriteTimeUtc(brokenPinStorePath, origStoreMtime);

            var failedPinCheck = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            failedPinCheck.CreateAttributes();
            failedPinCheck.Read(pinArchive);
            failedPinCheck.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { clipA2, false, true }),
                new SimpleDataAccess(new object?[] { null, false, true }),
                new SimpleDataAccess(new object?[] { clipB2, false, true }),
            });
            if (failedPinCheck.TestLastFreezeVerifyTask != null)
                await failedPinCheck.TestLastFreezeVerifyTask.WaitAsync(TimeSpan.FromSeconds(15));
            failedPinCheck.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { clipA2, false, true }),
                new SimpleDataAccess(new object?[] { null, false, true }),
                new SimpleDataAccess(new object?[] { clipB2, false, true }),
            });
            Assert.True(failedPinCheck.HasValidationError);

            // Restore original bytes with IDENTICAL length and mtime so only Run pin edge triggers re-verification!
            File.WriteAllBytes(brokenPinStorePath, backupBytes);
            File.SetLastWriteTimeUtc(brokenPinStorePath, origStoreMtime);
            failedPinCheck.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { clipA2, true, true }), // Run pin rising edge while Freeze is active!
                new SimpleDataAccess(new object?[] { null, false, true }),
                new SimpleDataAccess(new object?[] { clipB2, false, true }),
            });
            Assert.False(failedPinCheck.HasValidationError);
            failedPinCheck.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { clipA2, true, true }),
                new SimpleDataAccess(new object?[] { null, false, true }),
                new SimpleDataAccess(new object?[] { clipB2, false, true }),
            });
            if (failedPinCheck.TestLastFreezeVerifyTask != null)
                await failedPinCheck.TestLastFreezeVerifyTask.WaitAsync(TimeSpan.FromSeconds(15));
            var recoveredPinOut = new SimpleDataAccess(new object?[] { clipA2, true, true });
            failedPinCheck.RunTestSolvePass(new[]
            {
                recoveredPinOut,
                new SimpleDataAccess(new object?[] { null, false, true }),
                new SimpleDataAccess(new object?[] { clipB2, false, true }),
            });
            Assert.Equal("Frozen", Assert.IsType<string>(recoveredPinOut.Outputs[5]));

            // Failed Freeze PIN copy must suppress stale _frozenVideoSlots replay on subsequent solve while Freeze pin remains high!
            var pinFailA = Path.Combine(_tempDir, "pin-fail-a.mp4");
            var pinFailB = Path.Combine(_tempDir, "pin-fail-b.webm");
            File.Copy(_smokeH264, pinFailA);
            File.Copy(_smokeVp9, pinFailB);
            var pinFailLoad = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            pinFailLoad.CreateAttributes();
            await SolveAndAwaitTokenAsync(pinFailLoad, pinFailA);
            pinFailLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { pinFailA, false, true }) }); // Freeze A
            if (pinFailLoad.TestLastFreezeCopyTask != null)
                await pinFailLoad.TestLastFreezeCopyTask.WaitAsync(TimeSpan.FromSeconds(15));
            pinFailLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { pinFailB, false, false }) }); // Unfreeze -> verify B
            if (pinFailLoad.TestLastBackgroundVerificationTask != null)
                await pinFailLoad.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            pinFailLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { pinFailB, false, false }) });
            File.Delete(pinFailB); // Remove B before raising Freeze pin!
            pinFailLoad.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { pinFailB, false, true }) });
            if (pinFailLoad.TestLastFreezeCopyTask != null)
                await pinFailLoad.TestLastFreezeCopyTask.WaitAsync(TimeSpan.FromSeconds(15));
            var daPostFailPin = new SimpleDataAccess(new object?[] { pinFailB, false, true });
            pinFailLoad.RunTestSolvePass(new[] { daPostFailPin });
            Assert.True(pinFailLoad.HasValidationError);
            Assert.DoesNotContain("Frozen", Assert.IsType<string>(daPostFailPin.Outputs[5]), StringComparison.OrdinalIgnoreCase);

            // Missing source before async Freeze copy MUST abort Freeze instead of publishing broken snapshot!
            var disappearingClip = Path.Combine(_tempDir, "disappearing-freeze.mp4");
            File.Copy(_smokeH264, disappearingClip);
            var missingSrcFreeze = new LoadVideoComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            missingSrcFreeze.CreateAttributes();
            missingSrcFreeze.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { disappearingClip, false, false }) });
            if (missingSrcFreeze.TestLastBackgroundVerificationTask != null)
                await missingSrcFreeze.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));
            missingSrcFreeze.RunTestSolvePass(new[] { new SimpleDataAccess(new object?[] { disappearingClip, false, false }) });
            File.Delete(disappearingClip);
            missingSrcFreeze.OnFreezeToggled();
            if (missingSrcFreeze.TestLastFreezeCopyTask != null)
                await missingSrcFreeze.TestLastFreezeCopyTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(missingSrcFreeze.IsFrozen);
            Assert.Contains("Cannot freeze", missingSrcFreeze.RuntimeState.StatusText, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task T5C_MultiItemPager_ShrinkSync_RapidSwitch_StepButtons_AndDisposeMidDecode()
        {
            var clipA = Path.Combine(_tempDir, "pager-a.mp4");
            var clipB = Path.Combine(_tempDir, "pager-b.webm");
            File.Copy(_smokeH264, clipA);
            // Build clipB with distinct 2.00s duration so pager switch assertions cannot confuse clipA (1.00s) and clipB (2.00s)!
            SyntheticWebmVfrFixtureBuilder.BuildFromSmokeVp9(
                _smokeVp9,
                clipB,
                clusterStartMs: 0,
                frameOffsetsMs: new short[] { 0, 1000, 1500 },
                durationMs: 2000.0);

            var shaA = await ComputeShaAsync(clipA);
            var shaB = await ComputeShaAsync(clipB);
            var tokA = new MediaToken(MediaKind.Video, LoadVideoComponent.ComputeLocalSourceRecipeHash(clipA), Role: "video", ArtifactKind: "imported_video", FilePath: clipA) { ContentSha256 = shaA };
            var tokBad = new MediaToken(MediaKind.Image, "not-a-video", Role: "image");
            var tokB = new MediaToken(MediaKind.Video, LoadVideoComponent.ComputeLocalSourceRecipeHash(clipB), Role: "video", ArtifactKind: "imported_video", FilePath: clipB) { ContentSha256 = shaB };

            var cache = new RecipeCacheStore(Path.Combine(_tempDir, "t5c-cache.json"));
            var client = new RecordingMediaClient(_tempDir);
            var fe = new FrameExtractComponent
            {
                TestCacheStoreOverride = cache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
                TestPreviewDebounceDelayMs = 15,
            };
            fe.CreateAttributes();
            var attrs = Assert.IsType<FrameExtractAttributes>(fe.Attributes);
            attrs.Pivot = new PointF(50f, 50f);
            attrs.ExpireLayout();
            attrs.PerformLayout();

            // [A, invalid, B] -> slot 1 errors cleanly without breaking valid slots A & B
            fe.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { new VideoTokenGoo(tokA), 0.0, "Normalized", false, false }),
                new SimpleDataAccess(new object?[] { tokBad, 0.0, "Normalized", false, false }),
                new SimpleDataAccess(new object?[] { new VideoTokenGoo(tokB), 0.5, "Normalized", false, false }),
            });
            Assert.True(fe.HasValidationError);
            Assert.Equal(2, fe.RuntimeState.OutputTokens.Count); // A and B

            // Switch to B first and confirm 2.00s duration readout, then rapid A -> B -> A settles on A's 1.00s!
            fe.RuntimeState.StepPage(1);
            fe.OnPageChanged(fe.RuntimeState.CurrentPageIndex);
            if (fe.TestLastPreviewOrFilmstripTask != null)
                await fe.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Contains("2.00s", fe.BuildScrubReadoutText(), StringComparison.Ordinal);

            fe.RuntimeState.StepPage(-1);
            fe.OnPageChanged(fe.RuntimeState.CurrentPageIndex);
            fe.RuntimeState.StepPage(1);
            fe.OnPageChanged(fe.RuntimeState.CurrentPageIndex);
            Assert.Equal(1, fe.RuntimeState.CurrentPageIndex);
            fe.RuntimeState.StepPage(-1);
            fe.OnPageChanged(fe.RuntimeState.CurrentPageIndex);
            Assert.Equal(0, fe.RuntimeState.CurrentPageIndex);

            if (fe.TestLastPreviewOrFilmstripTask != null)
                await fe.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));
            if (fe.RuntimeState.TestLastThumbnailLoadTask != null)
                await fe.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(fe.RuntimeState.GetThumbnailForUiThread());
            Assert.Contains("1.00s", fe.BuildScrubReadoutText(), StringComparison.Ordinal);
            Assert.DoesNotContain("2.00s", fe.BuildScrubReadoutText(), StringComparison.Ordinal);

            // Missing preview file on page B MUST clear page A's previous thumbnail instead of keeping stale A pixels!
            var pagerSmallPng = Path.Combine(_tempDir, "pager-valid-64.png");
            var pagerMissingPng = Path.Combine(_tempDir, "pager-deleted-after-solve-64.png");
            using (var bmp = new Bitmap(64, 64, PixelFormat.Format32bppArgb))
            {
                using (var g = Graphics.FromImage(bmp)) g.Clear(Color.Teal);
                bmp.Save(pagerSmallPng, ImageFormat.Png);
                bmp.Save(pagerMissingPng, ImageFormat.Png);
            }
            var missingCache = new RecipeCacheStore(Path.Combine(_tempDir, "t5c-missing-cache.json"));
            var pArtA = Guid.NewGuid();
            var pArtB = Guid.NewGuid();
            var pVidA = new MediaToken(MediaKind.Video, "p-a", ArtifactId: pArtA, Role: "video", ArtifactKind: "imported_video");
            var pVidB = new MediaToken(MediaKind.Video, "p-b", ArtifactId: pArtB, Role: "video", ArtifactKind: "imported_video");
            var pHashA = RecipeHasher.Compute("frame_extract", new Dictionary<string, object?> { ["mode"] = "Normalized", ["pos"] = (0.0).ToString("R", CultureInfo.InvariantCulture) }, new[] { pVidA });
            var pSigA = RecipeHasher.ComputeParentSignature(new[] { ((Guid?)pArtA, (string?)"video") });
            var pKeyA = RecipeHasher.ComputeMaterializedCacheKey(pHashA, pSigA);
            var pHashB = RecipeHasher.Compute("frame_extract", new Dictionary<string, object?> { ["mode"] = "Normalized", ["pos"] = (0.0).ToString("R", CultureInfo.InvariantCulture) }, new[] { pVidB });
            var pSigB = RecipeHasher.ComputeParentSignature(new[] { ((Guid?)pArtB, (string?)"video") });
            var pKeyB = RecipeHasher.ComputeMaterializedCacheKey(pHashB, pSigB);
            missingCache.Put(pKeyA, new MediaToken(MediaKind.Image, pHashA, ArtifactId: Guid.NewGuid(), Role: "image", ArtifactKind: "imported_image", PreviewImagePath: pagerSmallPng), pSigA);
            missingCache.Put(pKeyB, new MediaToken(MediaKind.Image, pHashB, ArtifactId: Guid.NewGuid(), Role: "image", ArtifactKind: "imported_image", PreviewImagePath: pagerMissingPng), pSigB);

            var feMissing = new FrameExtractComponent
            {
                TestCacheStoreOverride = missingCache,
                TestMediaClientOverride = client,
                TestUiDispatcherOverride = a => a(),
            };
            feMissing.CreateAttributes();
            var daMissingB = new SimpleDataAccess(new object?[] { new VideoTokenGoo(pVidB), 0.0, "Normalized", false, false });
            feMissing.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { new VideoTokenGoo(pVidA), 0.0, "Normalized", false, false }),
                daMissingB,
            });
            Assert.Equal("Cached", Assert.IsType<string>(daMissingB.Outputs[5]));
            Assert.Equal(pagerMissingPng, Assert.IsType<ImageTokenGoo>(daMissingB.Outputs[0]).Value!.PreviewImagePath);
            if (feMissing.RuntimeState.TestLastThumbnailLoadTask != null)
                await feMissing.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(feMissing.RuntimeState.GetThumbnailForUiThread());

            // Delete page B's preview AFTER the cached solve (so cache hits stay populated, exercising the failed file-load UI clear path!)
            File.Delete(pagerMissingPng);
            feMissing.RuntimeState.StepPage(1);
            feMissing.OnPageChanged(feMissing.RuntimeState.CurrentPageIndex);
            if (feMissing.RuntimeState.TestLastThumbnailLoadTask != null)
                await feMissing.RuntimeState.TestLastThumbnailLoadTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Null(feMissing.RuntimeState.GetThumbnailForUiThread());

            // Step forward via '>' button updates playhead safely
            double beforeStep = fe.InteractivePlayheadT;
            attrs.RespondToMouseDown(null!, new GH_CanvasMouseEvent(
                new Point((int)attrs.StepNextRect.X + 4, (int)attrs.StepNextRect.Y + 4),
                new PointF(attrs.StepNextRect.X + 4, attrs.StepNextRect.Y + 4),
                MouseButtons.Left, 0, 1));
            Assert.True(fe.InteractivePlayheadT > beforeStep);

            // Wait for any in-flight preview/filmstrip, then shrink list from page index 1 -> 1 item
            if (fe.TestLastPreviewOrFilmstripTask != null)
                await fe.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));

            // Also verify corrupted frozen file in store is rejected by TryResolveFrozenPath
            var badFrozenFile = Path.Combine(_tempDir, "freeze-corrupt-check.mp4");
            File.Copy(_smokeH264, badFrozenFile);
            var corruptStoreRoot = Path.Combine(_tempDir, "freeze-store-check");
            var goodSha = await ComputeShaAsync(badFrozenFile);
            var stored = await VideoFreezeStore.StoreVerifiedCopyAsync(badFrozenFile, goodSha, CancellationToken.None, corruptStoreRoot);
            Assert.True(VideoFreezeStore.TryResolveFrozenPath(goodSha, ".mp4", out _, corruptStoreRoot));
            File.WriteAllBytes(stored, new byte[] { 1, 2, 3, 4 });
            Assert.False(VideoFreezeStore.TryResolveFrozenPath(goodSha, ".mp4", out _, corruptStoreRoot));

            fe.RuntimeState.CurrentPageIndex = 1;
            fe.RunTestSolvePass(new[]
            {
                new SimpleDataAccess(new object?[] { new VideoTokenGoo(tokA), 0.0, "Normalized", false, false }),
            });
            Assert.Equal(0, fe.RuntimeState.CurrentPageIndex);

            // Dispose mid-decode never throws unhandled exceptions
            fe.RemovedFromDocument(null!);
            Assert.True(fe.IsDisposed);
            if (fe.TestLastPreviewOrFilmstripTask != null)
                await fe.TestLastPreviewOrFilmstripTask.WaitAsync(TimeSpan.FromSeconds(15));
        }

        // ---------------------------------------------------------------------
        // Helpers & SyntheticWebmVfrFixtureBuilder
        // ---------------------------------------------------------------------

        private string CreateTempTextFile(string name, string content)
        {
            var p = Path.Combine(_tempDir, name);
            File.WriteAllText(p, content);
            return p;
        }

        private async Task<string?> SolveAndAwaitBackgroundVerifyAsync(LoadVideoComponent comp, string path)
        {
            var da1 = new SimpleDataAccess(new object?[] { path, false, false });
            comp.RunTestSolvePass(new[] { da1 });
            if (comp.TestLastBackgroundVerificationTask != null)
                await comp.TestLastBackgroundVerificationTask.WaitAsync(TimeSpan.FromSeconds(15));

            var da2 = new SimpleDataAccess(new object?[] { path, false, false });
            comp.RunTestSolvePass(new[] { da2 });
            return Assert.IsType<VideoTokenGoo>(da2.Outputs[0]).Value?.ContentSha256;
        }

        private void CreateLoopedClip(string outputPath, int clusterCount)
        {
            SyntheticWebmVfrFixtureBuilder.BuildMultiClusterFromSmokeVp9(_smokeVp9, outputPath, clusterCount);
            Assert.True(File.Exists(outputPath) && new FileInfo(outputPath).Length > 0);
        }

        private void CreateClipLargerThan256KiB(string outputPath)
        {
            SyntheticWebmVfrFixtureBuilder.BuildMultiClusterFromSmokeVp9(_smokeVp9, outputPath, clusterCount: 150);
            Assert.True(new FileInfo(outputPath).Length > 256 * 1024);
        }

        private static async Task<string> ComputeShaAsync(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return await LocalVideoPathValidator.ComputeStreamingSha256HexAsync(fs, CancellationToken.None);
        }

        private static class SyntheticWebmVfrFixtureBuilder
        {
            public static void BuildFromSmokeVp9(
                string smokeWebmPath,
                string outputPath,
                uint clusterStartMs,
                short[] frameOffsetsMs,
                double durationMs)
            {
                byte[] src = File.ReadAllBytes(smokeWebmPath);
                var frames = ExtractSimpleBlockPayloads(src);
                if (frames.Count < frameOffsetsMs.Length)
                    throw new InvalidOperationException($"Expected >= {frameOffsetsMs.Length} VP9 frames in smoke WebM, got {frames.Count}.");

                using var ms = new MemoryStream();
                // 1) EBML Header (DocType = "webm", v2, ReadVersion 2)
                var ebmlPayload = Concat(
                    ElemUint(0x4286, 1),
                    ElemUint(0x42F7, 1),
                    ElemUint(0x42F2, 4),
                    ElemUint(0x42F3, 8),
                    ElemBytes(0x4282, Encoding.ASCII.GetBytes("webm")),
                    ElemUint(0x4287, 2),
                    ElemUint(0x4285, 2));
                WriteElem(ms, 0x1A45DFA3, ebmlPayload);

                // 2) Segment [Info + Tracks + Cluster]
                var infoPayload = Concat(
                    ElemUint(0x2AD7B1, 1_000_000), // 1 ms TimecodeScale
                    ElemFloat64(0x4489, durationMs));

                var trackEntry = Concat(
                    ElemUint(0xD7, 1),     // TrackNumber = 1
                    ElemUint(0x73C5, 1),   // TrackUID = 1
                    ElemUint(0x83, 1),     // TrackType = video (1)
                    ElemBytes(0x86, Encoding.ASCII.GetBytes("V_VP9")),
                    ElemBytes(0xE0, Concat(ElemUint(0xB0, 64), ElemUint(0xBA, 64))));
                var tracksPayload = Concat(ElemBytes(0xAE, trackEntry));

                var clusterParts = new List<byte[]>
                {
                    ElemUint(0xE7, clusterStartMs)
                };
                for (int i = 0; i < frameOffsetsMs.Length; i++)
                {
                    byte flags = (byte)(i == 0 ? 0x80 : 0x00);
                    clusterParts.Add(ElemSimpleBlock(1, frameOffsetsMs[i], flags, frames[i]));
                }
                var clusterPayload = Concat(clusterParts.ToArray());

                var segmentBody = Concat(
                    ElemBytes(0x1549A966, infoPayload),
                    ElemBytes(0x1654AE6B, tracksPayload),
                    ElemBytes(0x1F43B675, clusterPayload));

                WriteElem(ms, 0x18538067, segmentBody);
                File.WriteAllBytes(outputPath, ms.ToArray());
            }

            public static void BuildMultiClusterFromSmokeVp9(
                string smokeWebmPath,
                string outputPath,
                int clusterCount)
            {
                byte[] src = File.ReadAllBytes(smokeWebmPath);
                var frames = ExtractSimpleBlockPayloads(src);
                if (frames.Count < 3)
                    throw new InvalidOperationException("Smoke WebM must contain 3 frames.");

                using var ms = new MemoryStream();
                var ebmlPayload = Concat(
                    ElemUint(0x4286, 1),
                    ElemUint(0x42F7, 1),
                    ElemUint(0x42F2, 4),
                    ElemUint(0x42F3, 8),
                    ElemBytes(0x4282, Encoding.ASCII.GetBytes("webm")),
                    ElemUint(0x4287, 2),
                    ElemUint(0x4285, 2));
                WriteElem(ms, 0x1A45DFA3, ebmlPayload);

                var infoPayload = Concat(
                    ElemUint(0x2AD7B1, 1_000_000),
                    ElemFloat64(0x4489, clusterCount * 1000.0));

                var trackEntry = Concat(
                    ElemUint(0xD7, 1),
                    ElemUint(0x73C5, 1),
                    ElemUint(0x83, 1),
                    ElemBytes(0x86, Encoding.ASCII.GetBytes("V_VP9")),
                    ElemBytes(0xE0, Concat(ElemUint(0xB0, 64), ElemUint(0xBA, 64))));
                var tracksPayload = Concat(ElemBytes(0xAE, trackEntry));

                var parts = new List<byte[]>
                {
                    ElemBytes(0x1549A966, infoPayload),
                    ElemBytes(0x1654AE6B, tracksPayload),
                };

                short[] offsets = { 0, 333, 667 };
                for (int c = 0; c < clusterCount; c++)
                {
                    var clusterPayload = Concat(
                        ElemUint(0xE7, (uint)(c * 1000)),
                        ElemSimpleBlock(1, offsets[0], 0x80, frames[0]),
                        ElemSimpleBlock(1, offsets[1], 0x00, frames[1]),
                        ElemSimpleBlock(1, offsets[2], 0x00, frames[2]));
                    parts.Add(ElemBytes(0x1F43B675, clusterPayload));
                }

                WriteElem(ms, 0x18538067, Concat(parts.ToArray()));
                File.WriteAllBytes(outputPath, ms.ToArray());
            }

            private static List<byte[]> ExtractSimpleBlockPayloads(byte[] webmBytes)
            {
                var result = new List<byte[]>();
                // Locate Cluster (1F 43 B6 75) and scan 0xA3 SimpleBlock children cleanly.
                for (int i = 0; i < webmBytes.Length - 8; i++)
                {
                    if (webmBytes[i] == 0x1F && webmBytes[i + 1] == 0x43 && webmBytes[i + 2] == 0xB6 && webmBytes[i + 3] == 0x75)
                    {
                        int pos = i + 4;
                        long clusterSize = ReadVintSize(webmBytes, ref pos);
                        int end = (int)Math.Min(webmBytes.Length, pos + clusterSize);
                        while (pos < end)
                        {
                            byte id = webmBytes[pos];
                            if (id == 0xE7)
                            {
                                pos++;
                                long sz = ReadVintSize(webmBytes, ref pos);
                                pos += (int)sz;
                                continue;
                            }
                            if (id == 0xA3)
                            {
                                pos++;
                                long sz = ReadVintSize(webmBytes, ref pos);
                                // Track number vint(1 byte = 0x81) + int16 timecode + 1 byte flags = 4 bytes header
                                int hdr = 4;
                                int payloadLen = checked((int)sz - hdr);
                                var payload = new byte[payloadLen];
                                Buffer.BlockCopy(webmBytes, pos + hdr, payload, 0, payloadLen);
                                result.Add(payload);
                                pos += (int)sz;
                                continue;
                            }
                            break;
                        }
                        break;
                    }
                }
                return result;
            }

            private static long ReadVintSize(byte[] data, ref int pos)
            {
                byte first = data[pos];
                int len = 1;
                byte mask = 0x80;
                while ((first & mask) == 0 && len < 8)
                {
                    mask >>= 1;
                    len++;
                }
                long val = first & ~mask;
                for (int k = 1; k < len; k++)
                    val = (val << 8) | data[pos + k];
                pos += len;
                return val;
            }

            private static byte[] ElemUint(uint id, ulong val)
            {
                var buf = new List<byte>();
                if (val == 0) buf.Add(0);
                else
                {
                    for (int shift = 56; shift >= 0; shift -= 8)
                    {
                        byte b = (byte)((val >> shift) & 0xFF);
                        if (buf.Count > 0 || b != 0) buf.Add(b);
                    }
                }
                return ElemBytes(id, buf.ToArray());
            }

            private static byte[] ElemFloat64(uint id, double val)
            {
                var bytes = BitConverter.GetBytes(val);
                if (BitConverter.IsLittleEndian) Array.Reverse(bytes);
                return ElemBytes(id, bytes);
            }

            private static byte[] ElemSimpleBlock(byte trackNum, short timecodeMs, byte flags, byte[] frame)
            {
                var block = new byte[4 + frame.Length];
                block[0] = (byte)(0x80 | trackNum);
                block[1] = (byte)((timecodeMs >> 8) & 0xFF);
                block[2] = (byte)(timecodeMs & 0xFF);
                block[3] = flags;
                Buffer.BlockCopy(frame, 0, block, 4, frame.Length);
                return ElemBytes(0xA3, block);
            }

            private static byte[] ElemBytes(uint id, byte[] payload)
            {
                using var ms = new MemoryStream();
                WriteElem(ms, id, payload);
                return ms.ToArray();
            }

            private static void WriteElem(Stream s, uint id, byte[] payload)
            {
                if (id > 0xFFFFFF) { s.WriteByte((byte)(id >> 24)); s.WriteByte((byte)(id >> 16)); s.WriteByte((byte)(id >> 8)); s.WriteByte((byte)id); }
                else if (id > 0xFFFF) { s.WriteByte((byte)(id >> 16)); s.WriteByte((byte)(id >> 8)); s.WriteByte((byte)id); }
                else if (id > 0xFF) { s.WriteByte((byte)(id >> 8)); s.WriteByte((byte)id); }
                else { s.WriteByte((byte)id); }

                WriteVintSize(s, (ulong)payload.Length);
                s.Write(payload, 0, payload.Length);
            }

            private static void WriteVintSize(Stream s, ulong size)
            {
                if (size < 0x7E) { s.WriteByte((byte)(0x80 | size)); return; }
                if (size < 0x3FFE) { s.WriteByte((byte)(0x40 | (size >> 8))); s.WriteByte((byte)(size & 0xFF)); return; }
                s.WriteByte((byte)(0x10 | ((size >> 24) & 0x0F)));
                s.WriteByte((byte)((size >> 16) & 0xFF));
                s.WriteByte((byte)((size >> 8) & 0xFF));
                s.WriteByte((byte)(size & 0xFF));
            }

            private static byte[] Concat(params byte[][] parts)
            {
                int len = parts.Sum(p => p.Length);
                var outBytes = new byte[len];
                int offset = 0;
                foreach (var p in parts)
                {
                    Buffer.BlockCopy(p, 0, outBytes, offset, p.Length);
                    offset += p.Length;
                }
                return outBytes;
            }
        }

        private sealed class SimpleDataAccess : IGH_DataAccess
        {
            private readonly object?[] _inputs;
            public Dictionary<int, object?> Outputs { get; } = new();

            public SimpleDataAccess(object?[] inputs) => _inputs = inputs;

            public int Iteration => 0;
            public void AbortComponentSolution() { }
            public void DisableGapLogic() { }
            public void DisableGapLogic(int paramIndex) { }
            public void IncrementIteration() { }
            public string? ParameterName(int paramIndex) => null;
            public GH_Path ParameterTargetPath(int paramIndex) => new(0);
            public int ParameterTargetIndex(int paramIndex) => 0;

            public bool GetData<T>(int paramIndex, ref T destination)
            {
                if (paramIndex < 0 || paramIndex >= _inputs.Length || _inputs[paramIndex] == null)
                    return false;
                var val = _inputs[paramIndex];
                if (val is T typed) { destination = typed; return true; }
                if (val is MediaTokenGoo mgoo && typeof(T) == typeof(MediaToken) && mgoo.Value != null)
                {
                    destination = (T)(object)mgoo.Value;
                    return true;
                }
                if (val is string s && typeof(T) == typeof(GH_String))
                {
                    destination = (T)(object)new GH_String(s);
                    return true;
                }
                return false;
            }

            public bool GetData<T>(string paramName, ref T destination) => false;
            public bool GetDataList<T>(int paramIndex, List<T> destination)
            {
                if (paramIndex < 0 || paramIndex >= _inputs.Length || _inputs[paramIndex] == null) return false;
                if (_inputs[paramIndex] is IEnumerable<T> seq) { destination.AddRange(seq); return destination.Count > 0; }
                if (_inputs[paramIndex] is T single) { destination.Add(single); return true; }
                return false;
            }
            public bool GetDataList<T>(string paramName, List<T> destination) => false;
            public bool GetDataTree<T>(int paramIndex, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }
            public bool GetDataTree<T>(string paramName, out GH_Structure<T> tree) where T : IGH_Goo { tree = new GH_Structure<T>(); return false; }

            public bool SetData(int paramIndex, object data) { Outputs[paramIndex] = data; return true; }
            public bool SetData(int paramIndex, object data, int itemIndexOverride) { Outputs[paramIndex] = data; return true; }
            public bool SetData(string paramName, object data) => false;
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data) { Outputs[paramIndex] = data; return true; }
            public bool SetDataList(int paramIndex, System.Collections.IEnumerable data, int listIndexOverride) { Outputs[paramIndex] = data; return true; }
            public bool SetDataList(string paramName, System.Collections.IEnumerable data) => false;
            public bool SetDataTree(int paramIndex, IGH_Structure tree) { Outputs[paramIndex] = tree; return true; }
            public bool SetDataTree(int paramIndex, IGH_DataTree tree) { Outputs[paramIndex] = tree; return true; }
            public bool SetDataTree(string paramName, IGH_Structure tree) => false;
            public bool BlitData<Q>(int paramIndex, GH_Structure<Q> tree, bool overwrite) where Q : IGH_Goo => true;
            public int Util_CountNullRefs<T>(List<T> L) => 0;
            public int Util_CountNonNullRefs<T>(List<T> L) => L.Count;
            public int Util_FirstNonNullItem<T>(List<T> L) => 0;
            public bool Util_EnsureNonNullCount<T>(List<T> L, int N) => true;
            public List<T> Util_RemoveNullRefs<T>(List<T> L) => L;
            public bool Util_RemoveNulls<T>(List<T> data) => true;
            public bool Util_CountNonNull<T>(List<T> data, ref int count) => true;
        }

        private sealed record ImportedImageRecord(Guid ArtifactId, string Kind, IReadOnlyList<Guid> ParentIds, string FilePath);

        private sealed class RecordingMediaClient : IRookMediaClient
        {
            private readonly string _dir;
            private readonly string? _cannedVideoPath;
            private readonly ConcurrentDictionary<Guid, ArtifactEnvelopeDto> _artifacts = new();

            public List<ImportedImageRecord> ImportedImages { get; } = new();
            public List<ImageJobStartRequestDto> StartedImageJobs { get; } = new();
            public List<VideoJobStartRequestDto> StartedVideoJobs { get; } = new();
            public List<Guid> CreatedVideoArtifactIds { get; } = new();

            public RecordingMediaClient(string dir, string? cannedVideoPath = null)
            {
                _dir = dir;
                _cannedVideoPath = cannedVideoPath;
            }

            public Guid RegisterRolelessVideo(string filePath, string kind = "imported_video")
            {
                var id = Guid.NewGuid();
                // Deliberately empty rolePaths, only top-level FilePath set (matching ParseArtifactEnvelope fallback!)
                var env = new ArtifactEnvelopeDto(
                    id,
                    kind,
                    filePath,
                    new Dictionary<string, string>(StringComparer.Ordinal),
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?>());
                _artifacts[id] = env;
                return id;
            }

            public Task<ArtifactEnvelopeDto> ImportImageArtifactAsync(
                byte[] imageBytes,
                string kind = "mask",
                string role = "image",
                IReadOnlyList<Guid>? parentIds = null,
                IReadOnlyDictionary<string, object?>? metadata = null,
                CancellationToken ct = default)
            {
                var id = Guid.NewGuid();
                var path = Path.Combine(_dir, $"art_{id:N}.png");
                File.WriteAllBytes(path, imageBytes);
                var pids = parentIds?.ToList() ?? new List<Guid>();
                var env = new ArtifactEnvelopeDto(
                    id,
                    kind,
                    path,
                    new Dictionary<string, string>(StringComparer.Ordinal) { [role] = path },
                    pids,
                    new Dictionary<string, string?>());
                _artifacts[id] = env;
                lock (ImportedImages) ImportedImages.Add(new ImportedImageRecord(id, kind, pids, path));
                return Task.FromResult(env);
            }

            public Task<ArtifactEnvelopeDto> GetArtifactAsync(Guid artifactId, CancellationToken ct = default)
            {
                if (_artifacts.TryGetValue(artifactId, out var env))
                    return Task.FromResult(env);
                throw new KeyNotFoundException($"Missing mock artifact {artifactId}");
            }

            private readonly ConcurrentDictionary<Guid, Guid> _jobArtifacts = new();

            public Task<JobSubmitDto> StartImageJobAsync(ImageJobStartRequestDto request, CancellationToken ct = default)
            {
                lock (StartedImageJobs) StartedImageJobs.Add(request);
                var jobId = Guid.NewGuid();
                var artId = Guid.NewGuid();
                var outPng = Path.Combine(_dir, $"gen_img_{artId:N}.png");
                using (var bmp = new Bitmap(32, 32)) bmp.Save(outPng, ImageFormat.Png);
                _artifacts[artId] = new ArtifactEnvelopeDto(
                    artId,
                    "generated_image",
                    outPng,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["image"] = outPng },
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?>());
                _jobArtifacts[jobId] = artId;
                return Task.FromResult(new JobSubmitDto(jobId, "queued"));
            }

            public Task<JobStatusDto> GetImageJobStatusAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobStatusDto(jobId, "complete", 1.0, "completed", _jobArtifacts[jobId], null));

            public Task<JobResultDto> GetImageJobResultAsync(Guid jobId, CancellationToken ct = default)
            {
                var artId = _jobArtifacts[jobId];
                return Task.FromResult(new JobResultDto(jobId, "complete", artId, new Dictionary<string, string>(StringComparer.Ordinal)));
            }

            public Task<JobSubmitDto> StartVideoJobAsync(VideoJobStartRequestDto request, CancellationToken ct = default)
            {
                lock (StartedVideoJobs) StartedVideoJobs.Add(request);
                var jobId = Guid.NewGuid();
                var artId = Guid.NewGuid();
                var vidPath = _cannedVideoPath ?? throw new InvalidOperationException("No canned video path.");
                _artifacts[artId] = new ArtifactEnvelopeDto(
                    artId,
                    "generated_video",
                    vidPath,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["video"] = vidPath },
                    Array.Empty<Guid>(),
                    new Dictionary<string, string?>());
                _jobArtifacts[jobId] = artId;
                lock (CreatedVideoArtifactIds) CreatedVideoArtifactIds.Add(artId);
                return Task.FromResult(new JobSubmitDto(jobId, "queued"));
            }

            public Task<JobStatusDto> GetVideoJobStatusAsync(Guid jobId, CancellationToken ct = default)
                => Task.FromResult(new JobStatusDto(jobId, "complete", 1.0, "completed", _jobArtifacts[jobId], null));

            public Task<JobResultDto> GetVideoJobResultAsync(Guid jobId, CancellationToken ct = default)
            {
                var artId = _jobArtifacts[jobId];
                return Task.FromResult(new JobResultDto(jobId, "complete", artId, new Dictionary<string, string>(StringComparer.Ordinal)));
            }

            public Task<MediaEstimateDto> EstimateImageAsync(ImageEstimateRequestDto request, CancellationToken ct = default)
                => Task.FromResult(new MediaEstimateDto(true, 0.01m, 0.01m, "q-img", "e-img", request.Model));

            public Task<MediaEstimateDto> EstimateVideoAsync(VideoEstimateRequestDto request, CancellationToken ct = default)
                => Task.FromResult(new MediaEstimateDto(true, 0.20m, 0.20m, "q-vid", "e-vid", request.Model));

            public Task<IReadOnlyList<string>> ListImageModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(new[] { "gemini-2.5-flash-image" });
            public Task<IReadOnlyList<string>> ListVideoModelsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>(new[] { "veo-3.1" });
            public Task CancelImageJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task CancelVideoJobAsync(Guid jobId, CancellationToken ct = default) => Task.CompletedTask;
            public Task<ArtifactEnvelopeDto> CaptureViewportAsync(ViewportCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> CaptureDepthAsync(DepthCaptureRequestDto request, CancellationToken ct = default) => throw new NotImplementedException();
            public Task<ArtifactEnvelopeDto> ImportImageFromPathAsync(string filePath, string kind = "imported_image", IReadOnlyDictionary<string, object?>? metadata = null, string? expectedSha256 = null, CancellationToken ct = default) => throw new NotImplementedException();
        }
    }
}
