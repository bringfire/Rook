using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Rook.Gh2;
using Xunit;

namespace Rook.Gh2.Tests
{
    public sealed class Gh2CoreUnitTests : IDisposable
    {
        private readonly string _tempRoot;

        public Gh2CoreUnitTests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "RookGh2Tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot))
                {
                    Directory.Delete(_tempRoot, recursive: true);
                }
            }
            catch
            {
            }
        }

        [Fact]
        public void PolicyGuard_UnconfiguredTrustedRoots_PermitsNormalLocalPaths_ButProtectsInternalDir()
        {
            var dataDir = Path.Combine(_tempRoot, "data");
            Directory.CreateDirectory(dataDir);
            var guard = new Gh2PolicyGuard(dataDirOverride: dataDir);

            var snap = guard.LoadTrustedRoots();
            Assert.Equal("unconfigured", snap.Status);

            var userFile = Path.Combine(_tempRoot, "proj", "def.ghz");
            var check = guard.CheckPathAgainstPolicy(userFile, forWrite: true, snap);
            Assert.True(check.Allowed);
            Assert.Equal("trusted_file", check.CustodyMode);

            var internalWrite = guard.CheckPathAgainstPolicy(Path.Combine(dataDir, "trusted-roots.json"), forWrite: true, snap);
            Assert.False(internalWrite.Allowed);
            Assert.Equal("protected_internal_path_refused", internalWrite.ErrorCode);

            var registryWrite = guard.CheckPathAgainstPolicy(Path.Combine(_tempRoot, "projects-registry.json"), forWrite: true, snap);
            Assert.False(registryWrite.Allowed);
            Assert.Equal("protected_internal_path_refused", registryWrite.ErrorCode);
        }

        [Fact]
        public void PolicyGuard_ConfiguredEmptyAndMalformedTrustedRoots_EnforceFailClosed()
        {
            var dataDir = Path.Combine(_tempRoot, "data2");
            Directory.CreateDirectory(dataDir);
            var rootsFile = Path.Combine(dataDir, "trusted-roots.json");
            var guard = new Gh2PolicyGuard(dataDirOverride: dataDir);

            File.WriteAllText(rootsFile, "{not-valid-json");
            var malformed = guard.LoadTrustedRoots();
            Assert.Equal("malformed", malformed.Status);
            var badCheck = guard.CheckPathAgainstPolicy(Path.Combine(_tempRoot, "a.ghz"), forWrite: false, malformed);
            Assert.False(badCheck.Allowed);
            Assert.Equal("trusted_roots_malformed", badCheck.ErrorCode);

            File.WriteAllText(rootsFile, "{\"roots\": []}");
            var empty = guard.LoadTrustedRoots();
            Assert.Equal("configured", empty.Status);
            var emptyCheck = guard.CheckPathAgainstPolicy(Path.Combine(_tempRoot, "a.ghz"), forWrite: false, empty);
            Assert.False(emptyCheck.Allowed);
            Assert.Equal("trusted_roots_empty", emptyCheck.ErrorCode);

            var allowedDir = Path.Combine(_tempRoot, "allowed");
            Directory.CreateDirectory(allowedDir);
            File.WriteAllText(rootsFile, JsonSerializer.Serialize(new[] { allowedDir }));
            var configured = guard.LoadTrustedRoots();
            Assert.Equal("configured", configured.Status);

            var inside = guard.CheckPathAgainstPolicy(Path.Combine(allowedDir, "ok.ghz"), forWrite: false, configured);
            Assert.True(inside.Allowed);

            var outside = guard.CheckPathAgainstPolicy(Path.Combine(_tempRoot, "outside.ghz"), forWrite: false, configured);
            Assert.False(outside.Allowed);
            Assert.Equal("path_outside_trusted_roots", outside.ErrorCode);
        }

        [Theory]
        [InlineData("legacy.gh")]
        [InlineData("legacy.ghx")]
        public void PolicyGuard_InspectArchiveForOpen_RefusesLegacyGh1Extensions(string fileName)
        {
            var guard = new Gh2PolicyGuard(dataDirOverride: Path.Combine(_tempRoot, "data3"));
            var plugins = new Dictionary<Guid, LoadedPluginDescriptor>();

            var outcome = guard.InspectArchiveForOpen(Path.Combine(_tempRoot, fileName), plugins);
            Assert.False(outcome.Allowed);
            Assert.Equal("unsupported_format_use_gh1", outcome.ErrorCode);
        }

        [Fact]
        public void PolicyGuard_KnownPlaceholderTableContainsThicknessDisplayObsoleteGuid()
        {
            Assert.True(Gh2PolicyGuard.KnownPlaceholderIds.ContainsKey(new Guid("d8b2f818-5036-4f5f-9464-4821f6e3aa71")));
        }

        [Fact]
        public void OperationRegistry_EnforcesActiveCap4AndBoundedCompletedRing64()
        {
            var reg = new Gh2OperationRegistry();
            var reserved = new List<Gh2OperationRecord>();

            for (var i = 0; i < Gh2OperationRegistry.MaxActiveOperations; i++)
            {
                Assert.True(reg.TryReserve("edit", Guid.NewGuid(), out var rec));
                reserved.Add(rec!);
            }

            Assert.False(reg.TryReserve("edit", Guid.NewGuid(), out _));
            Assert.Equal(4, reg.ActiveCount);

            reg.MarkTimedOutCancelling(reserved[0].OperationId, editCommitted: true, "timeout");
            Assert.True(reserved[0].Cts.IsCancellationRequested);
            Assert.Equal("timed_out_cancelling", reg.TryGet(reserved[0].OperationId)?.State);

            reg.Complete(reserved[0].OperationId, "completed", true, "cancelled");
            Assert.Equal(3, reg.ActiveCount);
            Assert.True(reg.TryReserve("undo", Guid.NewGuid(), out var nextRec));
            reg.Complete(nextRec!.OperationId, "completed", true, "settled");

            // Complete remaining + fill past 64 to verify ring eviction
            foreach (var r in reserved.Skip(1))
            {
                reg.Complete(r.OperationId, "completed", true, "settled");
            }

            var createdIds = new List<string>();
            for (var i = 0; i < Gh2OperationRegistry.MaxCompletedReceipts + 10; i++)
            {
                Assert.True(reg.TryReserve("edit", Guid.NewGuid(), out var r));
                createdIds.Add(r!.OperationId);
                reg.Complete(r.OperationId, "completed", true, "settled");
            }

            Assert.Null(reg.TryGet(createdIds[0]));
            Assert.NotNull(reg.TryGet(createdIds[^1]));
        }

        [Fact]
        public void Responses_And_Cursor_EnforceUtf8ByteBudgetAndStaleChecks()
        {
            var items = Enumerable.Range(0, 40)
                .Select(i => new { idx = i, text = new string('x', 400) })
                .ToList();

            var res = Gh2Responses.BuildPagedEnvelope(
                maxBytes: 4096,
                items: items,
                startOffset: 0,
                hostGenerationId: "gen-1",
                cursorKind: "library",
                versionKey: "v1",
                filterHash: "f1",
                (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["unlistedCount"] = remaining,
                    ["returnedCount"] = count,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["items"] = page,
                });

            Assert.Equal(200, res.StatusCode);
            Assert.True(Encoding.UTF8.GetByteCount(res.ResponseJson) <= 4096);

            using var parsed = JsonDocument.Parse(res.ResponseJson);
            var nextCursor = parsed.RootElement.GetProperty("data").GetProperty("nextCursor").GetString();
            Assert.False(string.IsNullOrEmpty(nextCursor));

            Assert.True(Gh2Cursor.TryDecodeAndValidate(nextCursor, "gen-1", "library", "v1", "f1", out var tok, out _));
            Assert.True(tok!.Offset > 0);
            Assert.False(Gh2Cursor.TryDecodeAndValidate(nextCursor, "gen-2", "library", "v1", "f1", out _, out _));
            Assert.False(Gh2Cursor.TryDecodeAndValidate(nextCursor, "gen-1", "library", "v2", "f1", out _, out _));
            Assert.False(Gh2Cursor.TryDecodeAndValidate(nextCursor, "gen-1", "library", "v1", "f2", out _, out _));

            // Single oversized item -> 413 response_item_exceeds_byte_budget
            var huge = new[] { new { text = new string('z', 10000) } };
            var overflow = Gh2Responses.BuildPagedEnvelope(
                maxBytes: 4096,
                items: huge,
                startOffset: 0,
                hostGenerationId: "gen-1",
                cursorKind: "library",
                versionKey: "v1",
                filterHash: "f1",
                (page, remaining, count, cur, utf8Bytes) => new Dictionary<string, object?> { ["items"] = page });
            Assert.Equal(413, overflow.StatusCode);
            Assert.Contains("response_item_exceeds_byte_budget", overflow.ResponseJson);
        }

        [Fact]
        public void ScriptValidator_EnforcesIdentifiersKeywordsConsoleDuplicatesAndItemAccess()
        {
            var ok = Gh2ScriptValidator.ValidatePinsAndBody(
                "AddTwo",
                "Sum = A + B;",
                new[] { new ScriptPinSpec("A"), new ScriptPinSpec("B") },
                new[] { new ScriptPinSpec("Sum") });
            Assert.True(ok.Valid);

            Assert.Equal("reserved_pin_identifier",
                Gh2ScriptValidator.ValidatePinsAndBody("T", "a=1;", new[] { new ScriptPinSpec("Console") }, Array.Empty<ScriptPinSpec>()).ErrorCode);
            Assert.Equal("reserved_pin_identifier",
                Gh2ScriptValidator.ValidatePinsAndBody("T", "a=1;", new[] { new ScriptPinSpec("out") }, Array.Empty<ScriptPinSpec>()).ErrorCode);
            Assert.Equal("invalid_pin_identifier",
                Gh2ScriptValidator.ValidatePinsAndBody("T", "a=1;", new[] { new ScriptPinSpec("1bad") }, Array.Empty<ScriptPinSpec>()).ErrorCode);
            Assert.Equal("duplicate_pin_identifier",
                Gh2ScriptValidator.ValidatePinsAndBody("T", "a=1;", new[] { new ScriptPinSpec("x") }, new[] { new ScriptPinSpec("x") }).ErrorCode);
            Assert.Equal("unsupported_pin_access",
                Gh2ScriptValidator.ValidatePinsAndBody("T", "a=1;", new[] { new ScriptPinSpec("x", "list") }, Array.Empty<ScriptPinSpec>()).ErrorCode);
        }

        [Fact]
        public void PolicyGuard_IsInnerDocumentPath_TreatsReaderEmptyRootDocAsOuter()
        {
            Assert.False(Gh2PolicyGuard.IsInnerDocumentPath(""));
            Assert.False(Gh2PolicyGuard.IsInnerDocumentPath("/"));
            Assert.False(Gh2PolicyGuard.IsInnerDocumentPath(null));
            Assert.True(Gh2PolicyGuard.IsInnerDocumentPath("0"));
            Assert.True(Gh2PolicyGuard.IsInnerDocumentPath("cluster/0"));
        }
    }
}
