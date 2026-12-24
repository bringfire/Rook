using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Artifacts;
using Rook.Handlers;
using Rook.Services.Vision;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Fal.Models;
using Rook.Services.Vision.Generation;
using Rook.Services.Vision.Image.Jobs;
using Rook.Services.Vision.Video;
using Rook.Services.Vision.Video.Fal;
using Rook.Services.Vision.Video.Framing;
using Xunit;

namespace Rook.Tests.Services.Vision.Fal
{
    public sealed class FalMultilinePromptTests
    {
        private static string CuratedModelsRoot =>
            Path.Combine(FalConfiguredConformanceTests.Repo, "src", "Rook", "Services", "Vision", "Fal", "Models");

        private static FalCatalogSnapshot LoadCuratedCatalog()
        {
            var result = new FalCatalogCompiler().Compile(CuratedModelsRoot, Array.Empty<string>());
            Assert.Empty(result.Diagnostics);
            Assert.NotNull(result.Catalog);
            return result.Catalog!;
        }

        private static FalMediaInput[] PrimaryImage()
            => new[] { new FalMediaInput("primary_image", 0, MediaRef.ForArtifact(Guid.NewGuid(), "image")) };

        private static FalMediaInput[] MediaFor(FalOperationBinding op)
            => op.Media.Any(m => m.Role == "primary_image" && m.MinCount > 0)
                ? PrimaryImage()
                : Array.Empty<FalMediaInput>();

        [Fact]
        public void All_curated_prompt_bearing_operations_accept_multiline_prompts_verbatim()
        {
            var catalog = LoadCuratedCatalog();
            var expectedModels = new[]
            {
                "fal-ai/flux-2",
                "fal-ai/pixverse/v6",
                "openai/gpt-image-2.6/flare",
                "openai/gpt-image-2.6/sunburst",
                "google/nano-banana-3",
                "google/nano-banana-3/dense-perception",
                "google/nano-banana-3/layer-decomposition",
                "google/nano-banana-3/segment",
            };

            var prompts = new[]
            {
                "Glass pavilion\nGolden hour\nCalm reflection",
                "Glass pavilion\r\nGolden hour\r\nCalm reflection",
                "Subject:\n\tGlass pavilion\n\tTimber soffit",
            };

            var normalizer = new FalModelNormalizer();
            int checkedOps = 0;
            foreach (var modelId in expectedModels)
            {
                var def = catalog.Definitions.Single(d => d.ModelId == modelId);
                foreach (var op in def.Operations)
                {
                    Assert.Contains(op.Fields, f => f.QualifiedKey == "request.prompt");
                    foreach (var prompt in prompts)
                    {
                        var norm = normalizer.Normalize(op, new FalModelInput(
                            new JsonObject { ["prompt"] = prompt },
                            operationId: op.OperationId,
                            media: MediaFor(op)));
                        Assert.True(norm.Success, $"{modelId}/{op.OperationId}: {string.Join("; ", norm.Errors.Select(e => $"{e.Field}: {e.Message}"))}");
                        Assert.Equal(prompt, norm.Request!.EffectiveRequestFields["prompt"]!.GetValue<string>());
                    }
                    checkedOps++;
                }
            }
            Assert.Equal(12, checkedOps);
        }

        [Fact]
        public void Curated_prompt_options_single_line_tags_and_promptless_models_enforce_contract()
        {
            var catalog = LoadCuratedCatalog();
            var byId = catalog.Definitions.ToDictionary(d => d.ModelId, StringComparer.Ordinal);
            var normalizer = new FalModelNormalizer();

            // nano-banana-3 T2I & I2I system_prompt
            foreach (var op in byId["google/nano-banana-3"].Operations)
            {
                var media = MediaFor(op);
                var ok = normalizer.Normalize(op, new FalModelInput(
                    new JsonObject { ["prompt"] = "pavilion\ndusk" },
                    new JsonObject { ["system_prompt"] = "Keep lines crisp\r\n\tWarm shadows" },
                    op.OperationId, media));
                Assert.True(ok.Success);
                Assert.Equal("Keep lines crisp\r\n\tWarm shadows", ok.Request!.EffectiveOptions["system_prompt"]!.GetValue<string>());

                var loc = normalizer.Normalize(op, new FalModelInput(
                    new JsonObject { ["prompt"] = "pavilion" },
                    new JsonObject { ["system_prompt"] = "ok\nframe.png" },
                    op.OperationId, media));
                Assert.False(loc.Success);
                Assert.Contains(loc.Errors, e => e.Field == "options.system_prompt" && e.Message == "Scalar controls cannot contain media source locators. Use artifact media roles.");

                var esc = normalizer.Normalize(op, new FalModelInput(
                    new JsonObject { ["prompt"] = "pavilion" },
                    new JsonObject { ["system_prompt"] = "ok\u001Bbad" },
                    op.OperationId, media));
                Assert.False(esc.Success);
                Assert.Contains(esc.Errors, e => e.Field == "options.system_prompt" && e.Message == "Expected plain text without control characters.");
            }

            // pixverse v6 negative_prompt + 682 UTF-16 unit boundary on both prompt and negative_prompt
            var pixverse = byId["fal-ai/pixverse/v6"].Operations.Single();
            var negOk = normalizer.Normalize(pixverse, new FalModelInput(
                new JsonObject { ["prompt"] = "drone shot\nslow pan" },
                new JsonObject { ["negative_prompt"] = "blurry\r\n\twatermark" },
                pixverse.OperationId));
            Assert.True(negOk.Success);
            Assert.Equal("blurry\r\n\twatermark", negOk.Request!.EffectiveOptions["negative_prompt"]!.GetValue<string>());

            var negLoc = normalizer.Normalize(pixverse, new FalModelInput(
                new JsonObject { ["prompt"] = "ok" },
                new JsonObject { ["negative_prompt"] = "ok\nhttps://example.com/a.png" },
                pixverse.OperationId));
            Assert.False(negLoc.Success);
            Assert.Contains(negLoc.Errors, e => e.Field == "options.negative_prompt" && e.Message == "Scalar controls cannot contain media source locators. Use artifact media roles.");

            var negEsc = normalizer.Normalize(pixverse, new FalModelInput(
                new JsonObject { ["prompt"] = "ok" },
                new JsonObject { ["negative_prompt"] = "ok\u001Bbad" },
                pixverse.OperationId));
            Assert.False(negEsc.Success);
            Assert.Contains(negEsc.Errors, e => e.Field == "options.negative_prompt" && e.Message == "Expected plain text without control characters.");

            string exact682 = "a\r\n中😀" + new string('x', 682 - 6);
            Assert.Equal(682, exact682.Length);
            Assert.True(normalizer.Normalize(pixverse, new FalModelInput(new JsonObject { ["prompt"] = exact682 }, new JsonObject { ["negative_prompt"] = exact682 })).Success);
            var promptOver = normalizer.Normalize(pixverse, new FalModelInput(new JsonObject { ["prompt"] = exact682 + "y" }));
            Assert.False(promptOver.Success);
            Assert.Contains(promptOver.Errors, e => e.Field == "request.prompt" && e.Message == "Value violates the declared string length bounds.");
            var negOver = normalizer.Normalize(pixverse, new FalModelInput(new JsonObject { ["prompt"] = "ok" }, new JsonObject { ["negative_prompt"] = exact682 + "y" }));
            Assert.False(negOver.Success);
            Assert.Contains(negOver.Errors, e => e.Field == "options.negative_prompt" && e.Message == "Value violates the declared string length bounds.");

            // dense-perception rejects multiline options.target under instance_segmentation
            var dp = byId["google/nano-banana-3/dense-perception"].Operations.Single();
            var dpTarget = normalizer.Normalize(dp, new FalModelInput(
                new JsonObject { ["prompt"] = "detect\ncars" },
                new JsonObject { ["task"] = "instance_segmentation", ["target"] = "car\ntruck" },
                dp.OperationId, PrimaryImage()));
            Assert.False(dpTarget.Success);
            Assert.Contains(dpTarget.Errors, e => e.Field == "options.target" && e.Message == "Scalar controls cannot contain media source locators. Use artifact media roles.");

            // segment rejects whitespace-only multiline prompt
            var seg = byId["google/nano-banana-3/segment"].Operations.Single();
            var segWs = normalizer.Normalize(seg, new FalModelInput(
                new JsonObject { ["prompt"] = "\n\t " },
                operationId: seg.OperationId,
                media: PrimaryImage()));
            Assert.False(segWs.Success);
            Assert.Contains(segWs.Errors, e => e.Field == "request.prompt");

            // upsample rejects explicit multiline prompt
            var up = byId["google/nano-banana-3/upsample"].Operations.Single();
            var upPrompt = normalizer.Normalize(up, new FalModelInput(
                new JsonObject { ["resolution"] = "4K", ["prompt"] = "line1\nline2" },
                operationId: up.OperationId,
                media: PrimaryImage()));
            Assert.False(upPrompt.Success);
            Assert.Contains(upPrompt.Errors, e => e.Field == "request.prompt");

            // Models without min_length keep accepting whitespace-only multiline prompts
            foreach (var modelId in new[] { "fal-ai/flux-2", "fal-ai/pixverse/v6", "openai/gpt-image-2.6/flare", "openai/gpt-image-2.6/sunburst" })
            {
                var op = byId[modelId].Operations.First();
                var ws = normalizer.Normalize(op, new FalModelInput(
                    new JsonObject { ["prompt"] = "\n\t " },
                    operationId: op.OperationId,
                    media: MediaFor(op)));
                Assert.True(ws.Success, $"{modelId} should accept whitespace-only prompt when min_length is absent.");
            }
        }

        [Fact]
        public void Quote_fingerprint_changes_when_line_breaks_or_lines_change()
        {
            var catalog = LoadCuratedCatalog();
            var op = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3").Operations.First(o => o.OperationId == "text_to_image");
            var normalizer = new FalModelNormalizer();
            var quotes = new FalQuoteService();
            var resources = new VideoPreparationResources();

            FalQuote EstimateFor(string prompt, string systemPrompt)
            {
                var req = normalizer.Normalize(op, new FalModelInput(
                    new JsonObject { ["prompt"] = prompt },
                    new JsonObject { ["system_prompt"] = systemPrompt },
                    op.OperationId)).Request!;
                using var media = FalMediaSnapshot.Capture(req, new Dictionary<MediaRef, ResolvedMedia>(), resources);
                var res = quotes.Estimate(req, media);
                Assert.True(res.Success, res.Error?.Message);
                return res.Quote!;
            }

            var qLf = EstimateFor("line 1\nline 2", "sys 1\nsys 2");
            var qLfRepeat = EstimateFor("line 1\nline 2", "sys 1\nsys 2");
            var qCrlf = EstimateFor("line 1\r\nline 2", "sys 1\nsys 2");
            var qBlankLine = EstimateFor("line 1\n\nline 2", "sys 1\nsys 2");
            var qSysChanged = EstimateFor("line 1\nline 2", "sys 1\r\nsys 2");

            Assert.Equal(qLf.Fingerprint, qLfRepeat.Fingerprint);
            Assert.NotEqual(qLf.Fingerprint, qCrlf.Fingerprint);
            Assert.NotEqual(qLf.Fingerprint, qBlankLine.Fingerprint);
            Assert.NotEqual(qLf.Fingerprint, qSysChanged.Fingerprint);

            var changedReq = normalizer.Normalize(op, new FalModelInput(
                new JsonObject { ["prompt"] = "line 1\r\nline 2" },
                new JsonObject { ["system_prompt"] = "sys 1\nsys 2" },
                op.OperationId)).Request!;
            using var changedMedia = FalMediaSnapshot.Capture(changedReq, new Dictionary<MediaRef, ResolvedMedia>(), resources);
            var err = quotes.Validate(qLf, changedReq, changedMedia, new FalSubmitConfirmation(qLf.Fingerprint, qLf.MaximumEstimatedCostUsd));
            Assert.NotNull(err);
            Assert.Equal("quote_stale", err!.ProviderErrorCode);

            // Also verify PixVerse negative_prompt fingerprint and quote_stale
            var pixOp = catalog.Definitions.Single(d => d.ModelId == "fal-ai/pixverse/v6").Operations.Single();
            FalQuote EstimatePixVerse(string prompt, string negativePrompt)
            {
                var req = normalizer.Normalize(pixOp, new FalModelInput(
                    new JsonObject { ["prompt"] = prompt },
                    new JsonObject { ["negative_prompt"] = negativePrompt },
                    pixOp.OperationId)).Request!;
                using var media = FalMediaSnapshot.Capture(req, new Dictionary<MediaRef, ResolvedMedia>(), resources);
                var res = quotes.Estimate(req, media);
                Assert.True(res.Success, res.Error?.Message);
                return res.Quote!;
            }

            var pLf = EstimatePixVerse("shot 1\nshot 2", "blur\njitter");
            var pLfRepeat = EstimatePixVerse("shot 1\nshot 2", "blur\njitter");
            var pNegCrlf = EstimatePixVerse("shot 1\nshot 2", "blur\r\njitter");
            Assert.Equal(pLf.Fingerprint, pLfRepeat.Fingerprint);
            Assert.NotEqual(pLf.Fingerprint, pNegCrlf.Fingerprint);

            var pixChangedReq = normalizer.Normalize(pixOp, new FalModelInput(
                new JsonObject { ["prompt"] = "shot 1\nshot 2" },
                new JsonObject { ["negative_prompt"] = "blur\r\njitter" },
                pixOp.OperationId)).Request!;
            using var pixChangedMedia = FalMediaSnapshot.Capture(pixChangedReq, new Dictionary<MediaRef, ResolvedMedia>(), resources);
            var pixErr = quotes.Validate(pLf, pixChangedReq, pixChangedMedia, new FalSubmitConfirmation(pLf.Fingerprint, pLf.MaximumEstimatedCostUsd));
            Assert.NotNull(pixErr);
            Assert.Equal("quote_stale", pixErr!.ProviderErrorCode);
        }

        [Fact]
        public async Task Multiline_payload_passes_envelope_and_serializes_exact_outbound_json()
        {
            var catalog = LoadCuratedCatalog();
            var op = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3").Operations.First(o => o.OperationId == "text_to_image");
            const string prompt = "line 1\r\nline 2\n\tline 3\nliteral\\nkept";
            const string systemPrompt = "sys 1\r\nsys 2\n\tsys 3";

            var req = new FalModelNormalizer().Normalize(op, new FalModelInput(
                new JsonObject { ["prompt"] = prompt },
                new JsonObject { ["system_prompt"] = systemPrompt },
                op.OperationId)).Request!;

            var resources = new VideoPreparationResources();
            using var snapshot = FalMediaSnapshot.Capture(req, new Dictionary<MediaRef, ResolvedMedia>(), resources);
            string? capturedBody = null;
            using var http = new HttpClient(new CaptureHandler(async msg =>
            {
                capturedBody = await msg.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"request_id\":\"job-ml-1\",\"status\":\"IN_QUEUE\",\"status_url\":\"https://queue.fal.run/google/nano-banana-3/requests/job-ml-1/status\",\"response_url\":\"https://queue.fal.run/google/nano-banana-3/requests/job-ml-1\",\"cancel_url\":\"https://queue.fal.run/google/nano-banana-3/requests/job-ml-1/cancel\"}", Encoding.UTF8, "application/json")
                };
            }));

            var prep = new FalMediaPreparation(new FalApiClient(http), () => "test-key");
            var prepared = await prep.PrepareAsync(req, snapshot, CancellationToken.None);
            var mapped = new FalPayloadMapper().BuildPayload(req, prepared);
            Assert.Equal(prompt, mapped["prompt"]!.GetValue<string>());
            Assert.Equal(systemPrompt, mapped["system_prompt"]!.GetValue<string>());

            var executor = new FalConfiguredExecutor(new FalApiClient(http), () => "test-key");
            var outcome = await executor.SubmitAsync(req, snapshot, new NoopObserver(), CancellationToken.None);
            Assert.IsType<QueuedSubmitOutcome>(outcome);
            Assert.NotNull(capturedBody);
            Assert.DoesNotContain('\n', capturedBody);
            Assert.DoesNotContain('\r', capturedBody);
            var parsed = JsonNode.Parse(capturedBody!)!.AsObject();
            Assert.Equal(prompt, parsed["prompt"]!.GetValue<string>());
            Assert.Equal(systemPrompt, parsed["system_prompt"]!.GetValue<string>());

            // Also verify PixVerse V6 outbound HTTP POST body preserves multiline prompt and negative_prompt
            var pixOp = catalog.Definitions.Single(d => d.ModelId == "fal-ai/pixverse/v6").Operations.Single();
            const string pixPrompt = "drone shot\r\nslow pan\n\tdolly in";
            const string pixNeg = "blurry\r\nflicker\n\twatermark";
            var pixReq = new FalModelNormalizer().Normalize(pixOp, new FalModelInput(
                new JsonObject { ["prompt"] = pixPrompt },
                new JsonObject { ["negative_prompt"] = pixNeg },
                pixOp.OperationId)).Request!;
            using var pixSnapshot = FalMediaSnapshot.Capture(pixReq, new Dictionary<MediaRef, ResolvedMedia>(), resources);
            string? pixBody = null;
            using var pixHttp = new HttpClient(new CaptureHandler(async msg =>
            {
                pixBody = await msg.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"request_id\":\"pix-ml-1\",\"status\":\"IN_QUEUE\",\"status_url\":\"https://queue.fal.run/fal-ai/pixverse/requests/pix-ml-1/status\",\"response_url\":\"https://queue.fal.run/fal-ai/pixverse/requests/pix-ml-1\",\"cancel_url\":\"https://queue.fal.run/fal-ai/pixverse/requests/pix-ml-1/cancel\"}", Encoding.UTF8, "application/json")
                };
            }));
            var pixOutcome = await new FalConfiguredExecutor(new FalApiClient(pixHttp), () => "test-key")
                .SubmitAsync(pixReq, pixSnapshot, new NoopObserver(), CancellationToken.None);
            Assert.IsType<QueuedSubmitOutcome>(pixOutcome);
            Assert.NotNull(pixBody);
            Assert.DoesNotContain('\n', pixBody);
            Assert.DoesNotContain('\r', pixBody);
            var pixParsed = JsonNode.Parse(pixBody!)!.AsObject();
            Assert.Equal(pixPrompt, pixParsed["prompt"]!.GetValue<string>());
            Assert.Equal(pixNeg, pixParsed["negative_prompt"]!.GetValue<string>());
        }

        [Fact]
        public void Execution_snapshot_roundtrips_multiline_and_fails_closed_on_prechange_u2028_option()
        {
            var catalog = LoadCuratedCatalog();
            var op = catalog.Definitions.Single(d => d.ModelId == "google/nano-banana-3").Operations.First(o => o.OperationId == "text_to_image");
            var resources = new VideoPreparationResources();

            // Normal LF/CRLF/TAB roundtrip through Serialize -> Deserialize -> SerializePublic
            var nbHandle = new ProviderJobHandle(
                "nb-ml-1",
                new Uri("https://queue.fal.run/google/nano-banana-3/requests/nb-ml-1/status"),
                new Uri("https://queue.fal.run/google/nano-banana-3/requests/nb-ml-1"),
                new Uri("https://queue.fal.run/google/nano-banana-3/requests/nb-ml-1/cancel"),
                "PUT");
            var req = new FalModelNormalizer().Normalize(op, new FalModelInput(
                new JsonObject { ["prompt"] = "p1\r\np2\n\tp3" },
                new JsonObject { ["system_prompt"] = "s1\ns2\r\n\ts3" },
                op.OperationId)).Request!;
            using var media = FalMediaSnapshot.Capture(req, new Dictionary<MediaRef, ResolvedMedia>(), resources);
            var snapshot = FalExecutionSnapshot.Create(req, media).WithDispatchState("accepted", nbHandle);
            var json = FalExecutionSnapshotCodec.Serialize(snapshot);
            var read = FalExecutionSnapshotCodec.Deserialize(json);
            Assert.NotNull(read.Snapshot);
            Assert.Null(read.Diagnostic);
            Assert.True(read.CleanupAvailable);
            Assert.Equal("p1\r\np2\n\tp3", read.Snapshot!.Request.EffectiveRequestFields["prompt"]!.GetValue<string>());
            Assert.Equal("s1\ns2\r\n\ts3", read.Snapshot.Request.EffectiveOptions["system_prompt"]!.GetValue<string>());
            var pub = FalExecutionSnapshotCodec.SerializePublic(read.Snapshot);
            Assert.Equal("p1\r\np2\n\tp3", pub["effective_request"]!["prompt"]!.GetValue<string>());

            // U+2028 compatibility: mutate ONLY system_prompt on a valid snapshot with default-filled options and a valid handle
            var nbBenign = (JsonObject)json.DeepClone();
            nbBenign["supplied_options"]!["system_prompt"] = "scene\u2028warm lighting";
            nbBenign["effective_options"]!["system_prompt"] = "scene\u2028warm lighting";
            var nbBenignRead = FalExecutionSnapshotCodec.Deserialize(nbBenign);
            Assert.NotNull(nbBenignRead.Snapshot);
            Assert.True(nbBenignRead.CleanupAvailable);

            const string legacyOption = "scene\u2028Style: cinematic";
            var compatJson = (JsonObject)json.DeepClone();
            compatJson["supplied_options"]!["system_prompt"] = legacyOption;
            compatJson["effective_options"]!["system_prompt"] = legacyOption;
            var compatRead = FalExecutionSnapshotCodec.Deserialize(compatJson);
            Assert.Null(compatRead.Snapshot);
            Assert.NotNull(compatRead.Diagnostic);
            Assert.False(compatRead.CleanupAvailable);

            // Also verify negative_prompt on PixVerse V6 (valid baseline -> benign U+2028 -> locator-violating U+2028)
            var pixOp = catalog.Definitions.Single(d => d.ModelId == "fal-ai/pixverse/v6").Operations.Single();
            var pixHandle = new ProviderJobHandle(
                "pix-ml-1",
                new Uri("https://queue.fal.run/fal-ai/pixverse/requests/pix-ml-1/status"),
                new Uri("https://queue.fal.run/fal-ai/pixverse/requests/pix-ml-1"),
                new Uri("https://queue.fal.run/fal-ai/pixverse/requests/pix-ml-1/cancel"),
                "PUT");
            var pixReq = new FalModelNormalizer().Normalize(pixOp, new FalModelInput(
                new JsonObject { ["prompt"] = "pan\nright" },
                new JsonObject { ["negative_prompt"] = "blur\nflicker" },
                pixOp.OperationId)).Request!;
            using var pixMedia = FalMediaSnapshot.Capture(pixReq, new Dictionary<MediaRef, ResolvedMedia>(), resources);
            var pixSnap = FalExecutionSnapshotCodec.Serialize(FalExecutionSnapshot.Create(pixReq, pixMedia).WithDispatchState("accepted", pixHandle));
            Assert.True(FalExecutionSnapshotCodec.Deserialize(pixSnap).CleanupAvailable);

            var pixBenign = (JsonObject)pixSnap.DeepClone();
            pixBenign["supplied_options"]!["negative_prompt"] = "blur\u2028flicker";
            pixBenign["effective_options"]!["negative_prompt"] = "blur\u2028flicker";
            var pixBenignRead = FalExecutionSnapshotCodec.Deserialize(pixBenign);
            Assert.NotNull(pixBenignRead.Snapshot);
            Assert.True(pixBenignRead.CleanupAvailable);

            var pixCompat = (JsonObject)pixSnap.DeepClone();
            pixCompat["supplied_options"]!["negative_prompt"] = legacyOption;
            pixCompat["effective_options"]!["negative_prompt"] = legacyOption;
            var pixRead = FalExecutionSnapshotCodec.Deserialize(pixCompat);
            Assert.Null(pixRead.Snapshot);
            Assert.NotNull(pixRead.Diagnostic);
            Assert.False(pixRead.CleanupAvailable);
        }

        [Fact]
        public void Parser_and_jsonl_ledgers_preserve_single_line_framing_and_full_multiline_text()
        {
            var catalog = LoadCuratedCatalog();
            string longPrompt = "header\n" + new string('a', 300) + "\r\n\tfooter";
            string systemPrompt = "sys line 1\nsys line 2";

            var rawImageReq = new JsonObject
            {
                ["model"] = "google/nano-banana-3",
                ["operation"] = "text_to_image",
                ["prompt"] = longPrompt,
                ["options"] = new JsonObject { ["system_prompt"] = systemPrompt }
            };
            var parsedImage = FalConfiguredRequestParser.Parse(rawImageReq, catalog, "image");
            Assert.True(parsedImage.Success);
            Assert.Equal(longPrompt, parsedImage.Request!.EffectiveRequestFields["prompt"]!.GetValue<string>());
            Assert.Equal(systemPrompt, parsedImage.Request.EffectiveOptions["system_prompt"]!.GetValue<string>());

            var dir = Path.Combine(Path.GetTempPath(), "rook-ml-ledger-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var imgLedgerPath = Path.Combine(dir, "image.jsonl");
                var imgLedger = new JsonlImageJobLedger(imgLedgerPath);
                var resources = new VideoPreparationResources();
                using var imgMedia = FalMediaSnapshot.Capture(parsedImage.Request, new Dictionary<MediaRef, ResolvedMedia>(), resources);
                var imgSnap = FalExecutionSnapshotReadResult.FromSnapshot(FalExecutionSnapshot.Create(parsedImage.Request, imgMedia));
                var imgRecord = ImageJobLedgerRecordFactory.FromInitial(
                    Guid.NewGuid(),
                    "fal",
                    "google/nano-banana-3",
                    ImageJobState.Queued,
                    DateTimeOffset.UtcNow) with
                {
                    ConfiguredFalExecution = imgSnap,
                };
                imgLedger.Append(imgRecord);

                var imgLines = File.ReadAllLines(imgLedgerPath);
                Assert.Single(imgLines);
                Assert.NotNull(JsonNode.Parse(imgLines[0]));
                var loadedImg = Assert.Single(imgLedger.ReadAll().Records);
                Assert.NotNull(loadedImg.ConfiguredFalExecution?.Snapshot);
                Assert.Equal(longPrompt, loadedImg.ConfiguredFalExecution!.Snapshot!.Request.EffectiveRequestFields["prompt"]!.GetValue<string>());
                Assert.Equal(systemPrompt, loadedImg.ConfiguredFalExecution.Snapshot.Request.EffectiveOptions["system_prompt"]!.GetValue<string>());

                // ImageJobOpHandler list preview truncates at 256 chars while full ledger snapshot remains intact
                var jobRec = new ImageJobRecord(
                    loadedImg.JobId,
                    loadedImg.State,
                    loadedImg.Model,
                    loadedImg.Provider,
                    loadedImg.CreatedAt,
                    loadedImg.UpdatedAt,
                    configuredFalExecution: loadedImg.ConfiguredFalExecution);
                var listHandler = new ImageJobOpHandler(
                    new SingleJobManager(jobRec),
                    new VisionHandler(new ArtifactStore(Path.Combine(dir, "artifacts")), new DummySecrets(), new PromptEnhancer(), new ViewportHandler()));
                var listResp = listHandler.DispatchOffUi("{\"op\":\"image_jobs\",\"limit\":10}");
                Assert.True(listResp.Success);
                var listJson = JsonNode.Parse(JsonSerializer.Serialize(listResp.Data))!;
                var preview = listJson["jobs"]![0]!["request_summary"]!["prompt"]!.GetValue<string>();
                Assert.EndsWith("...", preview, StringComparison.Ordinal);
                Assert.Equal(259, preview.Length);
                Assert.Equal(longPrompt, loadedImg.ConfiguredFalExecution.Snapshot.Request.EffectiveRequestFields["prompt"]!.GetValue<string>());

                // Configured video ledger framing
                var rawVideoReq = new JsonObject
                {
                    ["model"] = "fal-ai/pixverse/v6",
                    ["operation"] = "text_to_video",
                    ["prompt"] = "shot 1\nshot 2",
                    ["options"] = new JsonObject { ["negative_prompt"] = "blur\njitter" }
                };
                var parsedVideo = FalConfiguredRequestParser.Parse(rawVideoReq, catalog, "video");
                Assert.True(parsedVideo.Success);
                var vidLedgerPath = Path.Combine(dir, "video.jsonl");
                var vidLedger = new JsonlVideoJobLedger(vidLedgerPath);
                using var vidMedia = FalMediaSnapshot.Capture(parsedVideo.Request!, new Dictionary<MediaRef, ResolvedMedia>(), resources);
                var vidSnap = FalExecutionSnapshot.Create(parsedVideo.Request!, vidMedia);
                var vidModel = catalog.Definitions.Single(d => d.ModelId == "fal-ai/pixverse/v6");
                var vidReq = new VideoGenerationRequest(
                    "fal-ai/pixverse/v6",
                    VideoMode.T2V,
                    5,
                    "720p",
                    "16:9",
                    "shot 1\nshot 2",
                    null, null, null, null,
                    new FalModelOptions(parsedVideo.Input!, parsedVideo.Request!.Binding.OperationId),
                    1);
                var vidReg = new ConfiguredFalVideoRegistration(
                    vidModel,
                    new FalConfiguredExecutor(new FalApiClient(), () => null),
                    new FalAdapterRegistry(),
                    new FalDeclarativePricing().ForVideo(vidModel, new FalAdapterRegistry()));
                var entry = vidReg.Models["fal-ai/pixverse/v6"];
                var resolvedVidModel = new ResolvedVideoModel(
                    "fal-ai/pixverse/v6",
                    vidReg.ProviderName,
                    vidReg.Provider,
                    entry.Capability,
                    entry.PricingModel,
                    vidReg.OptionsCodec);
                var vidRecord = VideoJobRecordFactory.FromConfigured(
                    Guid.NewGuid(),
                    vidReq,
                    resolvedVidModel,
                    vidSnap,
                    DateTimeOffset.UtcNow);
                vidLedger.Append(vidRecord);

                var vidLines = File.ReadAllLines(vidLedgerPath);
                Assert.Single(vidLines);
                Assert.NotNull(JsonNode.Parse(vidLines[0]));
                var loadedVid = Assert.Single(vidLedger.ReadAll().Records);
                Assert.Equal("shot 1\nshot 2", loadedVid.NormalizedRequest.Prompt);
                Assert.NotNull(loadedVid.ConfiguredFalExecution?.Snapshot);
                Assert.Equal("blur\njitter", loadedVid.ConfiguredFalExecution!.Snapshot!.Request.EffectiveOptions["negative_prompt"]!.GetValue<string>());
            }
            finally
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        private sealed class CaptureHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _onSend;
            internal CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> onSend) => _onSend = onSend;
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _onSend(request);
        }

        private sealed class NoopObserver : IFalExecutionObserver
        {
            public Task<GenerationError?> BeforeUploadAsync(CancellationToken ct) => Task.FromResult<GenerationError?>(null);
            public Task<GenerationError?> BeforeDispatchAsync(CancellationToken ct) => Task.FromResult<GenerationError?>(null);
            public Task AcceptedAsync(ProviderJobHandle handle, CancellationToken ct) => Task.CompletedTask;
        }

        private sealed class SingleJobManager : IImageJobManager
        {
            private readonly ImageJobRecord _record;
            internal SingleJobManager(ImageJobRecord record) => _record = record;
            public Task<ImageJobSubmitResult> SubmitAsync(ImageJobStartRequest request, CancellationToken ct) => throw new NotSupportedException();
            public Task<ImageJobStatusResult> GetStatusAsync(Guid jobId, CancellationToken ct) => throw new NotSupportedException();
            public Task<ImageJobCancelResult> CancelAsync(Guid jobId, CancellationToken ct) => throw new NotSupportedException();
            public Task<ImageJobFetchResult> FetchResultAsync(Guid jobId, CancellationToken ct) => throw new NotSupportedException();
            public Task<ImageJobListResult> ListJobsAsync(int limit, CancellationToken ct)
                => Task.FromResult(new ImageJobListResult(new[] { _record }, limit));
            public void ReconcileInterruptedJobs() { }
        }

        private sealed class DummySecrets : IGenerationSecretStore
        {
            public string? GetSecret(string key) => null;
            public bool HasSecret(string key) => false;
            public string? GetPreview(string key) => null;
            public void SetSecret(string key, string value) { }
            public void RemoveSecret(string key) { }
        }
    }
}
