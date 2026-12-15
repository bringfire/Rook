using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Fal;
using Rook.Services.Vision.Generation;
using Xunit;

namespace Rook.Tests.Services.Reconstruction;

public sealed class ReconstructionRemoteAssetDownloaderTests : IDisposable
{
    private readonly List<string> _roots = new();

    public void Dispose()
    {
        foreach (var root in _roots)
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        public Queue<Func<HttpRequestMessage, HttpResponseMessage>> Responses = new();
        public List<HttpRequestMessage> Requests { get; } = new();
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls++;
            Requests.Add(r);
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(Responses.Dequeue()(r));
        }
    }

    private static HttpResponseMessage Ok(byte[] body, string mime = "model/gltf-binary", long? len = null)
    {
        var m = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        m.Content.Headers.ContentType = new MediaTypeHeaderValue(mime);
        if (len is { } l) m.Content.Headers.ContentLength = l;
        return m;
    }

    private static HttpResponseMessage Redirect(HttpStatusCode code, string location)
    {
        var m = new HttpResponseMessage(code);
        m.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return m;
    }

    private static IReconstructionRemoteAssetDownloader Make(StubHandler h, Func<string, long>? caps = null)
    {
        var registry = new ReconstructionProviderRegistry(new[]
        {
            new ReconstructionProviderRegistration(
                "fal",
                new FalReconstructionProvider(new FalApiTransport(new Rook.Services.Vision.Fal.FalApiClient(), () => "k")),
                new FalReconstructionSourceImagePublisher(new Rook.Services.Vision.Fal.FalApiClient(), new NullSecretStore()),
                FalReconstructionProvider.IsAllowedDownloadUri,
                FalReconstructionProvider.SupportedExtensions),
        });
        return new ReconstructionRemoteAssetDownloader(
            new HttpClient(h),
            registry,
            caps ?? (r => r.StartsWith("model_", StringComparison.Ordinal) ? 150_000_000L : 25_000_000L));
    }

    private string NewTempFile(string name = "asset.bin")
    {
        var root = Path.Combine(Path.GetTempPath(), $"rook-dl-{Guid.NewGuid():N}");
        _roots.Add(root);
        return Path.Combine(root, name);
    }

    private sealed class NullSecretStore : IGenerationSecretStore
    {
        public string? GetSecret(string secretKey) => null;
        public void SetSecret(string secretKey, string value) { }
        public void RemoveSecret(string secretKey) { }
        public bool HasSecret(string secretKey) => false;
        public string? GetPreview(string secretKey) => null;
    }

    [Fact]
    public async Task DownloadBytes_Success_ReturnsBytesAndMime()
    {
        var h = new StubHandler();
        h.Responses.Enqueue(_ => Ok(new byte[] { 1, 2, 3 }));
        var r = await Make(h).DownloadBytesAsync(new Uri("https://v3.fal.media/a.glb"), "fal", "model_glb", CancellationToken.None);
        Assert.True(r.Success);
        Assert.Equal(3, r.Bytes!.Length);
    }

    [Fact]
    public async Task DownloadToFile_StreamsAndReturnsBytesWritten()
    {
        var h = new StubHandler();
        var payload = new byte[] { 10, 20, 30, 40 };
        h.Responses.Enqueue(_ => Ok(payload));
        var dest = NewTempFile("model.glb");

        var r = await Make(h).DownloadToFileAsync(
            new Uri("https://v3.fal.media/files/model.glb"),
            "fal",
            "model_glb",
            dest,
            remainingPackageBudgetBytes: 300_000_000L,
            CancellationToken.None);

        Assert.True(r.Success);
        Assert.Equal(4, r.BytesWritten);
        Assert.Equal(payload, File.ReadAllBytes(dest));
    }

    [Fact]
    public async Task DownloadToFile_HeaderCapExceeded_FailsWithoutCreatingFile()
    {
        var h = new StubHandler();
        h.Responses.Enqueue(_ => Ok(new byte[] { 1 }, len: 200_000_000L));
        var dest = NewTempFile();

        var r = await Make(h).DownloadToFileAsync(
            new Uri("https://v3.fal.media/a.glb"), "fal", "model_glb", dest, 300_000_000L, CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, r.Error!.Code);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task DownloadToFile_StreamCapExceeded_DeletesPartialFile()
    {
        var big = new byte[26_000_000];
        var h = new StubHandler();
        h.Responses.Enqueue(_ => Ok(big)); // texture role -> 25 MB cap
        var dest = NewTempFile("tex.png");

        var r = await Make(h).DownloadToFileAsync(
            new Uri("https://v3.fal.media/t.png"), "fal", "texture", dest, 300_000_000L, CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, r.Error!.Code);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task DownloadToFile_RemainingPackageBudgetExceeded_DeletesPartialFile()
    {
        var h = new StubHandler();
        h.Responses.Enqueue(_ => Ok(new byte[1024]));
        var dest = NewTempFile("model.glb");

        var r = await Make(h).DownloadToFileAsync(
            new Uri("https://v3.fal.media/m.glb"), "fal", "model_glb", dest, remainingPackageBudgetBytes: 512L, CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal(GenerationErrorCode.UnsupportedMedia, r.Error!.Code);
        Assert.False(File.Exists(dest));
    }

    [Fact]
    public async Task DownloadToFile_EmptyBody_FailsAndDeletesFile()
    {
        var h = new StubHandler();
        h.Responses.Enqueue(_ => Ok(Array.Empty<byte>()));
        var dest = NewTempFile();

        var r = await Make(h).DownloadToFileAsync(
            new Uri("https://v3.fal.media/a.glb"), "fal", "model_glb", dest, 300_000_000L, CancellationToken.None);

        Assert.False(r.Success);
        Assert.False(File.Exists(dest));
    }

    [Theory]
    [InlineData("http://v3.fal.media/a.glb")]
    [InlineData("https://v3.fal.media:8443/a.glb")]
    [InlineData("https://user:pass@v3.fal.media/a.glb")]
    [InlineData("https://127.0.0.1/a.glb")]
    [InlineData("https://evil.example/a.glb")]
    public async Task Download_DisallowedUri_RejectedWithoutHttpCall(string rawUrl)
    {
        var h = new StubHandler();
        var dest = NewTempFile();

        var r = await Make(h).DownloadToFileAsync(
            new Uri(rawUrl), "fal", "model_glb", dest, 300_000_000L, CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal(GenerationErrorCode.InvalidRequest, r.Error!.Code);
        Assert.False(r.Error.Retryable);
        Assert.Equal(0, h.Calls);
    }

    [Fact]
    public async Task DownloadToFile_ValidRedirectUpTo3Hops_SucceedsWithZeroAuthorizationHeader()
    {
        var h = new StubHandler();
        h.Responses.Enqueue(_ => Redirect(HttpStatusCode.Redirect, "https://storage.googleapis.com/falserverless/hop1.glb"));
        h.Responses.Enqueue(_ => Redirect((HttpStatusCode)308, "https://v3.fal.media/final.glb"));
        h.Responses.Enqueue(_ => Ok(new byte[] { 5, 6, 7 }));
        var dest = NewTempFile();

        var r = await Make(h).DownloadToFileAsync(
            new Uri("https://v3.fal.media/start.glb"), "fal", "model_glb", dest, 300_000_000L, CancellationToken.None);

        Assert.True(r.Success);
        Assert.Equal(3, h.Calls);
        Assert.All(h.Requests, req => Assert.Null(req.Headers.Authorization));
        Assert.Equal(new byte[] { 5, 6, 7 }, File.ReadAllBytes(dest));
    }

    [Fact]
    public async Task DownloadToFile_RedirectToDisallowedHost_Rejected()
    {
        var h = new StubHandler();
        h.Responses.Enqueue(_ => Redirect(HttpStatusCode.Found, "https://attacker.invalid/secret.glb"));
        var dest = NewTempFile();

        var r = await Make(h).DownloadToFileAsync(
            new Uri("https://v3.fal.media/start.glb"), "fal", "model_glb", dest, 300_000_000L, CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal(GenerationErrorCode.InvalidRequest, r.Error!.Code);
        Assert.Equal(1, h.Calls);
    }

    [Fact]
    public async Task DownloadToFile_TooManyRedirects_Rejected()
    {
        var h = new StubHandler();
        for (var i = 0; i < 4; i++)
            h.Responses.Enqueue(_ => Redirect(HttpStatusCode.Found, $"https://v3.fal.media/hop{i}.glb"));
        var dest = NewTempFile();

        var r = await Make(h).DownloadToFileAsync(
            new Uri("https://v3.fal.media/start.glb"), "fal", "model_glb", dest, 300_000_000L, CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal(GenerationErrorCode.InvalidRequest, r.Error!.Code);
        Assert.Equal(4, h.Calls); // initial + 3 hops max; 4th redirect rejected before 5th call
    }

    [Fact]
    public async Task Download_404_NoRetry()
    {
        var h = new StubHandler();
        h.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var r = await Make(h).DownloadBytesAsync(new Uri("https://v3.fal.media/a.glb"), "fal", "model_glb", CancellationToken.None);
        Assert.False(r.Success);
        Assert.Equal(1, h.Calls);
    }

    [Fact]
    public async Task Download_500_RetriesThenFails()
    {
        var h = new StubHandler();
        for (int i = 0; i < 3; i++) h.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError));
        var r = await Make(h).DownloadBytesAsync(new Uri("https://v3.fal.media/a.glb"), "fal", "model_glb", CancellationToken.None);
        Assert.False(r.Success);
        Assert.Equal(3, h.Calls);
    }

    [Fact]
    public async Task Download_Cancellation_NoRetry()
    {
        var h = new StubHandler();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Make(h).DownloadBytesAsync(new Uri("https://v3.fal.media/a.glb"), "fal", "model_glb", cts.Token));
        Assert.Equal(0, h.Calls);
    }

    [Fact]
    public async Task DownloadToFile_MidStreamIOException_RetriesAndReturnsDependencyUnavailable()
    {
        var h = new StubHandler();
        for (int i = 0; i < 3; i++)
        {
            h.Responses.Enqueue(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new MidStreamFailingContent(),
            });
        }
        var dest = NewTempFile("midstream.glb");

        var r = await Make(h).DownloadToFileAsync(
            new Uri("https://v3.fal.media/files/midstream.glb"),
            "fal",
            "model_glb",
            dest,
            remainingPackageBudgetBytes: 300_000_000L,
            CancellationToken.None);

        Assert.False(r.Success);
        Assert.Equal(GenerationErrorCode.DependencyUnavailable, r.Error!.Code);
        Assert.True(r.Error.Retryable);
        Assert.Equal(3, h.Calls);
    }

    private sealed class MidStreamFailingContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            => throw new NotSupportedException();

        protected override Task<Stream> CreateContentReadStreamAsync()
            => Task.FromResult<Stream>(new MidStreamFailingStream());

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class MidStreamFailingStream : Stream
    {
        private int _reads;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("mid-stream reset");
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_reads++ == 0 && count >= 3)
            {
                buffer[offset] = 1;
                buffer[offset + 1] = 2;
                buffer[offset + 2] = 3;
                return Task.FromResult(3);
            }
            return Task.FromException<int>(new IOException("mid-stream reset"));
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
