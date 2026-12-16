using System;
using System.IO;
using Rook.Gh2.GraphRoots;
using Xunit;

namespace Rook.Gh2.Tests;

public sealed class Gh2ExecutionReceiptStoreTests
{
    [Fact]
    public void TryReserveWithExecutionId_BlocksDuplicateInFlightButAllowsDistinct()
    {
        var reg = new Gh2OperationRegistry();
        var docId = Guid.NewGuid();
        var exec1 = Guid.NewGuid().ToString("D");
        var exec2 = Guid.NewGuid().ToString("D");

        Assert.True(reg.TryReserveWithExecutionId("bake", docId, exec1, out var rec1, out var inflight1));
        Assert.NotNull(rec1);
        Assert.Null(inflight1);

        // Concurrent duplicate with same execution_id is rejected cleanly with existing in-flight descriptor
        Assert.False(reg.TryReserveWithExecutionId("bake", docId, exec1, out var dupRec, out var existingInFlight));
        Assert.Null(dupRec);
        Assert.NotNull(existingInFlight);
        Assert.Equal(rec1!.OperationId, existingInFlight!.OperationId);
        Assert.Equal(exec1, existingInFlight.ExecutionId);

        // Distinct execution_id succeeds
        Assert.True(reg.TryReserveWithExecutionId("bake", docId, exec2, out var rec2, out var inflight2));
        Assert.NotNull(rec2);
        Assert.Null(inflight2);

        reg.Complete(rec1.OperationId, "completed", true, executionId: exec1, receiptComplete: false);
        var doneSummary = reg.TryGet(rec1.OperationId);
        Assert.NotNull(doneSummary);
        Assert.Equal(exec1, doneSummary!.ExecutionId);
        Assert.False(doneSummary.ReceiptComplete);
    }

    [Fact]
    public void ExecutionReceiptStore_PersistsPendingAndSurvivesAckAndSimulatedRestart()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rook-gh2-receipt-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var execId = Guid.NewGuid().ToString("D");
            var artifactId = ProvenanceStamp.ComputeArtifactId(Guid.Parse(execId), Guid.NewGuid()).ToString("D");
            var receipt = new ExecutionReceipt
            {
                ExecutionId = execId,
                OperationId = "op-test-1",
                Gh2DocIdentity = Guid.NewGuid().ToString("D"),
                VersionId = Guid.NewGuid().ToString("D"),
                VersionBasis = "canonical_live_graph",
                ExtractionSource = "live_rhino9",
                Epoch = 3,
                SolveGeneration = 5,
                SolveState = "settled",
                RhinoDocSerial = 9,
                RhinoUndoSerial = 42,
                BakeKey = "k1",
                UpdateMode = "replace",
                StampProvenance = true,
                Changed = true,
                BakedCount = 1,
                InputsDigestSha256 = new string('a', 64),
                CreatedUtc = "2026-12-09T00:00:00Z",
                BakedArtifacts =
                [
                    new BakedArtifactEntry
                    {
                        ArtifactId = artifactId,
                        RhinoObjectGuid = Guid.NewGuid().ToString("D"),
                        SourceObjectId = Guid.NewGuid().ToString("D"),
                        SourceParamId = Guid.NewGuid().ToString("D"),
                        BakeKey = "k1",
                        StampedUserString = true,
                    }
                ],
            };

            var store1 = new Gh2ExecutionReceiptStore(tempDir);
            var pendingPath = store1.RecordCompleted(receipt);
            Assert.True(File.Exists(pendingPath));
            Assert.True(File.Exists(store1.CommittedLedgerPath));

            // Lookup while pending file exists returns full receipt
            Assert.True(store1.TryLookupCompleted(execId, out var foundFull1, out var foundSummary1));
            Assert.NotNull(foundFull1);
            Assert.NotNull(foundSummary1);
            Assert.Single(foundFull1!.BakedArtifacts);

            // Simulate Rhino restart after ACK: pending file deleted & fresh Gh2ExecutionReceiptStore created
            Assert.True(store1.Acknowledge(execId));
            Assert.False(File.Exists(pendingPath));

            var storeAfterRestart = new Gh2ExecutionReceiptStore(tempDir);
            Assert.True(storeAfterRestart.TryLookupCompleted(execId, out var foundAfterRestart, out var summaryAfterRestart));
            Assert.Null(foundAfterRestart);
            Assert.NotNull(summaryAfterRestart);
            Assert.Equal(execId, summaryAfterRestart!.ExecutionId);
            Assert.Equal(1, summaryAfterRestart.BakedCount);

            // Overflow helper writes atomic pending file on demand
            var overflowPath = storeAfterRestart.EnsurePendingFileForOverflow(receipt);
            Assert.True(File.Exists(overflowPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void FilesHaveNoUtf8Bom_And_AcknowledgeRefusesDeleteWhenPendingCorruptWithoutLedger()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rook_gh2_receipt_bom_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Gh2ExecutionReceiptStore(tempDir);
            var execId = Guid.NewGuid().ToString();
            var receipt = new ExecutionReceipt
            {
                ExecutionId = execId,
                OperationId = "op-bom",
                Gh2DocIdentity = Guid.NewGuid().ToString(),
                VersionId = Guid.NewGuid().ToString(),
                BakeKey = "k1",
                UpdateMode = "append",
                Changed = true,
                BakedCount = 1,
                CreatedUtc = "2026-12-09T00:00:00Z",
                BakedArtifacts =
                [
                    new BakedArtifactEntry
                    {
                        ArtifactId = Guid.NewGuid().ToString(),
                        RhinoObjectGuid = Guid.NewGuid().ToString(),
                        SourceObjectId = "node-1",
                        SourceParamId = "param-1",
                    },
                ],
            };

            store.RecordCompleted(receipt);

            var pendingPath = store.GetPendingReceiptPathIfExists(execId)!;
            var ledgerPath = Path.Combine(tempDir, "committed-executions.jsonl");
            byte[] pendingBytes = File.ReadAllBytes(pendingPath);
            byte[] ledgerBytes = File.ReadAllBytes(ledgerPath);
            Assert.True(pendingBytes.Length > 3);
            Assert.NotEqual((byte)0xEF, pendingBytes[0]);
            Assert.True(ledgerBytes.Length > 3);
            Assert.NotEqual((byte)0xEF, ledgerBytes[0]);
            Assert.True(store.Acknowledge(execId));
            Assert.False(File.Exists(pendingPath));

            // Corrupt pending file with NO committed ledger entry must NOT be silently deleted by Acknowledge.
            var orphanExecId = Guid.NewGuid().ToString();
            var orphanPath = Path.Combine(tempDir, "pending-receipts", $"{orphanExecId}.json");
            Directory.CreateDirectory(Path.GetDirectoryName(orphanPath)!);
            File.WriteAllText(orphanPath, "{ not-valid-json", System.Text.Encoding.UTF8);

            Assert.False(store.Acknowledge(orphanExecId));
            Assert.True(File.Exists(orphanPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task CacheReceiptInMemoryOnly_DoesNotWriteDisk_And_MutexTimeoutThrowsTimeoutException()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rook_gh2_receipt_mem_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new Gh2ExecutionReceiptStore(tempDir, mutexTimeoutMs: 50);
            var memExecId = Guid.NewGuid().ToString();
            var memReceipt = new ExecutionReceipt
            {
                ExecutionId = memExecId,
                OperationId = "op-mem",
                Gh2DocIdentity = Guid.NewGuid().ToString(),
                VersionId = Guid.NewGuid().ToString(),
                Changed = true,
                BakedCount = 1,
                CreatedUtc = "2026-12-09T00:00:01Z",
            };

            store.CacheReceiptInMemoryOnly(memReceipt);
            Assert.True(store.TryLookupCompleted(memExecId, out var cached, out var cachedSummary));
            Assert.NotNull(cached);
            Assert.NotNull(cachedSummary);
            Assert.False(File.Exists(Path.Combine(tempDir, "pending-receipts", $"{memExecId}.json")));
            Assert.False(File.Exists(Path.Combine(tempDir, "committed-executions.jsonl")));

            // Hold the named cross-process mutex on another thread to force deterministic TimeoutException.
            var ledgerPath = Path.Combine(tempDir, "committed-executions.jsonl");
            var mutexName = @"Local\RookGh2CommittedExec_" + Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(ledgerPath.ToUpperInvariant())))[..16];

            using var acquired = new System.Threading.ManualResetEventSlim(false);
            using var release = new System.Threading.ManualResetEventSlim(false);
            var holder = System.Threading.Tasks.Task.Run(() =>
            {
                using var m = new System.Threading.Mutex(false, mutexName);
                Assert.True(m.WaitOne(5000));
                try
                {
                    acquired.Set();
                    release.Wait(10_000);
                }
                finally
                {
                    m.ReleaseMutex();
                }
            });

            try
            {
                Assert.True(acquired.Wait(5000));
                var contentionReceipt = new ExecutionReceipt
                {
                    ExecutionId = Guid.NewGuid().ToString(),
                    OperationId = "op-timeout",
                    Gh2DocIdentity = Guid.NewGuid().ToString(),
                    VersionId = Guid.NewGuid().ToString(),
                    Changed = true,
                    BakedCount = 1,
                    CreatedUtc = "2026-12-09T00:00:02Z",
                };
                Assert.Throws<TimeoutException>(() => store.RecordCompleted(contentionReceipt));
            }
            finally
            {
                release.Set();
                await holder;
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TryClaimExecution_CrossStoreCollisionAndRelease_And_TornJsonlTailRepairs()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rook_gh2_claim_" + Guid.NewGuid().ToString("N"));
        try
        {
            var storeA = new Gh2ExecutionReceiptStore(tempDir);
            var storeB = new Gh2ExecutionReceiptStore(tempDir);
            var execId = Guid.NewGuid().ToString("D");

            // CacheReceiptInMemoryOnly without disk persistence must NOT satisfy Acknowledge.
            var memOnlyId = Guid.NewGuid().ToString("D");
            storeA.CacheReceiptInMemoryOnly(new ExecutionReceipt { ExecutionId = memOnlyId, OperationId = "op-mem-ack" });
            Assert.False(storeA.Acknowledge(memOnlyId));

            // Dual independent stores sharing one directory enforce exclusive .intent claim.
            Assert.Equal(ExecutionClaimStatus.Claimed, storeA.TryClaimExecution(execId, "op-a", out _, out _));
            Assert.Equal(ExecutionClaimStatus.AlreadyClaimed, storeB.TryClaimExecution(execId, "op-b", out _, out _));
            Assert.True(File.Exists(Path.Combine(tempDir, "pending-receipts", $"{execId}.intent")));

            storeA.ReleaseExecutionIntent(execId);
            Assert.False(File.Exists(Path.Combine(tempDir, "pending-receipts", $"{execId}.intent")));
            Assert.Equal(ExecutionClaimStatus.Claimed, storeB.TryClaimExecution(execId, "op-b2", out _, out _));

            // Write torn JSONL tail (no trailing newline) before RecordCompleted.
            Directory.CreateDirectory(tempDir);
            var ledgerPath = Path.Combine(tempDir, "committed-executions.jsonl");
            File.WriteAllText(ledgerPath, "{\"executionId\":\"torn-incomplete", new System.Text.UTF8Encoding(false));

            var receipt = new ExecutionReceipt
            {
                ExecutionId = execId,
                OperationId = "op-b2",
                HostGenerationId = "hg-r2",
                Gh2DocIdentity = Guid.NewGuid().ToString("D"),
                VersionId = Guid.NewGuid().ToString("D"),
                Changed = true,
                BakedCount = 1,
                CreatedUtc = "2026-12-09T00:05:00Z",
            };
            storeB.RecordCompleted(receipt);
            Assert.False(File.Exists(Path.Combine(tempDir, "pending-receipts", $"{execId}.intent")));
            Assert.True(storeA.Acknowledge(execId));

            // Fresh store after restart sees committed summary cleanly despite prior torn tail,
            // and TryClaimExecution transitions to AlreadyCompleted.
            var restarted = new Gh2ExecutionReceiptStore(tempDir);
            Assert.True(restarted.TryLookupCompleted(execId, out var restartedFull, out var restartedSummary));
            Assert.Null(restartedFull);
            Assert.NotNull(restartedSummary);
            Assert.Equal(execId, restartedSummary!.ExecutionId);
            Assert.Equal(ExecutionClaimStatus.AlreadyCompleted, restarted.TryClaimExecution(execId, "op-retry", out _, out _));

            // Fail-closed ledger read: locking committed-executions.jsonl exclusively must cause TryClaimExecution to throw IOException,
            // never granting a duplicate Claimed status; once unlocked, it returns AlreadyCompleted.
            var lockedRestartStore = new Gh2ExecutionReceiptStore(tempDir);
            using (var exclLock = new FileStream(ledgerPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => lockedRestartStore.TryClaimExecution(execId, "op-locked", out _, out _));
            }
            Assert.Equal(ExecutionClaimStatus.AlreadyCompleted, lockedRestartStore.TryClaimExecution(execId, "op-unlocked", out _, out _));
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void PureNoOpReceipt_PreservesUnchangedCountAndPreservedIds_AndLegacyJsonlReplayDefaults()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "rook_gh2_noop_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var legacyExecId = Guid.NewGuid().ToString("D");
            var ledgerPath = Path.Combine(tempDir, "committed-executions.jsonl");
            var legacyLine = $$"""
                {"executionId":"{{legacyExecId}}","operationId":"op-old","gh2DocIdentity":"{{Guid.NewGuid():D}}","versionId":"{{Guid.NewGuid():D}}","versionBasis":"canonical_live_graph","epoch":1,"solveGeneration":1,"rhinoDocSerial":1,"rhinoUndoSerial":2,"bakeKey":"k1","updateMode":"replace","bakedCount":2,"replacedCount":0,"removedCount":0,"skippedCount":0,"inputsDigestSha256":"abc","createdUtc":"2026-12-09T00:00:00Z"}
                """ + "\n";
            File.WriteAllText(ledgerPath, legacyLine, new System.Text.UTF8Encoding(false));

            var execId = Guid.NewGuid().ToString("D");
            var paramId = Guid.NewGuid().ToString("D");
            var aid1 = Guid.NewGuid().ToString("D");
            var rg1 = Guid.NewGuid().ToString("D");

            var receipt = new ExecutionReceipt
            {
                ExecutionId = execId,
                OperationId = "op-noop",
                Gh2DocIdentity = Guid.NewGuid().ToString("D"),
                VersionId = Guid.NewGuid().ToString("D"),
                Changed = false,
                BakedCount = 0,
                ReplacedCount = 0,
                UnchangedCount = 2,
                RemovedCount = 0,
                SkippedCount = 0,
                TargetParamIds = [paramId],
                PreservedArtifactIds = [aid1],
                PreservedRhinoGuids = [rg1],
                CreatedUtc = "2026-12-10T00:00:00Z",
            };

            var store = new Gh2ExecutionReceiptStore(tempDir);
            var pendingPath = store.RecordCompleted(receipt);
            Assert.True(File.Exists(pendingPath));

            Assert.True(store.TryLookupCompleted(legacyExecId, out _, out var legacySummary));
            Assert.NotNull(legacySummary);
            Assert.Equal(0, legacySummary!.UnchangedCount);

            Assert.True(store.TryLookupCompleted(execId, out var fullNoop, out var summaryNoop));
            Assert.NotNull(fullNoop);
            Assert.False(fullNoop!.Changed);
            Assert.Equal(2, fullNoop.UnchangedCount);
            Assert.Equal([paramId], fullNoop.TargetParamIds);
            Assert.Equal([aid1], fullNoop.PreservedArtifactIds);
            Assert.Equal([rg1], fullNoop.PreservedRhinoGuids);
            Assert.Equal(2, summaryNoop!.UnchangedCount);

            Assert.True(store.Acknowledge(execId));
            var restarted = new Gh2ExecutionReceiptStore(tempDir);
            Assert.True(restarted.TryLookupCompleted(execId, out var restartedFull, out var restartedSummary));
            Assert.Null(restartedFull);
            Assert.Equal(2, restartedSummary!.UnchangedCount);
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }
}
