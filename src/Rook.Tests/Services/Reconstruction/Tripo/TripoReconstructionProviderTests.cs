using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Tripo;
using Rook.Services.Vision.Generation;
using Xunit;

namespace Rook.Tests.Services.Reconstruction.Tripo;

public sealed class TripoReconstructionProviderTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    public void Dispose()
    {
        foreach (var path in _tempFiles)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }
    }

    [Fact]
    public async Task Submit_TextToModel_SendsModelAndPrompt()
    {
        var transport = new FakeTripoTransport();
        transport.Posts.Enqueue(Resp(200, """{"code":0,"status":"success","data":{"task_id":"task-t3d-1"}}"""));

        var req = new ReconstructionProviderSubmitRequest(
            "tripo/v3.1/text-to-model",
            "v3.1-20260211",
            ReconstructionOperationKind.TextToModel,
            Prompt: "a minimalist wooden chair",
            Views: Array.Empty<ReconstructionProviderViewInput>(),
            ParentProviderTaskId: null,
            ParentModelAsset: null,
            Options: new JsonObject { ["quad"] = true, ["pbr"] = true });

        var outcome = await new TripoReconstructionProvider(transport).SubmitAsync(req, CancellationToken.None);

        var queued = Assert.IsType<QueuedSubmitOutcome>(outcome);
        Assert.Equal("task-t3d-1", queued.Handle.ProviderJobId);
        Assert.Equal("generation/text-to-model", transport.LastPostPath);
        var sent = JsonNode.Parse(transport.LastPostBody!)!.AsObject();
        Assert.Equal("v3.1-20260211", sent["model"]!.GetValue<string>());
        Assert.Equal("a minimalist wooden chair", sent["prompt"]!.GetValue<string>());
        Assert.True(sent["quad"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Submit_ImageToModel_UsesScalarInputToken_NotObject()
    {
        var transport = new FakeTripoTransport();
        transport.Posts.Enqueue(Resp(200, """{"code":0,"status":"success","data":{"task_id":"task-i3d-1"}}"""));

        var req = new ReconstructionProviderSubmitRequest(
            "tripo/v3.1/image-to-model",
            "v3.1-20260211",
            ReconstructionOperationKind.ImageToModel,
            Prompt: null,
            Views: new[]
            {
                new ReconstructionProviderViewInput(
                    "front",
                    "input",
                    new PublishedSourceAsset("tripo_file_token", null, "file_tok_123", "png")),
            },
            ParentProviderTaskId: null,
            ParentModelAsset: null,
            Options: new JsonObject { ["quad"] = true, ["face_limit"] = 5000 });

        var outcome = await new TripoReconstructionProvider(transport).SubmitAsync(req, CancellationToken.None);

        var queued = Assert.IsType<QueuedSubmitOutcome>(outcome);
        Assert.Equal("task-i3d-1", queued.Handle.ProviderJobId);
        Assert.Equal("generation/image-to-model", transport.LastPostPath);
        var sent = JsonNode.Parse(transport.LastPostBody!)!.AsObject();
        var inputValue = Assert.IsAssignableFrom<JsonValue>(sent["input"]);
        Assert.Equal("file_tok_123", inputValue.GetValue<string>());
        Assert.Equal("v3.1-20260211", sent["model"]!.GetValue<string>());
    }

    [Fact]
    public async Task Submit_MultiviewToModel_SendsSparseSingleKeyObjectArray()
    {
        var transport = new FakeTripoTransport();
        transport.Posts.Enqueue(Resp(200, """{"code":0,"status":"success","data":{"task_id":"task-mv-1"}}"""));

        var req = new ReconstructionProviderSubmitRequest(
            "tripo/v3.1/multiview-to-model",
            "v3.1-20260211",
            ReconstructionOperationKind.MultiviewToModel,
            Prompt: null,
            Views: new[]
            {
                new ReconstructionProviderViewInput("front", "front", new PublishedSourceAsset("tripo_file_token", null, "tok-f")),
                new ReconstructionProviderViewInput("back", "back", new PublishedSourceAsset("tripo_file_token", null, "tok-b")),
            },
            ParentProviderTaskId: null,
            ParentModelAsset: null,
            Options: new JsonObject());

        var outcome = await new TripoReconstructionProvider(transport).SubmitAsync(req, CancellationToken.None);

        Assert.IsType<QueuedSubmitOutcome>(outcome);
        Assert.Equal("generation/multiview-to-model", transport.LastPostPath);
        var sent = JsonNode.Parse(transport.LastPostBody!)!.AsObject();
        var inputs = Assert.IsType<JsonArray>(sent["inputs"]);
        Assert.Equal(2, inputs.Count);
        Assert.Equal("tok-f", inputs[0]!.AsObject()["front"]!.GetValue<string>());
        Assert.Equal("tok-b", inputs[1]!.AsObject()["back"]!.GetValue<string>());
    }

    [Fact]
    public async Task Submit_MultiviewWithSingleView_FailsPrePostWithNotAccepted()
    {
        var transport = new FakeTripoTransport();
        var req = new ReconstructionProviderSubmitRequest(
            "tripo/v3.1/multiview-to-model",
            "v3.1-20260211",
            ReconstructionOperationKind.MultiviewToModel,
            Prompt: null,
            Views: new[]
            {
                new ReconstructionProviderViewInput("front", "front", new PublishedSourceAsset("tripo_file_token", null, "tok-f")),
            },
            ParentProviderTaskId: null,
            ParentModelAsset: null,
            Options: new JsonObject());

        var outcome = await new TripoReconstructionProvider(transport).SubmitAsync(req, CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(SubmissionDisposition.NotAccepted, failed.Disposition);
        Assert.Equal(GenerationErrorCode.InvalidRequest, failed.Error.Code);
        Assert.Null(transport.LastPostPath);
    }

    [Fact]
    public async Task Submit_Retopology_SendsScalarTaskIdAndDecimateEndpoint()
    {
        var transport = new FakeTripoTransport();
        transport.Posts.Enqueue(Resp(200, """{"code":0,"status":"success","data":{"task_id":"task-retopo-1"}}"""));

        var req = new ReconstructionProviderSubmitRequest(
            "tripo/v3.0/retopology",
            "v3.0",
            ReconstructionOperationKind.Retopology,
            Prompt: null,
            Views: Array.Empty<ReconstructionProviderViewInput>(),
            ParentProviderTaskId: "parent-task-999",
            ParentModelAsset: null,
            Options: new JsonObject { ["quad"] = true, ["face_limit"] = 4000 });

        var outcome = await new TripoReconstructionProvider(transport).SubmitAsync(req, CancellationToken.None);

        var queued = Assert.IsType<QueuedSubmitOutcome>(outcome);
        Assert.Equal("task-retopo-1", queued.Handle.ProviderJobId);
        Assert.Equal("mesh/decimate", transport.LastPostPath);
        var sent = JsonNode.Parse(transport.LastPostBody!)!.AsObject();
        Assert.Equal("parent-task-999", sent["input"]!.GetValue<string>());
        Assert.Equal("v3.0", sent["model"]!.GetValue<string>());
        Assert.True(sent["quad"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Submit_ConvertGlb_MapsTargetFormatToGltfWireField()
    {
        var transport = new FakeTripoTransport();
        transport.Posts.Enqueue(Resp(200, """{"code":0,"status":"success","data":{"task_id":"task-conv-1"}}"""));

        var req = new ReconstructionProviderSubmitRequest(
            "tripo/convert",
            "convert",
            ReconstructionOperationKind.Convert,
            Prompt: null,
            Views: Array.Empty<ReconstructionProviderViewInput>(),
            ParentProviderTaskId: null,
            ParentModelAsset: new PublishedSourceAsset("tripo_file_token", null, "file_model_tok"),
            Options: new JsonObject { ["target_format"] = "GLB" });

        var outcome = await new TripoReconstructionProvider(transport).SubmitAsync(req, CancellationToken.None);

        Assert.IsType<QueuedSubmitOutcome>(outcome);
        Assert.Equal("models/convert", transport.LastPostPath);
        var sent = JsonNode.Parse(transport.LastPostBody!)!.AsObject();
        Assert.Equal("file_model_tok", sent["input"]!.GetValue<string>());
        Assert.Equal("GLTF", sent["format"]!.GetValue<string>());
        Assert.False(sent.ContainsKey("target_format"));
        Assert.False(sent.ContainsKey("model"));
    }

    [Theory]
    [InlineData(ReconstructionOperationKind.ImageToModel, 500)]
    [InlineData(ReconstructionOperationKind.ImageToModel, 408)]
    [InlineData(ReconstructionOperationKind.ImageToModel, 302)]
    [InlineData(ReconstructionOperationKind.Retopology, 502)]
    [InlineData(ReconstructionOperationKind.Convert, 307)]
    public async Task Submit_IndeterminateHttpStatus_ReturnsUnknownDispositionForGenerationAndPostprocess(
        string opKind, int statusCode)
    {
        var transport = new FakeTripoTransport();
        transport.Posts.Enqueue(Resp(statusCode, "{}"));

        var req = MakeRequestForOp(opKind);
        var outcome = await new TripoReconstructionProvider(transport).SubmitAsync(req, CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(SubmissionDisposition.Unknown, failed.Disposition);
        Assert.False(failed.Error.Retryable);
        Assert.Equal("tripo_submission_unknown", failed.Error.ProviderErrorCode);
        Assert.Equal(1, transport.PostCallCount);
    }

    [Theory]
    [InlineData(ReconstructionOperationKind.ImageToModel)]
    [InlineData(ReconstructionOperationKind.Retopology)]
    public async Task Submit_TransportTimeoutOrCancelAfterDispatch_ReturnsUnknownWithoutRetry(string opKind)
    {
        var transport = new FakeTripoTransport { PostException = new OperationCanceledException("timed out") };

        var outcome = await new TripoReconstructionProvider(transport)
            .SubmitAsync(MakeRequestForOp(opKind), CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(SubmissionDisposition.Unknown, failed.Disposition);
        Assert.False(failed.Error.Retryable);
        Assert.Equal(1, transport.PostCallCount);
    }

    [Fact]
    public async Task Submit_400ValidationError_ReturnsNotAcceptedInvalidRequest()
    {
        var transport = new FakeTripoTransport();
        transport.Posts.Enqueue(Resp(400, """{"code":1004,"status":"error","message":"invalid face_limit"}"""));

        var outcome = await new TripoReconstructionProvider(transport)
            .SubmitAsync(MakeRequestForOp(ReconstructionOperationKind.Retopology), CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(SubmissionDisposition.NotAccepted, failed.Disposition);
        Assert.Equal(GenerationErrorCode.InvalidRequest, failed.Error.Code);
        Assert.Equal("tripo_1004", failed.Error.ProviderErrorCode);
    }

    [Fact]
    public async Task Submit_MissingTaskIdIn200_ReturnsUnknownDisposition()
    {
        var transport = new FakeTripoTransport();
        transport.Posts.Enqueue(Resp(200, """{"code":0,"status":"success","data":{}}"""));

        var outcome = await new TripoReconstructionProvider(transport)
            .SubmitAsync(MakeRequestForOp(ReconstructionOperationKind.ImageToModel), CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(SubmissionDisposition.Unknown, failed.Disposition);
        Assert.False(failed.Error.Retryable);
    }

    [Fact]
    public async Task CancelAsync_ReturnsLocalStopOnlyWithoutNetworkCalls()
    {
        var transport = new FakeTripoTransport();
        var outcome = await new TripoReconstructionProvider(transport)
            .CancelAsync(new ProviderJobHandle("task-123"), CancellationToken.None);

        Assert.IsType<LocalStopOnlyOutcome>(outcome);
        Assert.Equal(0, transport.GetCallCount);
        Assert.Equal(0, transport.PostCallCount);
    }

    [Fact]
    public async Task GetStatusAsync_MapsQueuedRunningSuccessAndFailed()
    {
        var transport = new FakeTripoTransport();
        transport.Gets.Enqueue(Resp(200, """{"code":0,"data":{"status":"queued","progress":0}}"""));
        transport.Gets.Enqueue(Resp(200, """{"code":0,"data":{"status":"running","progress":42}}"""));
        transport.Gets.Enqueue(Resp(200, """{"code":0,"data":{"status":"success","progress":100}}"""));
        transport.Gets.Enqueue(Resp(200, """{"code":0,"data":{"status":"banned"}}"""));

        var provider = new TripoReconstructionProvider(transport);
        var handle = new ProviderJobHandle("task_abc-123");

        var queued = Assert.IsType<InFlightStatusOutcome>(await provider.GetStatusAsync(handle, CancellationToken.None));
        Assert.Equal(GenerationLifecycleState.Pending, queued.State);

        var running = Assert.IsType<InFlightStatusOutcome>(await provider.GetStatusAsync(handle, CancellationToken.None));
        Assert.Equal(GenerationLifecycleState.Running, running.State);
        Assert.Equal(42.0, running.Progress!.PercentComplete);

        Assert.IsType<ProviderCompleteStatusOutcome>(await provider.GetStatusAsync(handle, CancellationToken.None));

        var banned = Assert.IsType<FailedStatusOutcome>(await provider.GetStatusAsync(handle, CancellationToken.None));
        Assert.Equal(GenerationErrorCode.ContentPolicy, banned.Error.Code);
        Assert.False(banned.Error.Retryable);
    }

    [Fact]
    public async Task FetchResultAsync_SuccessWithEmptyOutput_ReturnsNonRetryableFailedResultOutcome()
    {
        var transport = new FakeTripoTransport();
        transport.Gets.Enqueue(Resp(200, """{"code":0,"status":"success","data":{"task_id":"task-empty","status":"success","output":{}}}"""));

        var outcome = await new TripoReconstructionProvider(transport)
            .FetchResultAsync(new ProviderJobHandle("task-empty"), CancellationToken.None);

        var failed = Assert.IsType<FailedResultOutcome>(outcome);
        Assert.False(failed.Error.Retryable);
    }

    [Fact]
    public async Task GetBalanceAsync_MapsConfiguredAvailableRejectedAndUnconfigured()
    {
        var transport = new FakeTripoTransport();
        transport.Gets.Enqueue(Resp(200, """{"code":0,"status":"success","data":{"balance":1500.5,"frozen":25.0}}"""));
        transport.Gets.Enqueue(Resp(401, """{"code":2,"status":"error","message":"Invalid API key"}"""));
        transport.Gets.Enqueue(Resp(302, "{}"));

        var provider = new TripoReconstructionProvider(transport);

        var ok = await provider.GetBalanceAsync(CancellationToken.None);
        Assert.True(ok.Configured);
        Assert.True(ok.Available);
        Assert.Equal(1500.5, ok.Balance);
        Assert.Equal(25.0, ok.Frozen);
        Assert.Equal("credits", ok.Unit);

        var rejected = await provider.GetBalanceAsync(CancellationToken.None);
        Assert.True(rejected.Configured);
        Assert.False(rejected.Available);

        var redirected = await provider.GetBalanceAsync(CancellationToken.None);
        Assert.True(redirected.Configured);
        Assert.False(redirected.Available);

        transport.GetException = new ReconstructionCredentialMissingException("tripo");
        var unconfigured = await provider.GetBalanceAsync(CancellationToken.None);
        Assert.False(unconfigured.Configured);
        Assert.False(unconfigured.Available);
    }

    [Fact]
    public async Task SubmitAsync_DuplicateJsonKeysOnPaid2xx_ReturnsUnknownDisposition()
    {
        var transport = new FakeTripoTransport();
        transport.Posts.Enqueue(Resp(200, """{"code":0,"code":0,"data":{"task_id":"task_123"}}"""));
        var provider = new TripoReconstructionProvider(transport);

        var outcome = await provider.SubmitAsync(
            new ReconstructionProviderSubmitRequest(
                "tripo/t3d-v3.1",
                "v3.1-20260211",
                "text_to_model",
                "chair",
                Array.Empty<ReconstructionProviderViewInput>(),
                null,
                null,
                new JsonObject()),
            CancellationToken.None);

        var failed = Assert.IsType<FailedSubmitOutcome>(outcome);
        Assert.Equal(SubmissionDisposition.Unknown, failed.Disposition);
    }

    [Theory]
    [InlineData("https://openapi-dl.data.tripo3d.com/org/model.fbx", true)]
    [InlineData("https://cdn.data.tripo3d.com/file.glb", true)]
    [InlineData("https://openapi.tripo3d.ai/v3/tasks/123", false)]
    [InlineData("http://openapi-dl.data.tripo3d.com/org/model.fbx", false)]
    [InlineData("https://openapi-dl.data.tripo3d.com:8443/org/model.fbx", false)]
    [InlineData("https://user:pass@openapi-dl.data.tripo3d.com/org/model.fbx", false)]
    [InlineData("https://evil.example/model.fbx", false)]
    public void IsAllowedDownloadUri_EnforcesStrictTripoCdnRules(string url, bool expected)
        => Assert.Equal(expected, TripoReconstructionProvider.IsAllowedDownloadUri(new Uri(url)));

    [Fact]
    public async Task SourcePublisher_UploadsImageAndModelFile()
    {
        var transport = new FakeTripoTransport();
        transport.Uploads.Enqueue(Resp(200, """{"code":0,"status":"success","data":{"file_token":"file_img_1"}}"""));
        transport.Uploads.Enqueue(Resp(200, """{"code":0,"status":"success","data":{"file_token":"file_mdl_2"}}"""));

        var publisher = new TripoSourceAssetPublisher(transport);
        var img = await publisher.PublishAsync(new byte[] { 1, 2, 3 }, "image/png", "../../evil/photo.png", CancellationToken.None);
        Assert.Equal("tripo_file_token", img.Kind);
        Assert.Equal("file_img_1", img.Token);
        Assert.Equal("photo.png", transport.LastUploadedFileName);

        var tempModel = Path.Combine(Path.GetTempPath(), $"tripo-mdl-{Guid.NewGuid():N}.fbx");
        _tempFiles.Add(tempModel);
        File.WriteAllBytes(tempModel, new byte[] { 10, 20, 30 });
        var mdl = await publisher.PublishModelAsync(tempModel, "application/octet-stream", "mesh.fbx", CancellationToken.None);
        Assert.Equal("tripo_file_token", mdl.Kind);
        Assert.Equal("file_mdl_2", mdl.Token);
        Assert.Equal("fbx", mdl.FileExtension);
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("tasks/123?x=1")]
    [InlineData("https://evil.example/v3/tasks")]
    [InlineData("/v3/tasks")]
    public void TripoApiClient_ResolveEndpointUri_RejectsEscapingRelativePaths(string path)
        => Assert.Throws<ArgumentException>(() => TripoApiClient.ResolveEndpointUri(path));

    [Theory]
    [InlineData("task_123-ABC", true)]
    [InlineData("", false)]
    [InlineData("../evil", false)]
    [InlineData("id?foo=bar", false)]
    public void TripoApiClient_IsValidTaskId_RejectsTraversalAndQueries(string id, bool expected)
        => Assert.Equal(expected, TripoApiClient.IsValidTaskId(id));

    private static ReconstructionProviderSubmitRequest MakeRequestForOp(string opKind)
    {
        return opKind switch
        {
            ReconstructionOperationKind.Retopology => new ReconstructionProviderSubmitRequest(
                "tripo/v3.0/retopology", "v3.0", opKind, null,
                Array.Empty<ReconstructionProviderViewInput>(), "parent-1", null, new JsonObject { ["quad"] = true }),
            ReconstructionOperationKind.Convert => new ReconstructionProviderSubmitRequest(
                "tripo/convert", "convert", opKind, null,
                Array.Empty<ReconstructionProviderViewInput>(), "parent-1", null, new JsonObject { ["target_format"] = "FBX" }),
            _ => new ReconstructionProviderSubmitRequest(
                "tripo/v3.1/image-to-model", "v3.1-20260211", ReconstructionOperationKind.ImageToModel, null,
                new[] { new ReconstructionProviderViewInput("front", "input", new PublishedSourceAsset("tripo_file_token", null, "tok-1")) },
                null, null, new JsonObject()),
        };
    }

    private static TripoHttpResponse Resp(int statusCode, string body)
        => new(statusCode, body, new Dictionary<string, IReadOnlyList<string>>());

    private sealed class FakeTripoTransport : ITripoTransport
    {
        public Queue<TripoHttpResponse> Posts { get; } = new();
        public Queue<TripoHttpResponse> Gets { get; } = new();
        public Queue<TripoHttpResponse> Uploads { get; } = new();
        public Exception? PostException { get; set; }
        public Exception? GetException { get; set; }
        public string? LastPostPath { get; private set; }
        public string? LastPostBody { get; private set; }
        public string? LastUploadedFileName { get; private set; }
        public int PostCallCount { get; private set; }
        public int GetCallCount { get; private set; }

        public Task<TripoHttpResponse> PostJsonAsync(string relativePath, string bodyJson, CancellationToken ct)
        {
            PostCallCount++;
            LastPostPath = relativePath;
            LastPostBody = bodyJson;
            if (PostException is not null) throw PostException;
            return Task.FromResult(Posts.Dequeue());
        }

        public Task<TripoHttpResponse> GetAsync(string relativePath, CancellationToken ct)
        {
            GetCallCount++;
            if (GetException is not null) throw GetException;
            return Task.FromResult(Gets.Dequeue());
        }

        public Task<TripoHttpResponse> UploadFileAsync(byte[] bytes, string mimeType, string fileName, CancellationToken ct)
        {
            LastUploadedFileName = fileName;
            return Task.FromResult(Uploads.Dequeue());
        }

        public Task<TripoHttpResponse> UploadFileFromPathAsync(string localPath, string mimeType, string fileName, CancellationToken ct)
        {
            LastUploadedFileName = fileName;
            return Task.FromResult(Uploads.Dequeue());
        }
    }
}
