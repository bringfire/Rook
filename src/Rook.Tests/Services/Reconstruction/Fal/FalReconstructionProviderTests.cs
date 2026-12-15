using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Fal;
using Rook.Services.Vision.Fal;
using Rook.Services.Vision.Generation;
using Xunit;

namespace Rook.Tests.Services.Reconstruction.Fal;

public sealed class FalReconstructionProviderTests
{
    private const string HunyuanModelId = "fal-ai/hunyuan-3d/v3.1/rapid/image-to-3d";

    // Single-entry Views request helper — every legacy single-source construction routes through here.
    private static ReconstructionProviderSubmitRequest Req(
        string modelId, string url, JsonObject options, string field = "input_image_url", string? providerModelId = null)
        => new(
            modelId,
            providerModelId ?? modelId,
            ReconstructionOperationKind.ImageToModel,
            Prompt: null,
            new[]
            {
                new ReconstructionProviderViewInput(
                    "front",
                    field,
                    new PublishedSourceAsset("url", new Uri(url), Token: null, FileExtension: "png")),
            },
            ParentProviderTaskId: null,
            ParentModelAsset: null,
            options);

    [Fact]
    public async Task BuildSubmitPayload_WritesAllViewFields_FrontFirst()
    {
        var transport = new FakeTransport();
        transport.Posts.Enqueue(Resp(200, @"{""request_id"":""req-1"",""status_url"":""https://queue.fal.run/status/req-1""}"));

        await new FalReconstructionProvider(transport).SubmitAsync(
            new ReconstructionProviderSubmitRequest(
                HunyuanModelId,
                HunyuanModelId,
                ReconstructionOperationKind.ImageToModel,
                Prompt: null,
                new[]
                {
                    new ReconstructionProviderViewInput("front", "input_image_url", new PublishedSourceAsset("url", new Uri("https://rook.local/front.png"), null, "png")),
                    new ReconstructionProviderViewInput("back", "back_image_url", new PublishedSourceAsset("url", new Uri("https://rook.local/back.png"), null, "png")),
                    new ReconstructionProviderViewInput("left", "left_image_url", new PublishedSourceAsset("url", new Uri("https://rook.local/left.png"), null, "png")),
                },
                ParentProviderTaskId: null,
                ParentModelAsset: null,
                new JsonObject { ["generate_type"] = "Normal" }),
            CancellationToken.None);

        Assert.Contains(@"""input_image_url"":""https://rook.local/front.png""", transport.LastPostBody);
        Assert.Contains(@"""back_image_url"":""https://rook.local/back.png""", transport.LastPostBody);
        Assert.Contains(@"""left_image_url"":""https://rook.local/left.png""", transport.LastPostBody);
        Assert.Contains(@"""generate_type"":""Normal""", transport.LastPostBody);
        Assert.True(transport.LastPostBody!.IndexOf("input_image_url") < transport.LastPostBody.IndexOf("back_image_url"));
    }

    [Fact]
    public async Task Submit_OptionsCannotOverrideViewUrls_AndUsesProviderModelId()
    {
        var transport = new FakeTransport();
        transport.Posts.Enqueue(Resp(200, @"{""request_id"":""req-1"",""status_url"":""https://queue.fal.run/status/req-1""}"));

        await new FalReconstructionProvider(transport).SubmitAsync(
            Req(
                "alias-id",
                "https://rook.local/real-front.png",
                new JsonObject { ["input_image_url"] = "https://attacker.invalid/hijack.png", ["enable_pbr"] = true },
                providerModelId: "fal-ai/custom/endpoint"),
            CancellationToken.None);

        Assert.Equal("https://queue.fal.run/fal-ai/custom/endpoint", transport.LastPostUrl!.ToString());
        Assert.Contains(@"""input_image_url"":""https://rook.local/real-front.png""", transport.LastPostBody);
        Assert.DoesNotContain("attacker.invalid", transport.LastPostBody);
    }

    [Fact]
    public async Task Submit_Queued_ReturnsHandleWithRequestIdAndUrls()
    {
        var transport = new FakeTransport();
        transport.Posts.Enqueue(Resp(200, @"{
            ""request_id"":""req-123"",
            ""status_url"":""https://queue.fal.run/status/req-123"",
            ""response_url"":""https://queue.fal.run/response/req-123"",
            ""cancel_url"":""https://queue.fal.run/cancel/req-123""}"));

        var outcome = await new FalReconstructionProvider(transport).SubmitAsync(
            Req(HunyuanModelId, "https://rook.local/source.png",
                JsonNode.Parse(@"{""enable_pbr"":true,""enable_geometry"":false}")!.AsObject()),
            CancellationToken.None);

        var queued = Assert.IsType<QueuedSubmitOutcome>(outcome);
        Assert.Equal("req-123", queued.Handle.ProviderJobId);
        Assert.Equal("https://queue.fal.run/status/req-123", queued.Handle.StatusUrl!.ToString());
        Assert.Equal("https://queue.fal.run/response/req-123", queued.Handle.ResponseUrl!.ToString());
        Assert.Equal("https://queue.fal.run/cancel/req-123", queued.Handle.CancelUrl!.ToString());
        Assert.Equal("PUT", queued.Handle.CancelHttpMethod);

        // input image url + boolean options forwarded verbatim in the submit payload
        Assert.Contains(@"""input_image_url"":""https://rook.local/source.png""", transport.LastPostBody);
        Assert.Contains(@"""enable_pbr"":true", transport.LastPostBody);
        Assert.Contains(@"""enable_geometry"":false", transport.LastPostBody);
    }

    [Fact]
    public async Task BuildSubmitPayload_UsesNamedField_WhenProvided()
    {
        // BuildSubmitPayload is private; exercise it through the public submit path and capture the
        // posted body. A view field ("image_url", e.g. BiRefNet v2) must key the source url.
        var transport = new FakeTransport();
        transport.Posts.Enqueue(Resp(200, @"{
            ""request_id"":""req-1"",
            ""status_url"":""https://queue.fal.run/status/req-1""}"));

        await new FalReconstructionProvider(transport).SubmitAsync(
            Req("fal-ai/birefnet/v2", "https://rook.local/source.png", new JsonObject(), field: "image_url"),
            CancellationToken.None);

        Assert.Contains(@"""image_url"":""https://rook.local/source.png""", transport.LastPostBody);
        Assert.DoesNotContain("input_image_url", transport.LastPostBody);
    }

    [Fact]
    public async Task BuildSubmitPayload_UsesInputImageUrl_ForDefaultField()
    {
        // The 3D path keys the source url as input_image_url (the helper's default field).
        var transport = new FakeTransport();
        transport.Posts.Enqueue(Resp(200, @"{
            ""request_id"":""req-1"",
            ""status_url"":""https://queue.fal.run/status/req-1""}"));

        await new FalReconstructionProvider(transport).SubmitAsync(
            Req(HunyuanModelId, "https://rook.local/source.png", new JsonObject()),
            CancellationToken.None);

        Assert.Contains(@"""input_image_url"":""https://rook.local/source.png""", transport.LastPostBody);
    }

    [Fact]
    public async Task Submit_401_ReturnsFailedSubmitTyped()
    {
        var transport = new FakeTransport();
        transport.Posts.Enqueue(Resp(401, @"{""detail"":""bad key""}"));

        var outcome = await new FalReconstructionProvider(transport).SubmitAsync(
            Req(HunyuanModelId, "https://rook.local/s.png", new JsonObject()),
            CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(GenerationErrorCode.DependencyUnavailable, failed.Error.Code);
    }

    [Theory]
    [InlineData(200, "{\"status_url\":\"https://queue.fal.run/s\"}")]
    [InlineData(200, "truncated")]
    [InlineData(408, "timeout")]
    [InlineData(502, "gateway error")]
    public async Task Submit_UnconfirmedAcceptance_IsNotRetryable(int status, string body)
    {
        var transport = new FakeTransport();
        transport.Posts.Enqueue(Resp(status, body));

        var outcome = await new FalReconstructionProvider(transport).SubmitAsync(
            Req(HunyuanModelId, "https://rook.local/s.png", new JsonObject()),
            CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(SubmissionDisposition.Unknown, failed.Disposition);
        Assert.False(failed.Error.Retryable);
    }

    [Fact]
    public async Task Submit_TransportThrowsHttpRequestException_PreservesUncertainty()
    {
        var transport = new FakeTransport { PostException = new HttpRequestException("connection reset") };

        var outcome = await new FalReconstructionProvider(transport).SubmitAsync(
            Req(HunyuanModelId, "https://rook.local/s.png", new JsonObject()),
            CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(GenerationErrorCode.DependencyUnavailable, failed.Error.Code);
        Assert.Equal(SubmissionDisposition.Unknown, failed.Disposition);
        Assert.False(failed.Error.Retryable);
    }

    [Fact]
    public async Task Submit_TransportTimesOut_PreservesUncertainty()
    {
        // A TaskCanceledException with no cancellation requested is an HttpClient timeout, not a caller
        // cancel. The queue may already have accepted the job.
        var transport = new FakeTransport { PostException = new TaskCanceledException("timed out") };

        var outcome = await new FalReconstructionProvider(transport).SubmitAsync(
            Req(HunyuanModelId, "https://rook.local/s.png", new JsonObject()),
            CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(GenerationErrorCode.DependencyUnavailable, failed.Error.Code);
        Assert.Equal(SubmissionDisposition.Unknown, failed.Disposition);
        Assert.False(failed.Error.Retryable);
    }

    [Fact]
    public async Task Submit_CallerCancels_PropagatesOperationCanceled()
    {
        // When the caller's token IS cancelled, cancellation must propagate (cooperative shutdown), not
        // be swallowed into a retryable provider failure.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var transport = new FakeTransport { PostException = new OperationCanceledException(cts.Token) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new FalReconstructionProvider(transport).SubmitAsync(
                Req(HunyuanModelId, "https://rook.local/s.png", new JsonObject()),
                cts.Token));
    }

    [Fact]
    public void Transport_MissingApiKey_ThrowsCredentialMissing_Synchronously()
    {
        // Key() is evaluated synchronously before the Task is returned, so this throws synchronously
        // (assert with Assert.Throws, NOT Assert.ThrowsAsync).
        var transport = new FalApiTransport(new FalApiClient(), () => null);

        Assert.Throws<ReconstructionCredentialMissingException>(() =>
        {
            _ = transport.PostJsonAsync(new Uri("https://queue.fal.run/req"), "{}", CancellationToken.None);
        });
        Assert.Throws<ReconstructionCredentialMissingException>(() =>
        {
            _ = transport.GetAsync(new Uri("https://queue.fal.run/req"), CancellationToken.None);
        });
        Assert.Throws<ReconstructionCredentialMissingException>(() =>
        {
            _ = transport.SendAsync(HttpMethod.Put, new Uri("https://queue.fal.run/req"), null, CancellationToken.None);
        });
    }

    [Fact]
    public async Task Status_TransportThrows_ReturnsFailedDependencyUnavailableRetryable()
    {
        var transport = new FakeTransport { GetException = new HttpRequestException("connection reset") };

        var outcome = await new FalReconstructionProvider(transport).GetStatusAsync(
            new ProviderJobHandle("req-123", statusUrl: new Uri("https://queue.fal.run/status/req-123")),
            CancellationToken.None);

        var failed = Assert.IsType<FailedStatusOutcome>(outcome);
        Assert.Equal(GenerationErrorCode.DependencyUnavailable, failed.Error.Code);
        Assert.True(failed.Error.Retryable);
    }

    [Fact]
    public async Task Fetch_TransportThrows_ReturnsFailedDependencyUnavailableRetryable()
    {
        var transport = new FakeTransport { GetException = new TaskCanceledException("timed out") };

        var outcome = await new FalReconstructionProvider(transport).FetchResultAsync(
            new ProviderJobHandle("req-123", responseUrl: new Uri("https://queue.fal.run/response/req-123")),
            CancellationToken.None);

        var failed = Assert.IsType<FailedResultOutcome>(outcome);
        Assert.Equal(GenerationErrorCode.DependencyUnavailable, failed.Error.Code);
        Assert.True(failed.Error.Retryable);
    }

    [Fact]
    public async Task Cancel_TransportThrows_ReturnsFailedCancelDependencyUnavailable()
    {
        var transport = new FakeTransport { SendException = new HttpRequestException("connection reset") };

        var outcome = await new FalReconstructionProvider(transport).CancelAsync(
            new ProviderJobHandle("req-123", cancelUrl: new Uri("https://queue.fal.run/cancel/req-123"), cancelHttpMethod: "PUT"),
            CancellationToken.None);

        var failed = Assert.IsType<FailedCancelOutcome>(outcome);
        Assert.Equal(GenerationErrorCode.DependencyUnavailable, failed.Error.Code);
    }

    [Fact]
    public async Task Status_InProgress_MapsToInFlight()
    {
        var transport = new FakeTransport();
        transport.Gets.Enqueue(Resp(200, @"{""status"":""IN_PROGRESS"",""request_id"":""req-123""}"));

        var outcome = await new FalReconstructionProvider(transport).GetStatusAsync(
            new ProviderJobHandle("req-123", statusUrl: new Uri("https://queue.fal.run/status/req-123")),
            CancellationToken.None);

        Assert.IsType<InFlightStatusOutcome>(outcome);
        Assert.Equal("https://queue.fal.run/status/req-123", transport.LastGetUrl!.ToString());
    }

    [Fact]
    public async Task Status_Completed_MapsToProviderComplete()
    {
        var transport = new FakeTransport();
        transport.Gets.Enqueue(Resp(200, @"{""status"":""COMPLETED"",""request_id"":""req-123""}"));

        var outcome = await new FalReconstructionProvider(transport).GetStatusAsync(
            new ProviderJobHandle("req-123", statusUrl: new Uri("https://queue.fal.run/status/req-123")),
            CancellationToken.None);

        Assert.IsType<ProviderCompleteStatusOutcome>(outcome);
    }

    [Fact]
    public async Task Status_429NeedsRetry_ReturnsFailedRetryableQuota()
    {
        var transport = new FakeTransport();
        transport.Gets.Enqueue(new FalHttpResponse(
            429,
            "{}",
            new Dictionary<string, IReadOnlyList<string>> { ["x-fal-needs-retry"] = new[] { "true" } }));

        var outcome = await new FalReconstructionProvider(transport).GetStatusAsync(
            new ProviderJobHandle("req-123", statusUrl: new Uri("https://queue.fal.run/status/req-123")),
            CancellationToken.None);

        var failed = Assert.IsType<FailedStatusOutcome>(outcome);
        Assert.Equal(GenerationErrorCode.QuotaExceeded, failed.Error.Code);
        Assert.True(failed.Error.Retryable);
    }

    [Fact]
    public async Task Status_NoStatusUrl_ReturnsFailed()
    {
        var outcome = await new FalReconstructionProvider(new FakeTransport()).GetStatusAsync(
            new ProviderJobHandle("req-123"),
            CancellationToken.None);

        Assert.IsType<FailedStatusOutcome>(outcome);
    }

    [Fact]
    public async Task Fetch_HunyuanModelUrlsBucket_MapsRolesAndExtensions()
    {
        var artifacts = await FetchArtifacts(@"{
            ""model_urls"":{
                ""glb"":{""url"":""https://example.test/model.glb""},
                ""obj"":{""url"":""https://example.test/model.obj""},
                ""mtl"":{""url"":""https://example.test/material.mtl""}
            },
            ""texture"":{""url"":""https://example.test/texture.png""},
            ""thumbnail"":{""url"":""https://example.test/thumb.png""}}");

        Assert.Contains(artifacts, a => a.Role == ReconstructionFileRoles.ModelGlb);
        Assert.Contains(artifacts, a => a.Role == ReconstructionFileRoles.ModelObj);
        Assert.Contains(artifacts, a => a.Role == ReconstructionFileRoles.MaterialMtl);
        Assert.Contains(artifacts, a => a.Role == ReconstructionFileRoles.Texture);
        Assert.Contains(artifacts, a => a.Role == ReconstructionFileRoles.Thumbnail);
        Assert.Equal("glb", Extension(artifacts, ReconstructionFileRoles.ModelGlb));
    }

    [Fact]
    public async Task Fetch_RootModelGlbPointingToObj_NormalizesToObjRole()
    {
        var artifacts = await FetchArtifacts(@"{
            ""model_glb"":{""url"":""https://example.test/hunyuan.obj""},
            ""model_urls"":{""mtl"":{""url"":""https://example.test/hunyuan.mtl""}},
            ""texture"":{""url"":""https://example.test/texture.png""}}");

        Assert.DoesNotContain(artifacts, a => a.Role == ReconstructionFileRoles.ModelGlb);
        Assert.Contains(artifacts, a => a.Role == ReconstructionFileRoles.ModelObj);
        Assert.Equal("obj", Extension(artifacts, ReconstructionFileRoles.ModelObj));
        Assert.Contains(artifacts, a => a.Role == ReconstructionFileRoles.MaterialMtl);
    }

    [Fact]
    public async Task Fetch_ProviderFileNameAndContentType_NormalizesRoleAndExtension()
    {
        var artifacts = await FetchArtifacts(@"{
            ""model_glb"":{
                ""url"":""https://cdn.example.test/download?id=asset"",
                ""file_name"":""hunyuan-output.obj"",
                ""content_type"":""model/obj""}}");

        Assert.DoesNotContain(artifacts, a => a.Role == ReconstructionFileRoles.ModelGlb);
        Assert.Contains(artifacts, a => a.Role == ReconstructionFileRoles.ModelObj);
        Assert.Equal("obj", Extension(artifacts, ReconstructionFileRoles.ModelObj));
    }

    [Fact]
    public async Task Fetch_MeshyTextureMaps_PreserveSubroles()
    {
        var artifacts = await FetchArtifacts(@"{
            ""model_glb"":{""url"":""https://example.test/meshy.glb""},
            ""texture_urls"":{
                ""base_color"":{""url"":""https://example.test/base_color.png""},
                ""normal"":{""url"":""https://example.test/normal.png""},
                ""roughness"":{""url"":""https://example.test/roughness.png""}}}");

        Assert.Contains(artifacts, a => a.Role == ReconstructionFileRoles.ModelGlb);
        Assert.Contains(artifacts, a => a.Role == "texture_base_color");
        Assert.Contains(artifacts, a => a.Role == "texture_normal");
        Assert.Contains(artifacts, a => a.Role == "texture_roughness");
    }

    [Fact]
    public async Task Fetch_BirefnetBody_ReturnsSuccessWithImageAndMaskArtifacts()
    {
        // A REAL remove_background result body must fetch as a SuccessResultOutcome (NOT the "no
        // recognizable asset URLs" failure) now that the shared mapper recognizes image/mask_image.
        var transport = new FakeTransport();
        transport.Gets.Enqueue(Resp(200, @"{
            ""image"":{""url"":""https://example.test/out.png""},
            ""mask_image"":{""url"":""https://example.test/mask.png""}}"));

        var outcome = await new FalReconstructionProvider(transport).FetchResultAsync(
            new ProviderJobHandle("req-123", responseUrl: new Uri("https://queue.fal.run/response/req-123")),
            CancellationToken.None);

        var success = Assert.IsType<SuccessResultOutcome>(outcome);
        Assert.Contains(success.Envelope.Artifacts, a => a.Role == ReconstructionFileRoles.Image);
        Assert.Contains(success.Envelope.Artifacts, a => a.Role == ReconstructionFileRoles.Mask);
    }

    [Fact]
    public async Task Fetch_422_ReturnsFailedResult()
    {
        var transport = new FakeTransport();
        transport.Gets.Enqueue(Resp(422, @"{""detail"":""bad""}"));

        var outcome = await new FalReconstructionProvider(transport).FetchResultAsync(
            new ProviderJobHandle("req-123", responseUrl: new Uri("https://queue.fal.run/response/req-123")),
            CancellationToken.None);

        Assert.IsType<FailedResultOutcome>(outcome);
    }

    [Fact]
    public async Task Fetch_NoRecognizableAssets_ReturnsFailedResult()
    {
        var transport = new FakeTransport();
        transport.Gets.Enqueue(Resp(200, @"{""unrelated"":true}"));

        var outcome = await new FalReconstructionProvider(transport).FetchResultAsync(
            new ProviderJobHandle("req-123", responseUrl: new Uri("https://queue.fal.run/response/req-123")),
            CancellationToken.None);

        Assert.IsType<FailedResultOutcome>(outcome);
    }

    [Fact]
    public async Task Cancel_Success_ReturnsCanceled()
    {
        var transport = new FakeTransport();
        transport.Sends.Enqueue(Resp(200, "{}"));

        var outcome = await new FalReconstructionProvider(transport).CancelAsync(
            new ProviderJobHandle("req-123", cancelUrl: new Uri("https://queue.fal.run/cancel/req-123"), cancelHttpMethod: "PUT"),
            CancellationToken.None);

        Assert.IsType<CanceledOutcome>(outcome);
    }

    [Fact]
    public async Task Cancel_NoCancelUrl_ReturnsAlreadyTerminal()
    {
        var outcome = await new FalReconstructionProvider(new FakeTransport()).CancelAsync(
            new ProviderJobHandle("req-123"),
            CancellationToken.None);

        Assert.IsType<AlreadyTerminalOutcome>(outcome);
    }

    [Fact]
    public async Task Cancel_202CancellationRequested_ReturnsFailedCancelWithFalCancellationRequestedCode()
    {
        var transport = new FakeTransport();
        transport.Sends.Enqueue(Resp(202, @"{""status"":""CANCELLATION_REQUESTED""}"));

        var outcome = await new FalReconstructionProvider(transport).CancelAsync(
            new ProviderJobHandle("req-123", cancelUrl: new Uri("https://queue.fal.run/cancel/req-123"), cancelHttpMethod: "PUT"),
            CancellationToken.None);

        var failed = Assert.IsType<FailedCancelOutcome>(outcome);
        Assert.Equal("fal_cancellation_requested", failed.Error.ProviderErrorCode);
        Assert.False(failed.Error.Retryable);
    }

    [Fact]
    public async Task Cancel_400WithErrorNoStatus_ReturnsFailedCancelInsteadOfAlreadyTerminal()
    {
        var transport = new FakeTransport();
        transport.Sends.Enqueue(Resp(400, @"{""detail"":""cancel rejected by validation""}"));

        var outcome = await new FalReconstructionProvider(transport).CancelAsync(
            new ProviderJobHandle("req-123", cancelUrl: new Uri("https://queue.fal.run/cancel/req-123"), cancelHttpMethod: "PUT"),
            CancellationToken.None);

        Assert.IsType<FailedCancelOutcome>(outcome);
    }

    [Fact]
    public async Task Cancel_200MalformedBody_ReturnsFailedCancelInsteadOfCanceled()
    {
        var transport = new FakeTransport();
        transport.Sends.Enqueue(Resp(200, "not-json"));

        var outcome = await new FalReconstructionProvider(transport).CancelAsync(
            new ProviderJobHandle("req-123", cancelUrl: new Uri("https://queue.fal.run/cancel/req-123"), cancelHttpMethod: "PUT"),
            CancellationToken.None);

        var failed = Assert.IsType<FailedCancelOutcome>(outcome);
        Assert.Equal(GenerationErrorCode.ExecutionFailed, failed.Error.Code);
    }

    [Theory]
    [InlineData("null")]
    [InlineData(@"{""status"":false}")]
    [InlineData(@"{""unexpected"":true}")]
    [InlineData(@"{""status"":""OK"",""error"":""boom""}")]
    public async Task Cancel_200UnrecognizedOrJsonNullBody_ReturnsFailedCancelInsteadOfCanceled(string body)
    {
        var transport = new FakeTransport();
        transport.Sends.Enqueue(Resp(200, body));

        var outcome = await new FalReconstructionProvider(transport).CancelAsync(
            new ProviderJobHandle("req-123", cancelUrl: new Uri("https://queue.fal.run/cancel/req-123"), cancelHttpMethod: "PUT"),
            CancellationToken.None);

        var failed = Assert.IsType<FailedCancelOutcome>(outcome);
        Assert.Equal(GenerationErrorCode.ExecutionFailed, failed.Error.Code);
    }

    [Theory]
    [InlineData("https://v3.fal.media/files/monkey/model.glb", true)]
    [InlineData("https://storage.googleapis.com/falserverless/model.glb", true)]
    [InlineData("http://v3.fal.media/files/model.glb", false)]
    [InlineData("https://v3.fal.media:8443/files/model.glb", false)]
    [InlineData("https://user:pass@v3.fal.media/files/model.glb", false)]
    [InlineData("https://127.0.0.1/model.glb", false)]
    [InlineData("https://evil.example/model.glb", false)]
    public void IsAllowedDownloadUri_EnforcesFalCdnAllowlist(string rawUrl, bool expected)
    {
        Assert.Equal(expected, FalReconstructionProvider.IsAllowedDownloadUri(new Uri(rawUrl)));
    }

    [Fact]
    public async Task Submit_MeshyTopLevelPrompt_MapsToTexturePromptWithPrecedence()
    {
        var transport = new FakeTransport();
        for (var i = 0; i < 3; i++)
        {
            transport.Posts.Enqueue(Resp(200, """
            {
              "request_id": "req-meshy",
              "status_url": "https://queue.fal.run/s",
              "response_url": "https://queue.fal.run/r",
              "cancel_url": "https://queue.fal.run/c"
            }
            """));
        }

        var provider = new FalReconstructionProvider(transport);
        var views = new[] { new ReconstructionProviderViewInput("front", "image_url", new PublishedSourceAsset("fal_file", new Uri("https://v3.fal.media/x.png"), Token: null)) };

        await provider.SubmitAsync(
            new ReconstructionProviderSubmitRequest("fal-ai/meshy/v6/image-to-3d", "fal-ai/meshy/v6/image-to-3d", ReconstructionOperationKind.ImageToModel, "brushed bronze", views, null, null, new JsonObject()),
            CancellationToken.None);
        var sent1 = JsonNode.Parse(transport.LastPostBody!)!.AsObject();
        Assert.Equal("brushed bronze", sent1["texture_prompt"]!.GetValue<string>());

        await provider.SubmitAsync(
            new ReconstructionProviderSubmitRequest("fal-ai/meshy/v6/image-to-3d", "fal-ai/meshy/v6/image-to-3d", ReconstructionOperationKind.ImageToModel, "brushed bronze", views, null, null, new JsonObject { ["texture_prompt"] = "weathered brass" }),
            CancellationToken.None);
        var sent2 = JsonNode.Parse(transport.LastPostBody!)!.AsObject();
        Assert.Equal("weathered brass", sent2["texture_prompt"]!.GetValue<string>());

        await provider.SubmitAsync(
            new ReconstructionProviderSubmitRequest("fal-ai/meshy/v6/image-to-3d", "fal-ai/meshy/v6/image-to-3d", ReconstructionOperationKind.ImageToModel, "brushed bronze", views, null, null, new JsonObject { ["should_texture"] = false }),
            CancellationToken.None);
        var sent3 = JsonNode.Parse(transport.LastPostBody!)!.AsObject();
        Assert.False(sent3.ContainsKey("texture_prompt"));
    }

    private static async Task<IReadOnlyList<ResultArtifact>> FetchArtifacts(string resultJson)
    {
        var transport = new FakeTransport();
        transport.Gets.Enqueue(Resp(200, resultJson));
        var outcome = await new FalReconstructionProvider(transport).FetchResultAsync(
            new ProviderJobHandle("req-123", responseUrl: new Uri("https://queue.fal.run/response/req-123")),
            CancellationToken.None);
        return Assert.IsType<SuccessResultOutcome>(outcome).Envelope.Artifacts;
    }

    private static string? Extension(IReadOnlyList<ResultArtifact> artifacts, string role)
    {
        var artifact = artifacts.Single(a => a.Role == role);
        return artifact.ProviderMetadata.TryGetValue("file_extension", out var ext)
            && ext is JsonValue value
            && value.TryGetValue<string>(out var text)
                ? text
                : null;
    }

    private static FalHttpResponse Resp(int statusCode, string body)
        => new(statusCode, body, new Dictionary<string, IReadOnlyList<string>>());

    private sealed class FakeTransport : IFalTransport
    {
        public Queue<FalHttpResponse> Posts { get; } = new();
        public Queue<FalHttpResponse> Gets { get; } = new();
        public Queue<FalHttpResponse> Sends { get; } = new();
        public Uri? LastPostUrl { get; private set; }
        public string? LastPostBody { get; private set; }
        public Uri? LastGetUrl { get; private set; }

        // When set, the corresponding transport call throws instead of dequeuing a response — models a
        // socket/timeout fault from the underlying HttpClient (FalApiClient does not wrap the JSON path).
        public Exception? PostException { get; set; }
        public Exception? GetException { get; set; }
        public Exception? SendException { get; set; }

        public Task<FalHttpResponse> PostJsonAsync(Uri url, string bodyJson, CancellationToken ct)
        {
            LastPostUrl = url;
            LastPostBody = bodyJson;
            if (PostException is not null) throw PostException;
            return Task.FromResult(Posts.Dequeue());
        }

        public Task<FalHttpResponse> GetAsync(Uri url, CancellationToken ct)
        {
            LastGetUrl = url;
            if (GetException is not null) throw GetException;
            return Task.FromResult(Gets.Dequeue());
        }

        public Task<FalHttpResponse> SendAsync(HttpMethod method, Uri url, string? bodyJson, CancellationToken ct)
        {
            if (SendException is not null) throw SendException;
            return Task.FromResult(Sends.Dequeue());
        }
    }
}
