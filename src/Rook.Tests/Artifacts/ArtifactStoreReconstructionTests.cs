using System;
using System.Collections.Generic;
using System.IO;
using Rook.Artifacts;
using Xunit;

namespace Rook.Tests.Artifacts;

public sealed class ArtifactStoreReconstructionTests : IDisposable
{
    private readonly List<string> _roots = new();

    public void Dispose()
    {
        foreach (var r in _roots)
        {
            if (Directory.Exists(r))
                Directory.Delete(r, recursive: true);
        }
    }

    [Fact]
    public void CreateFromFiles_HonorsExplicitArtifactId_AndReconTempPrefix()
    {
        var root = NewTempRoot();
        Directory.CreateDirectory(root);
        var store = new ArtifactStore(root);
        var srcFile = Path.Combine(root, "src.glb");
        File.WriteAllBytes(srcFile, new byte[] { 1, 2, 3, 4 });

        var explicitId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var artifact = store.CreateFromFiles(
            "reconstruction_package",
            new[] { new BlobFileInput("model_glb", srcFile, "glb", ExpectedBytes: 4) },
            ownerJobId: jobId,
            artifactId: explicitId,
            tempDomainPrefix: ArtifactStore.ReconJobTempMarker);

        Assert.Equal(explicitId, artifact.Id);
        Assert.NotNull(store.Get(explicitId));
        Assert.Equal(4, File.ReadAllBytes(store.GetBlobAbsolutePath(explicitId, "model_glb")).Length);
    }

    [Fact]
    public void CreateFromFiles_ExistingPartialSameDayTempDir_ClearedBeforeRewrite()
    {
        var root = NewTempRoot();
        Directory.CreateDirectory(root);
        var store = new ArtifactStore(root);
        var srcFile = Path.Combine(root, "src.glb");
        File.WriteAllBytes(srcFile, new byte[] { 10, 20, 30 });

        var explicitId = Guid.NewGuid();
        var jobId = Guid.NewGuid();
        var dayDir = Path.Combine(root, DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"));
        var staleTmpDir = Path.Combine(dayDir, $"{explicitId:D}{ArtifactStore.ReconJobTempMarker}{jobId:D}.tmp");
        Directory.CreateDirectory(staleTmpDir);
        File.WriteAllBytes(Path.Combine(staleTmpDir, "model_glb.glb"), new byte[] { 99 });

        var artifact = store.CreateFromFiles(
            "reconstruction_package",
            new[] { new BlobFileInput("model_glb", srcFile, "glb", ExpectedBytes: 3) },
            ownerJobId: jobId,
            artifactId: explicitId,
            tempDomainPrefix: ArtifactStore.ReconJobTempMarker);

        Assert.Equal(explicitId, artifact.Id);
        Assert.Equal(new byte[] { 10, 20, 30 }, File.ReadAllBytes(store.GetBlobAbsolutePath(explicitId, "model_glb")));
    }

    [Fact]
    public void SweepIsolation_ImageSweepSkipsReconTemps_AndReconSweepSkipsImageTemps()
    {
        var root = NewTempRoot();
        Directory.CreateDirectory(root);
        var store = new ArtifactStore(root);
        var dayDir = Path.Combine(root, DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"));
        var imgJobId = Guid.NewGuid();
        var reconUnlockedJobId = Guid.NewGuid();
        var reconLockedJobId = Guid.NewGuid();

        var imgTmp = Path.Combine(dayDir, $"{Guid.NewGuid():D}.job-{imgJobId:D}.tmp");
        var imgStage = Path.Combine(store.StagingRoot, $"rook-vision-stage-{imgJobId:D}");
        var reconUnlockedTmp = Path.Combine(dayDir, $"{Guid.NewGuid():D}.recon-job-{reconUnlockedJobId:D}.tmp");
        var reconUnlockedStage = Path.Combine(store.StagingRoot, $"rook-recon-stage-{reconUnlockedJobId:D}");
        var reconLockedTmp = Path.Combine(dayDir, $"{Guid.NewGuid():D}.recon-job-{reconLockedJobId:D}.tmp");
        var reconLockedStage = Path.Combine(store.StagingRoot, $"rook-recon-stage-{reconLockedJobId:D}");

        foreach (var d in new[] { imgTmp, imgStage, reconUnlockedTmp, reconUnlockedStage, reconLockedTmp, reconLockedStage })
            Directory.CreateDirectory(d);

        // Recon sweep deletes ONLY unlocked .recon-job-* and rook-recon-stage-*
        store.ReconcileReconstructionArtifacts(
            jobId => jobId == reconLockedJobId ? null : new DummyLease());

        Assert.False(Directory.Exists(reconUnlockedTmp));
        Assert.False(Directory.Exists(reconUnlockedStage));
        Assert.True(Directory.Exists(reconLockedTmp));
        Assert.True(Directory.Exists(reconLockedStage));
        Assert.True(Directory.Exists(imgTmp));
        Assert.True(Directory.Exists(imgStage));

        // Image sweep deletes ONLY .job-* and rook-vision-stage-*, leaving locked recon dirs intact
        store.SweepAbandonedArtifacts(_ => new DummyLease(), _ => { });

        Assert.False(Directory.Exists(imgTmp));
        Assert.False(Directory.Exists(imgStage));
        Assert.True(Directory.Exists(reconLockedTmp));
        Assert.True(Directory.Exists(reconLockedStage));
    }

    private string NewTempRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), $"rook-artifact-recon-{Guid.NewGuid():N}");
        _roots.Add(root);
        return root;
    }

    private sealed class DummyLease : IDisposable
    {
        public void Dispose() { }
    }
}
