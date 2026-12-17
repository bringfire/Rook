using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Rook.Gh2;
using Rook.Gh2.Support;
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
            Assert.True(
                Gh2ScriptValidator.ValidatePinsAndBody("T", "a=1;", new[] { new ScriptPinSpec("x", "list"), new ScriptPinSpec("y", "tree") }, Array.Empty<ScriptPinSpec>()).Valid);
            Assert.Equal("unsupported_pin_access",
                Gh2ScriptValidator.ValidatePinsAndBody("T", "a=1;", new[] { new ScriptPinSpec("x", "bogus") }, Array.Empty<ScriptPinSpec>()).ErrorCode);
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

        [Fact]
        public void PolicyGuard_FailsClosedOnDirectoryAtTrustedRootsAndCanonicalTraversal()
        {
            var dataDir = Path.Combine(_tempRoot, "data4");
            Directory.CreateDirectory(dataDir);
            var rootsDirAsFile = Path.Combine(dataDir, "trusted-roots.json");
            Directory.CreateDirectory(rootsDirAsFile);

            var guard = new Gh2PolicyGuard(dataDirOverride: dataDir);
            var snap = guard.LoadTrustedRoots();
            Assert.Equal("malformed", snap.Status);

            var traversed = Path.Combine(dataDir, "sub", "..", "user_out.ghz");
            Assert.True(guard.IsProtectedInternalWritePath(traversed, out _));
            Assert.True(Gh2PolicyGuard.KnownPlaceholderIds.ContainsKey(new Guid("00000000-3e24-44e9-82de-919a63af803b")));
        }

        [Fact]
        public void PolicyGuard_CheckManifests_ChecksDualManifestsAndFullSemver()
        {
            var p1 = Guid.NewGuid();
            var p2 = Guid.NewGuid();
            var loaded = new Dictionary<Guid, LoadedPluginDescriptor>
            {
                [p1] = new LoadedPluginDescriptor(p1, "PlugOne", "1.4.9.0", false),
                [p2] = new LoadedPluginDescriptor(p2, "PlugTwo", "2.0.0.0", false),
            };

            // Same-major older minor/patch version refused in requirements
            using (var doc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                manifests = new
                {
                    requirements = new[] { new { id = p1.ToString("D"), name = "PlugOne", version = "1.5.0" } },
                    plugins_txt = new[] { new { id = p2.ToString("D"), name = "PlugTwo", version = "2.0.0" } },
                },
            })))
            {
                var err = Gh2PolicyGuard.CheckManifests(doc.RootElement, loaded);
                Assert.NotNull(err);
                Assert.Equal("incompatible_plugin_version", err.Value.Code);
            }

            // Requirements passes, plugins_txt missing plugin STILL caught
            var p3 = Guid.NewGuid();
            using (var doc2 = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                manifests = new
                {
                    requirements = new[] { new { id = p1.ToString("D"), name = "PlugOne", version = "1.4.0" } },
                    plugins_txt = new[] { new { id = p3.ToString("D"), name = "MissingLegacy", version = "1.0.0" } },
                },
            })))
            {
                var err2 = Gh2PolicyGuard.CheckManifests(doc2.RootElement, loaded);
                Assert.NotNull(err2);
                Assert.Equal("missing_required_plugin", err2.Value.Code);
            }
        }

        [Fact]
        public void ResponseWriter_EmptyItemsChecksBudgetAndBridgeRejectsDeepJson()
        {
            var hugeMeta = new string('x', 5000);
            var envErr = Gh2Responses.BuildPagedEnvelope(
                maxBytes: 4096,
                items: Array.Empty<object>(),
                startOffset: 0,
                hostGenerationId: "gen-1",
                cursorKind: "snapshot",
                versionKey: "v1",
                filterHash: "f1",
                (page, remaining, count, cur, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["huge"] = hugeMeta,
                    ["items"] = page,
                });
            Assert.Equal(413, envErr.StatusCode);
            Assert.Contains("response_item_exceeds_byte_budget", envErr.ResponseJson);

            var sb = new StringBuilder();
            for (var i = 0; i < 36; i++) sb.Append("{\"n\":");
            sb.Append("1");
            for (var i = 0; i < 36; i++) sb.Append('}');

            var resp = Gh2BridgeEntry.Dispatch(sb.ToString(), 65536, out var statusCode);
            Assert.Equal(400, statusCode);
            Assert.Contains("json_depth_exceeded", resp);
        }

        [Fact]
        public void PolicyGuard_CheckManifests_MatchesGh2CoreAndNonCoreRules()
        {
            var mcNeelId = Guid.NewGuid();
            var thirdPartyId = Guid.NewGuid();
            var missingObjId = Guid.NewGuid();
            var knownObjId = Guid.NewGuid();
            var loaded = new Dictionary<Guid, LoadedPluginDescriptor>
            {
                [mcNeelId] = new LoadedPluginDescriptor(mcNeelId, "Display", "9.1.26315.13001", true),
                [thirdPartyId] = new LoadedPluginDescriptor(thirdPartyId, "ThirdParty", "1.9.0.0", false),
            };
            bool IsKnownCatalogObj(Guid g) => g == knownObjId;

            // Core / McNeel loaded plugin always satisfies PluginRequirement.IsSatisfied
            using (var coreDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                manifests = new
                {
                    requirements = new[] { new { id = mcNeelId.ToString("D"), name = "Display", version = "9.99.9999.9999", core = true } },
                },
            })))
            {
                Assert.Null(Gh2PolicyGuard.CheckManifests(coreDoc.RootElement, loaded, IsKnownCatalogObj));
            }

            // Loaded non-core plugin that supplies ALL required object types is ADMITTED even if saved version is higher
            using (var tpOkDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                manifests = new
                {
                    requirements = new[]
                    {
                        new
                        {
                            id = thirdPartyId.ToString("D"),
                            name = "ThirdParty",
                            version = "2",
                            core = false,
                            objects = new[] { knownObjId.ToString("D") },
                        },
                    },
                },
            })))
            {
                Assert.Null(Gh2PolicyGuard.CheckManifests(tpOkDoc.RootElement, loaded, IsKnownCatalogObj));
            }

            // Non-core plugin with older version satisfied still refuses unresolved object GUID
            using (var badObjDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                manifests = new
                {
                    requirements = new[]
                    {
                        new
                        {
                            id = thirdPartyId.ToString("D"),
                            name = "ThirdParty",
                            version = "1",
                            core = false,
                            objects = new[] { missingObjId.ToString("D") },
                        },
                    },
                },
            })))
            {
                var errObj = Gh2PolicyGuard.CheckManifests(badObjDoc.RootElement, loaded, IsKnownCatalogObj);
                Assert.NotNull(errObj);
                Assert.Equal("incompatible_plugin_version", errObj.Value.Code);
            }

            // Empty objects[] list on a loaded non-core plugin MUST be admitted per PluginRequirement.IsSatisfied
            using (var emptyObjsDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                manifests = new
                {
                    requirements = new[]
                    {
                        new
                        {
                            id = thirdPartyId.ToString("D"),
                            name = "ThirdParty",
                            version = "9.9.9.9",
                            core = false,
                            objects = Array.Empty<string>(),
                        },
                    },
                },
            })))
            {
                Assert.Null(Gh2PolicyGuard.CheckManifests(emptyObjsDoc.RootElement, loaded, IsKnownCatalogObj));
            }

            // Legacy Plugins.txt entry without objects[] is admitted when type resolution is active (0 unresolved types),
            // and falls back to numeric version check only when no type resolver is supplied.
            using (var legacyVerDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                manifests = new
                {
                    plugins_txt = new[] { new { id = thirdPartyId.ToString("D"), name = "ThirdParty", version = "2", core = false } },
                },
            })))
            {
                Assert.Null(Gh2PolicyGuard.CheckManifests(legacyVerDoc.RootElement, loaded, IsKnownCatalogObj));
                var errVer = Gh2PolicyGuard.CheckManifests(legacyVerDoc.RootElement, loaded, isKnownCatalogId: null);
                Assert.NotNull(errVer);
                Assert.Equal("incompatible_plugin_version", errVer.Value.Code);
            }
        }

        [Fact]
        public void PolicyGuard_BlocksJunctionAndNonAbsolutePaths_AndBuildsBuildKeyedAndRemainingLimits()
        {
            var dataDir = Path.Combine(_tempRoot, "data_h5");
            var nestedDir = Path.Combine(dataDir, "nested");
            Directory.CreateDirectory(nestedDir);
            File.WriteAllText(Path.Combine(nestedDir, "existing.txt"), "ok");

            var junctionPath = Path.Combine(_tempRoot, "junc_to_data");
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{dataDir}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            Assert.NotNull(proc);
            proc!.WaitForExit(10_000);
            Assert.Equal(0, proc.ExitCode);

            try
            {
                var guard = new Gh2PolicyGuard(dataDirOverride: dataDir);
                Assert.True(guard.IsProtectedInternalWritePath(Path.Combine(junctionPath, "nested", "existing.txt"), out _));
                Assert.True(guard.IsProtectedInternalWritePath(Path.Combine(junctionPath, "nested", "new_target.ghz"), out _));

                // Unresolvable drive / non-canonical relative path also fails closed
                Assert.True(guard.IsProtectedInternalWritePath("C:relative_target.ghz", out _));

                // M1: BuildRemainingLimits caps archive, entry/total uncompressed, expanded bytes, expanded objects, and total work
                var budget = new AdmissionBudget(maxFiles: 64, maxBytes: 1000, maxWork: 500);
                Assert.True(budget.TryAdmit("a.ghz", 600, 350).Admitted);
                var rem = guard.BuildRemainingLimits(budget);
                Assert.Equal(400, rem.ArchiveBytes);
                Assert.Equal(400, rem.EntryUncompressedBytes);
                Assert.Equal(400, rem.TotalUncompressedBytes);
                Assert.Equal(400, rem.ExpandedBytes);
                Assert.Equal(150, rem.TotalWork);
                Assert.Equal(150, rem.ExpandedObjects);

                // H8: Placeholder set is keyed by exact GH2 build version (not truncated major.minor)
                Assert.True(Gh2PolicyGuard.GetKnownPlaceholderIds("9.1.26315.13001").ContainsKey(new Guid("00000000-3e24-44e9-82de-919a63af803b")));
                Assert.Empty(Gh2PolicyGuard.GetKnownPlaceholderIds("9.1.26316.13001"));
                Assert.Empty(Gh2PolicyGuard.GetKnownPlaceholderIds("9.1"));
                Assert.Empty(Gh2PolicyGuard.GetKnownPlaceholderIds("10.0.0.0"));
            }
            finally
            {
                if (Directory.Exists(junctionPath))
                {
                    Directory.Delete(junctionPath, recursive: false);
                }
            }
        }

        [Fact]
        public void RuntimeService_GlobalMutationScopeGate_RestoresOnBookkeepingException_IncludingNested_AndIsIdempotentPerLease()
        {
            var gate = new GlobalMutationScopeGate();
            var enableSolutions = true;

            // Outermost scope suspends solutions (true -> false)
            var outerLease = gate.Enter(
                bookkeep: () => { },
                readEnable: () => enableSolutions,
                setEnable: v => enableSolutions = v);
            Assert.Equal(1, gate.Depth);
            Assert.False(enableSolutions);

            // Inner nested scope enters -> depth 2
            var innerLease = gate.Enter(
                bookkeep: () => { },
                readEnable: () => enableSolutions,
                setEnable: v => enableSolutions = v);
            Assert.Equal(2, gate.Depth);

            // Inner scope exit throws during EnsureTrackedOnUiThread-style bookkeeping -> depth MUST still decrement to 1!
            Assert.Throws<InvalidOperationException>(() =>
                gate.Exit(
                    innerLease,
                    bookkeep: () => throw new InvalidOperationException("inner bookkeeping failure"),
                    setEnable: v => enableSolutions = v));
            Assert.Equal(1, gate.Depth);
            Assert.False(enableSolutions);

            // Production finally retry on the SAME innerLease must be an idempotent no-op (never double-decrement!)
            gate.Exit(innerLease, bookkeep: () => { }, setEnable: v => enableSolutions = v);
            Assert.Equal(1, gate.Depth);
            Assert.False(enableSolutions);

            // Outermost scope exit throws during EnsureTrackedOnUiThread-style bookkeeping -> depth reaches 0 and EnableSolutions is restored!
            Assert.Throws<InvalidOperationException>(() =>
                gate.Exit(
                    outerLease,
                    bookkeep: () => throw new InvalidOperationException("outer bookkeeping failure"),
                    setEnable: v => enableSolutions = v));
            Assert.Equal(0, gate.Depth);
            Assert.False(gate.HasSavedState);
            Assert.True(enableSolutions);

            // Outermost finally retry is also a safe no-op
            gate.Exit(outerLease, bookkeep: () => { }, setEnable: v => enableSolutions = v);
            Assert.Equal(0, gate.Depth);
            Assert.True(enableSolutions);

            // Subsequent mutation re-enters cleanly as a fresh outermost scope
            var nextLease = gate.Enter(
                bookkeep: () => { },
                readEnable: () => enableSolutions,
                setEnable: v => enableSolutions = v);
            Assert.Equal(1, gate.Depth);
            Assert.False(enableSolutions);
            gate.Exit(nextLease, bookkeep: () => { }, setEnable: v => enableSolutions = v);
            Assert.Equal(0, gate.Depth);
            Assert.True(enableSolutions);
        }

        [Fact]
        public void CanvasOrderPlanner_MultiListenAscendingRepair_PreservesExactSequenceAcrossBothSdkAppendOrders()
        {
            var a = Guid.Parse("11111111-1111-1111-1111-111111111111");
            var l1 = Guid.Parse("22222222-2222-2222-2222-222222222222");
            var l2 = Guid.Parse("33333333-3333-3333-3333-333333333333");
            var b = Guid.Parse("44444444-4444-4444-4444-444444444444");
            var t = Guid.Parse("55555555-5555-5555-5555-555555555555");

            // Simulate dictionary populated in reverse order (L2 first, then L1) matching [A, L1, L2, T]
            var reverseTargets = new Dictionary<Guid, int>
            {
                [l2] = 2,
                [l1] = 1,
            };

            var repaired1 = Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { a, t, l2, l1 }, reverseTargets);
            Assert.Equal(new[] { a, l1, l2, t }, repaired1);

            var repaired2 = Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { a, t, l1, l2 }, reverseTargets);
            Assert.Equal(new[] { a, l1, l2, t }, repaired2);

            // Non-adjacent boundaries [L1, A, B, L2]
            var nonAdjTargets = new Dictionary<Guid, int>
            {
                [l2] = 3,
                [l1] = 0,
            };
            var repaired3 = Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { a, b, l2, l1 }, nonAdjTargets);
            Assert.Equal(new[] { l1, a, b, l2 }, repaired3);

            // Mixed batch Release Blocker #3: pre-batch [A, Listen, T], batch removes A and configures Listen -> [Listen, T].
            // After Undo restores A and appends Listen -> [T, A, Listen]; ComputeTargetsFromReferenceOrder(PreOrder) restores [A, Listen, T]!
            var preBatchOrder = new[] { a, l1, t };
            var postUndoSdkOrder = new[] { t, a, l1 };
            var targets = Gh2CanvasOrderPlanner.ComputeTargetsFromReferenceOrder(
                postUndoSdkOrder,
                preBatchOrder,
                new HashSet<Guid> { l1 },
                fullOrderWhenReferencePresent: true);
            var mixedRepaired = Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(postUndoSdkOrder, targets);
            Assert.Equal(preBatchOrder, mixedRepaired);
        }

        [Fact]
        public void IndeterminateChangeAndOperationRegistry_SerializesNullChangedAndCustomState()
        {
            var res = Gh2Responses.ErrorIndeterminateChange(
                504,
                "ui_dispatch_in_progress",
                "Still running on UI thread.",
                "Poll gh2_status.",
                operationId: "op-h1");
            Assert.Equal(504, res.StatusCode);
            using var doc = JsonDocument.Parse(res.ResponseJson);
            var data = doc.RootElement.GetProperty("data");
            Assert.True(data.TryGetProperty("changed", out var changedEl));
            Assert.Equal(JsonValueKind.Null, changedEl.ValueKind);

            var reg = new Gh2OperationRegistry();
            Assert.True(reg.TryReserve("edit", Guid.NewGuid(), out var op));
            Assert.NotNull(op);
            reg.MarkTimedOutCancelling(op!.OperationId, false, "running on UI thread", state: "timed_out_running");
            var snap = reg.TryGet(op.OperationId);
            Assert.NotNull(snap);
            Assert.Equal("timed_out_running", snap!.State);
        }

        [Fact]
        public void PolicyGuard_ValidateDeclaredDataFromFileRow_ChecksActiveSlotAgainstTrustedRoots()
        {
            var dataDir = Path.Combine(_tempRoot, "data_dff");
            var allowedDir = Path.Combine(_tempRoot, "allowed_dff");
            var outsideFile = Path.Combine(_tempRoot, "outside_data.csv");
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(allowedDir);
            File.WriteAllText(outsideFile, "1,2,3");
            File.WriteAllText(Path.Combine(dataDir, "trusted-roots.json"), JsonSerializer.Serialize(new[] { allowedDir }));

            var guard = new Gh2PolicyGuard(dataDirOverride: dataDir);
            var roots = guard.LoadTrustedRoots();
            var deps = new List<string>();

            // Inactive outside slot is disclosed without blocking; active rooted inside slot passes
            var insideFile = Path.Combine(allowedDir, "inside.csv");
            using (var okDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                kind = "data_from_file",
                active_slot = 0,
                slots = new object[]
                {
                    new { slot = 0, path = insideFile },
                    new { slot = 1, path = outsideFile },
                },
            })))
            {
                Assert.Null(guard.ValidateDeclaredDataFromFileRow(okDoc.RootElement, allowedDir, roots, deps));
                Assert.Equal(2, deps.Count);
            }

            // Relative path must ALSO be validated against Environment.CurrentDirectory (DataFromFile.Process behavior) and refused!
            using (var relDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                kind = "data_from_file",
                active_slot = 0,
                slots = new object[]
                {
                    new { slot = 0, path = "inside.csv" },
                },
            })))
            {
                var relOutcome = guard.ValidateDeclaredDataFromFileRow(relDoc.RootElement, allowedDir, roots, deps);
                Assert.NotNull(relOutcome);
                Assert.False(relOutcome!.Allowed);
                Assert.Equal("path_outside_trusted_roots", relOutcome.ErrorCode);
            }

            // Active slot targeting outside trusted roots is refused
            using (var badDoc = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                kind = "data_from_file",
                active_slot = 1,
                slots = new object[]
                {
                    new { slot = 0, path = insideFile },
                    new { slot = 1, path = outsideFile },
                },
            })))
            {
                var outcome = guard.ValidateDeclaredDataFromFileRow(badDoc.RootElement, allowedDir, roots, deps);
                Assert.NotNull(outcome);
                Assert.False(outcome!.Allowed);
                Assert.Equal("path_outside_trusted_roots", outcome.ErrorCode);
            }
        }

        [Fact]
        public void RuntimeService_PendingUnsubscribeCoordinator_RetainsTrackersWhenFallbackFailsAndDrainsLater()
        {
            var coord = new PendingUnsubscribeCoordinator();
            var unsubscribedCount = 0;
            Func<bool> cb1 = () => { unsubscribedCount++; return true; };
            Func<bool> cb2 = () => { unsubscribedCount++; return true; };
            coord.EnqueueRange(new Func<bool>?[] { cb1, cb2 });
            Assert.Equal(2, coord.PendingCount);

            var uiBalance = 0;
            // Pre-exec TimeoutException AND failing InvokeOnUiThread fallback must NOT lose pending unsubscribes!
            var okFirst = coord.TryDrain(
                runTracked: (_, _) => throw new TimeoutException("cancelled before execution"),
                postToUiThread: _ => throw new InvalidOperationException("Rhino UI unavailable"),
                enterUiWork: () => uiBalance++,
                exitUiWork: () => uiBalance--,
                timeoutMs: 200);
            Assert.False(okFirst);
            Assert.Equal(0, uiBalance);
            Assert.Equal(2, coord.PendingCount);
            Assert.Equal(0, unsubscribedCount);

            // Later retry on UI thread drains all pending unsubscriptions cleanly
            var okSecond = coord.TryDrain(
                runTracked: (fn, _) => fn(),
                postToUiThread: cb => cb(),
                enterUiWork: () => uiBalance++,
                exitUiWork: () => uiBalance--,
                timeoutMs: 200);
            Assert.True(okSecond);
            Assert.Equal(0, uiBalance);
            Assert.Equal(0, coord.PendingCount);
            Assert.Equal(2, unsubscribedCount);

            // H7 Partial-failure case: item 1 succeeds, item 2 throws partway through -> ONLY item 2 stays pending!
            var cb2Attempts = 0;
            var cb1Count = 0;
            Func<bool> partialOk = () => { cb1Count++; return true; };
            Func<bool> partialFailThenOk = () =>
            {
                cb2Attempts++;
                if (cb2Attempts == 1) throw new InvalidOperationException("detachment fault");
                return true;
            };
            coord.EnqueueRange(new[] { partialOk, partialFailThenOk });
            Assert.Equal(2, coord.PendingCount);

            var okPartial = coord.TryDrain(
                runTracked: (fn, _) => fn(),
                postToUiThread: cb => cb(),
                enterUiWork: () => { },
                exitUiWork: () => { },
                timeoutMs: 200);
            Assert.False(okPartial);
            Assert.Equal(1, coord.PendingCount);
            Assert.Equal(1, cb1Count);

            var okFinal = coord.TryDrain(
                runTracked: (fn, _) => fn(),
                postToUiThread: cb => cb(),
                enterUiWork: () => { },
                exitUiWork: () => { },
                timeoutMs: 200);
            Assert.True(okFinal);
            Assert.Equal(0, coord.PendingCount);
            Assert.Equal(1, cb1Count);
            Assert.Equal(2, cb2Attempts);
        }

        [Fact]
        public void RuntimeService_NormalizeCreatedUtcTicks_PreservesUtcAcrossUnspecifiedAndLocalKinds()
        {
            const long expectedTicks = 639323336820195020L;
            var utc = new DateTime(expectedTicks, DateTimeKind.Utc);
            var unspecified = new DateTime(expectedTicks, DateTimeKind.Unspecified);
            var local = utc.ToLocalTime();

            Assert.Equal(expectedTicks, Gh2RuntimeService.NormalizeCreatedUtcTicks(utc));
            Assert.Equal(expectedTicks, Gh2RuntimeService.NormalizeCreatedUtcTicks(unspecified));
            Assert.Equal(expectedTicks, Gh2RuntimeService.NormalizeCreatedUtcTicks(local));
        }

        [Fact]
        public void RuntimeService_DetachAllIndependent_RunsAllRemainingStepsAndReportsFailure()
        {
            var calls = new int[6];
            var failSecond = true;
            Action?[] steps =
            {
                () => { calls[0]++; },
                () =>
                {
                    calls[1]++;
                    if (failSecond) throw new InvalidOperationException("solve handler fault");
                },
                () => { calls[2]++; },
                () => { calls[3]++; },
                () => { calls[4]++; },
                () => { calls[5]++; },
            };

            var ok1 = Gh2RuntimeService.DetachAllIndependent(steps, out var err1);
            Assert.False(ok1);
            Assert.Equal("solve handler fault", err1);
            Assert.Equal(new[] { 1, 1, 1, 1, 1, 1 }, calls);
            Assert.Null(steps[0]);
            Assert.NotNull(steps[1]);
            Assert.Null(steps[2]);
            Assert.Null(steps[5]);

            failSecond = false;
            var ok2 = Gh2RuntimeService.DetachAllIndependent(steps, out var err2);
            Assert.True(ok2);
            Assert.Null(err2);
            Assert.Equal(new[] { 1, 2, 1, 1, 1, 1 }, calls);
            Assert.All(steps, Assert.Null);
        }

        [Fact]
        public void PersistedUndoOrderStore_ConcurrentInstances_MergeWithoutDroppingAndReloadOnMiss()
        {
            var storePath = Path.Combine(Path.GetTempPath(), $"rook-undo-store-{Guid.NewGuid():N}", "undo-canvas-orders.json");
            try
            {
                var g0 = Guid.Parse("00000000-0000-0000-0000-000000000001");
                var g1 = Guid.Parse("00000000-0000-0000-0000-000000000002");
                var g2 = Guid.Parse("00000000-0000-0000-0000-000000000003");

                var seed = new PersistedUndoOrderStore(storePath);
                seed.SaveEntry("k0", new List<Guid> { g0 }, new List<Guid> { g0, g1 });

                var sessionA = new PersistedUndoOrderStore(storePath);
                var sessionB = new PersistedUndoOrderStore(storePath);

                // Both load the starting K0 snapshot, then save distinct records sequentially.
                Assert.True(sessionA.TryGet("k0", out _));
                Assert.True(sessionB.TryGet("k0", out _));

                sessionA.SaveEntry("k1", new List<Guid> { g0, g1 }, new List<Guid> { g1, g0 });
                sessionB.SaveEntry("k2", new List<Guid> { g1, g0 }, new List<Guid> { g1, g0, g2 });

                // Session A must see K2 on miss via reload, Session B must keep K1, and a fresh instance must see all three.
                Assert.True(sessionA.TryGet("k2", out var ordK2FromA));
                Assert.Equal(new[] { g1, g0, g2 }, ordK2FromA.PostOrder);
                Assert.True(sessionB.TryGet("k1", out var ordK1FromB));
                Assert.Equal(new[] { g1, g0 }, ordK1FromB.PostOrder);

                var fresh = new PersistedUndoOrderStore(storePath);
                Assert.True(fresh.TryGet("k0", out _));
                Assert.True(fresh.TryGet("k1", out _));
                Assert.True(fresh.TryGet("k2", out _));
            }
            finally
            {
                var dir = Path.GetDirectoryName(storePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
        }

        [Fact]
        public void CanvasOrderPlanner_CrossBranchUiFallback_RestoresListenToExactIndex()
        {
            var idA = Guid.Parse("10000000-0000-0000-0000-000000000001");
            var idListen = Guid.Parse("10000000-0000-0000-0000-000000000002");
            var idT = Guid.Parse("10000000-0000-0000-0000-000000000003");
            var idX = Guid.Parse("10000000-0000-0000-0000-000000000004");

            var preBranch = new List<Guid> { idA, idListen, idT };
            var postRook = new List<Guid> { idListen, idT };

            // Astra's counterexample: switching off Rook mixed batch onto ordinary UI rename branch N_ui_rename
            var resolved = Gh2RuntimeService.ResolveExternalTargetReferenceOrder(
                undoneNodes: new[] { "N_rook" },
                redoneNodes: new[] { "N_ui_rename" },
                n => n == "N_rook"
                    ? (true, preBranch, postRook)
                    : (false, new List<Guid>(), new List<Guid>()));
            Assert.False(resolved.IsExactDestination);
            Assert.Equal(preBranch, resolved.RefOrder);

            var replacedSet = new HashSet<Guid> { idListen };

            // Case 1: Sibling branch renamed T only -> [A, T, Listen] -> [A, Listen, T] (index 1)
            var t1 = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(
                new[] { idA, idT, idListen }, resolved.RefOrder!, replacedSet);
            Assert.Equal(
                new[] { idA, idListen, idT },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idA, idT, idListen }, t1));

            // Case 2: Sibling branch also added X at front -> [X, A, T, Listen] -> [X, A, Listen, T] (index 2)
            var t2 = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(
                new[] { idX, idA, idT, idListen }, resolved.RefOrder!, replacedSet);
            Assert.Equal(
                new[] { idX, idA, idListen, idT },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idX, idA, idT, idListen }, t2));

            // Case 3: Sibling branch deleted A -> [T, Listen] -> [Listen, T] (index 0)
            var t3 = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(
                new[] { idT, idListen }, resolved.RefOrder!, replacedSet);
            Assert.Equal(
                new[] { idListen, idT },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idT, idListen }, t3));

            // Departure fallback guard rejects stale indices that omit newly restored idA
            Assert.True(Gh2CanvasOrderPlanner.ShouldSkipUntrackedDepartureFallback(
                new[] { idA, idT, idListen },
                new Dictionary<Guid, int> { [idListen] = 0, [idT] = 1 }));

            // Case 4 (Astra v8 no-anchor counterexample): ref is [Listen], sibling branch appended X.
            // Preserve Listen's destination index instead of forcing it to the end.
            var singleRef = new List<Guid> { idListen };
            var t4a = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(new[] { idListen, idX }, singleRef, replacedSet);
            Assert.Equal(
                new[] { idListen, idX },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idListen, idX }, t4a));

            var t4b = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(new[] { idX, idListen }, singleRef, replacedSet);
            Assert.Equal(
                new[] { idX, idListen },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idX, idListen }, t4b));

            var t4c = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(new[] { idX, idListen, idA }, singleRef, replacedSet);
            Assert.Equal(
                new[] { idX, idListen, idA },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idX, idListen, idA }, t4c));

            // Case 5 (Astra v9 multi-replace counterexample): two replaced [L1, L2], ref [L1, L2], dest [L1, X, L2].
            // L1 must not become an anchor that pulls L2 across untracked X.
            var multiReplaced = new HashSet<Guid> { idA, idListen };
            var multiRef = new List<Guid> { idA, idListen };
            var t5a = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(new[] { idA, idX, idListen }, multiRef, multiReplaced);
            Assert.Equal(
                new[] { idA, idX, idListen },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idA, idX, idListen }, t5a));

            // Multi-replace with outer anchors + intermediate X preserves [A, L1, X, L2, T]
            var outerMultiRef = new List<Guid> { idT, idA, idListen, idX };
            var idY = Guid.Parse("10000000-0000-0000-0000-000000000005");
            var t5b = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(new[] { idT, idA, idY, idListen, idX }, outerMultiRef, multiReplaced);
            Assert.Equal(
                new[] { idT, idA, idY, idListen, idX },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idT, idA, idY, idListen, idX }, t5b));

            // Multi-replace where GH2 moved both replaced to end still restores before outer T -> [A, L1, L2, T]
            var outerEndRef = new List<Guid> { idX, idA, idListen, idT };
            var t5c = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(new[] { idX, idT, idA, idListen }, outerEndRef, multiReplaced);
            Assert.Equal(
                new[] { idX, idA, idListen, idT },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idX, idT, idA, idListen }, t5c));

            // Multi-replace inverted relative to ref restores [L1, L2] order -> [X, L1, L2]
            var t5d = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(new[] { idListen, idX, idA }, multiRef, multiReplaced);
            Assert.Equal(
                new[] { idX, idA, idListen },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idListen, idX, idA }, t5d));

            // Multi-replace (Astra v10): ref [L1, A, L2], dest [A, X, L2, L1] preserves X before L2 -> [L1, A, X, L2]
            var bridgedRef = new List<Guid> { idA, idT, idListen };
            var t5e = Gh2CanvasOrderPlanner.ComputeAnchorRelativeTargets(new[] { idT, idX, idListen, idA }, bridgedRef, multiReplaced);
            Assert.Equal(
                new[] { idA, idT, idX, idListen },
                Gh2CanvasOrderPlanner.SimulateAscendingReplaceRepair(new[] { idT, idX, idListen, idA }, t5e));
        }

        [Fact]
        public void RuntimeService_BuildStartExceptionSettlement_CarriesBothFailuresWhenDetachFails()
        {
            Assert.False(Gh2RuntimeService.ShouldUpdateSolveStateOnStartException(0));
            Assert.True(Gh2RuntimeService.ShouldUpdateSolveStateOnStartException(1));

            var startEx = new InvalidOperationException("Solution.Start failed");

            var clean = Gh2RuntimeService.BuildStartExceptionSettlement(startEx, handlersDetached: true, matchedSolutionId: "sol-1");
            Assert.Equal("task_faulted", clean.SolveState);
            Assert.Equal("sol-1", clean.SolutionId);
            Assert.Equal("Solution.Start failed", clean.ErrorMessage);
            Assert.Null(clean.ConcurrentEditDuringSolve);
            Assert.Null(clean.PostEpoch);

            var dirtyDetach = Gh2RuntimeService.BuildStartExceptionSettlement(startEx, handlersDetached: false, matchedSolutionId: "sol-2");
            Assert.Equal("indeterminate", dirtyDetach.SolveState);
            Assert.Equal("sol-2", dirtyDetach.SolutionId);
            Assert.Contains("Solution.Start failed", dirtyDetach.ErrorMessage);
            Assert.Contains("detachment failed", dirtyDetach.ErrorMessage);
            Assert.Null(dirtyDetach.ConcurrentEditDuringSolve);
            Assert.Null(dirtyDetach.PostEpoch);
        }

        [Fact]
        public void PersistedUndoOrderStore_MutexTimeout_RetainsDirtyEntryAndFlushesOnRetry()
        {
            var storePath = Path.Combine(Path.GetTempPath(), $"rook-undo-contend-{Guid.NewGuid():N}", "undo-canvas-orders.json");
            try
            {
                var g0 = Guid.Parse("20000000-0000-0000-0000-000000000001");
                var g1 = Guid.Parse("20000000-0000-0000-0000-000000000002");

                var storeA = new PersistedUndoOrderStore(storePath, maxEntries: 2048, mutexTimeoutMs: 1000);
                var storeB = new PersistedUndoOrderStore(storePath, maxEntries: 2048, mutexTimeoutMs: 80);

                using var holderReady = new ManualResetEventSlim(false);
                using var releaseHolder = new ManualResetEventSlim(false);
                Exception? holderError = null;
                var holderThread = new Thread(() =>
                {
                    try
                    {
                        using var m = new Mutex(initiallyOwned: false, storeB.MutexName);
                        var owned = m.WaitOne(2000);
                        holderReady.Set();
                        releaseHolder.Wait(5000);
                        if (owned) m.ReleaseMutex();
                    }
                    catch (Exception ex)
                    {
                        holderError = ex;
                        holderReady.Set();
                    }
                });
                holderThread.Start();

                Assert.True(holderReady.Wait(2000));
                Assert.Null(holderError);

                var savedContended = storeB.SaveEntry("k_contended", new List<Guid> { g0 }, new List<Guid> { g1, g0 });
                Assert.False(savedContended);
                Assert.Equal(1, storeB.PendingDirtyCount);
                Assert.Equal(PersistFlushOutcome.MutexTimedOut, storeB.LastFlushOutcome);
                Assert.True(storeB.ShouldBlockQuiescenceOnPendingFlush());

                Assert.False(storeB.TryFlushPending(50));
                Assert.False(storeB.TryFlushPending(50));
                Assert.False(storeB.ShouldBlockQuiescenceOnPendingFlush());

                releaseHolder.Set();
                holderThread.Join(2000);

                Assert.True(storeA.SaveEntry("k_other", new List<Guid> { g1 }, new List<Guid> { g0, g1 }));
                Assert.True(storeB.TryFlushPending(1000));
                Assert.Equal(0, storeB.PendingDirtyCount);
                Assert.Equal(PersistFlushOutcome.Flushed, storeB.LastFlushOutcome);

                var fresh = new PersistedUndoOrderStore(storePath);
                Assert.True(fresh.TryGet("k_other", out _));
                Assert.True(fresh.TryGet("k_contended", out var recovered));
                Assert.Equal(new[] { g1, g0 }, recovered.PostOrder);
            }
            finally
            {
                var dir = Path.GetDirectoryName(storePath);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
        }

        [Fact]
        public void PersistedUndoOrderStore_PersistentWriteFailure_SurfacesWriteFailedAndDoesNotBlockQuiescence()
        {
            var tempRoot = Path.Combine(Path.GetTempPath(), $"rook-undo-readonly-{Guid.NewGuid():N}");
            var unwritableTarget = Path.Combine(tempRoot, "undo-canvas-orders.json");
            Directory.CreateDirectory(unwritableTarget);
            try
            {
                var g0 = Guid.Parse("30000000-0000-0000-0000-000000000001");
                var g1 = Guid.Parse("30000000-0000-0000-0000-000000000002");

                var store = new PersistedUndoOrderStore(unwritableTarget, maxEntries: 2048, mutexTimeoutMs: 500);
                var ok = store.SaveEntry("k_fail", new List<Guid> { g0 }, new List<Guid> { g1, g0 });

                Assert.False(ok);
                Assert.Equal(1, store.PendingDirtyCount);
                Assert.Equal(PersistFlushOutcome.WriteFailed, store.LastFlushOutcome);
                Assert.False(string.IsNullOrWhiteSpace(store.LastPersistError));
                Assert.False(store.ShouldBlockQuiescenceOnPendingFlush());
                Assert.True(store.TryGet("k_fail", out var cached));
                Assert.Equal(new[] { g1, g0 }, cached.PostOrder);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
        }

        [Fact]
        public void EditValueParsers_ColourRgbaAndHex_ValidateAndConvertCleanly()
        {
            using var rgbaDoc = JsonDocument.Parse("{\"rgba\":[10, 120, 240, 200]}");
            Assert.True(Gh2EditValueParsers.TryParseColourRgba(rgbaDoc.RootElement, out var r, out var g, out var b, out var a, out _, out _));
            Assert.Equal((10, 120, 240, 200), (r, g, b, a));

            using var hexDoc = JsonDocument.Parse("{\"hex\":\"#FF8000\"}");
            Assert.True(Gh2EditValueParsers.TryParseColourRgba(hexDoc.RootElement, out r, out g, out b, out a, out _, out _));
            Assert.Equal((255, 128, 0, 255), (r, g, b, a));

            using var bothDoc = JsonDocument.Parse("{\"rgba\":[1,2,3],\"hex\":\"#010203\"}");
            Assert.False(Gh2EditValueParsers.TryParseColourRgba(bothDoc.RootElement, out _, out _, out _, out _, out var errCode, out _));
            Assert.Equal("conflicting_colour_fields", errCode);

            using var badRangeDoc = JsonDocument.Parse("{\"rgba\":[256,0,0]}");
            Assert.False(Gh2EditValueParsers.TryParseColourRgba(badRangeDoc.RootElement, out _, out _, out _, out _, out errCode, out _));
            Assert.Equal("invalid_colour_value", errCode);
        }

        [Fact]
        public void EditValueParsers_GhPathAndModifierPatch_ValidateStrictContracts()
        {
            Assert.True(Gh2EditValueParsers.TryParseGhPath("{0;1;2}", out var p1, out _));
            Assert.Equal(new[] { 0, 1, 2 }, p1);
            Assert.True(Gh2EditValueParsers.TryParseGhPath("3", out var p2, out _));
            Assert.Equal(new[] { 3 }, p2);
            Assert.False(Gh2EditValueParsers.TryParseGhPath("{0;-1}", out _, out _));
            Assert.False(Gh2EditValueParsers.TryParseGhPath("{0;;1}", out _, out _));

            using var graftPlusExistingFlatten = JsonDocument.Parse("{\"graft\":true}");
            Assert.False(Gh2EditValueParsers.ValidateModifierPatch(currentGraft: false, currentFlatten: true, graftPlusExistingFlatten.RootElement, out _, out var code, out _));
            Assert.Equal("conflicting_modifiers", code);

            using var invertDoc = JsonDocument.Parse("{\"invert\":true}");
            Assert.False(Gh2EditValueParsers.ValidateModifierPatch(false, false, invertDoc.RootElement, out _, out code, out _));
            Assert.Equal("unsupported_modifier", code);

            using var emptyDoc = JsonDocument.Parse("{\"op\":\"set_modifiers\"}");
            Assert.False(Gh2EditValueParsers.ValidateModifierPatch(false, false, emptyDoc.RootElement, out _, out code, out _));
            Assert.Equal("empty_modifier_patch", code);

            using var validPatchDoc = JsonDocument.Parse("{\"graft\":true,\"reverse\":true,\"expression\":\"x * 2\",\"access\":\"list\"}");
            Assert.True(Gh2EditValueParsers.ValidateModifierPatch(false, false, validPatchDoc.RootElement, out var patch, out _, out _));
            Assert.True(patch.Graft);
            Assert.True(patch.Reverse);
            Assert.Equal("x * 2", patch.Expression);
            Assert.Equal("list", patch.Access);
        }

        [Fact]
        public void EditValueParsers_PersistentValues_ConvertPrimitivesGeometryAndRejectBadInputs()
        {
            using var doc = JsonDocument.Parse("{\"n\":1.5,\"pt\":[1,2,3],\"vec\":{\"x\":4,\"y\":5,\"z\":6},\"iv\":[0,10],\"pl\":\"xz\",\"col\":\"#11223344\",\"bad\":\"nope\"}");
            var root = doc.RootElement;

            Assert.True(Gh2EditValueParsers.TryParseStructuredPersistentValue(root.GetProperty("n"), "auto", "System.Double", out var h1, out var numVal, out _));
            Assert.Equal("number", h1);
            Assert.Equal(1.5, Assert.IsType<double>(numVal));

            Assert.True(Gh2EditValueParsers.TryParseStructuredPersistentValue(root.GetProperty("pt"), "point3d", null, out var h2, out var ptVal, out _));
            Assert.Equal("point3d", h2);
            Assert.Equal(new ParsedXyz(1, 2, 3), Assert.IsType<ParsedXyz>(ptVal));

            Assert.True(Gh2EditValueParsers.TryParseStructuredPersistentValue(root.GetProperty("vec"), "vector3d", null, out var h3, out var vecVal, out _));
            Assert.Equal("vector3d", h3);
            Assert.Equal(new ParsedXyz(4, 5, 6), Assert.IsType<ParsedXyz>(vecVal));

            Assert.True(Gh2EditValueParsers.TryParseStructuredPersistentValue(root.GetProperty("iv"), "interval", null, out _, out var ivVal, out _));
            Assert.Equal(new ParsedInterval(0, 10), Assert.IsType<ParsedInterval>(ivVal));

            Assert.True(Gh2EditValueParsers.TryParseStructuredPersistentValue(root.GetProperty("pl"), "plane", null, out _, out var plVal, out _));
            Assert.Equal("xz", Assert.IsType<ParsedPlaneSpec>(plVal).Preset);

            Assert.True(Gh2EditValueParsers.TryParseStructuredPersistentValue(root.GetProperty("col"), "auto", "Grasshopper2.Types.Colour.Colour", out var hCol, out var colVal, out _));
            Assert.Equal("colour", hCol);
            Assert.Equal(new ParsedColourRgba(0x11, 0x22, 0x33, 0x44), Assert.IsType<ParsedColourRgba>(colVal));

            Assert.False(Gh2EditValueParsers.TryParseStructuredPersistentValue(root.GetProperty("bad"), "number", "System.Double", out _, out _, out _));
        }

        [Fact]
        public void BatchWireOverlay_TracksDisconnectAndConnectIntraBatch()
        {
            var overlay = new BatchWireOverlay();
            var srcParam = BatchWireOverlay.ExistingParamKey(Guid.Parse("10000000-0000-0000-0000-000000000001"));
            var dstObj = BatchWireOverlay.ExistingObjectKey(Guid.Parse("20000000-0000-0000-0000-000000000001"));
            var dstParam = BatchWireOverlay.ExistingParamKey(Guid.Parse("20000000-0000-0000-0000-000000000002"));

            overlay.SeedExistingIncomingWires(dstObj, dstParam, new[] { srcParam });
            Assert.True(overlay.HasIncomingWires(dstParam));

            // disconnect -> set_persistent_data allowed once disconnected
            overlay.RecordDisconnect(srcParam, dstParam);
            Assert.False(overlay.HasIncomingWires(dstParam));

            // connect -> set_persistent_data sees wire added earlier in batch
            var tempKey = BatchWireOverlay.TempParamKey("t1", "__default_0");
            overlay.RecordConnect(srcParam, "t1", tempKey);
            Assert.True(overlay.HasIncomingWires(tempKey));

            // remove_object clears incoming wires owned by removed object
            overlay.RecordRemoveObject("t1", Array.Empty<string>());
            Assert.True(overlay.IsRemoved("t1"));
            Assert.False(overlay.HasIncomingWires(tempKey));
        }

        [Fact]
        public void BuildPagedInspectWithMetaFallback_StripsOversizedMetaBeforeReturning413()
        {
            var bigMetaValue = new string('M', 5000);
            var fullTwig = new
            {
                path = "{0}",
                totalItems = 1,
                nullCount = 0,
                omittedItems = 0,
                items = new object[] { 42.0 },
                twigMeta = new[] { new { key = "Rhino.UserStrings.Huge", type = "Text", value = bigMetaValue } },
            };
            var strippedTwig = new
            {
                path = "{0}",
                totalItems = 1,
                nullCount = 0,
                omittedItems = 0,
                items = new object[] { 42.0 },
                metaTruncated = true,
                metaOmittedCount = 1,
            };

            var res = Gh2EditValueParsers.BuildPagedInspectWithMetaFallback(
                maxBytes: 4096,
                twigEntries: new[] { new InspectTwigEntry(fullTwig, strippedTwig, HasMeta: true) },
                startOffset: 0,
                hostGenerationId: "host-1",
                versionKey: "doc:1:s1:p1",
                filterHash: "fh",
                buildData: (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["twigs"] = page,
                });

            Assert.Equal(200, res.StatusCode);
            using var parsed = JsonDocument.Parse(res.ResponseJson);
            var twig0 = parsed.RootElement.GetProperty("data").GetProperty("twigs")[0];
            Assert.True(twig0.GetProperty("metaTruncated").GetBoolean());
            Assert.Equal(1, twig0.GetProperty("metaOmittedCount").GetInt32());

            // An indivisible metadata-free twig exceeding maxBytes must still return 413
            var hugeScalarTwig = new
            {
                path = "{0}",
                totalItems = 1,
                nullCount = 0,
                omittedItems = 0,
                items = new object[] { new string('X', 5000) },
            };
            var tooBig = Gh2EditValueParsers.BuildPagedInspectWithMetaFallback(
                maxBytes: 4096,
                twigEntries: new[] { new InspectTwigEntry(hugeScalarTwig, hugeScalarTwig, HasMeta: false) },
                startOffset: 0,
                hostGenerationId: "host-1",
                versionKey: "doc:1:s1:p1",
                filterHash: "fh",
                buildData: (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["twigs"] = page,
                });
            Assert.Equal(413, tooBig.StatusCode);
        }

        [Fact]
        public void BakeHelpers_LayerValidationDeterministicGuidAndLedger_WorkCleanly()
        {
            Assert.True(Gh2EditValueParsers.ValidateRhinoLayerPath(null, out _));
            Assert.True(Gh2EditValueParsers.ValidateRhinoLayerPath("Facade::Panels", out _));
            Assert.False(Gh2EditValueParsers.ValidateRhinoLayerPath("", out _));
            Assert.False(Gh2EditValueParsers.ValidateRhinoLayerPath("::Panels", out _));
            Assert.False(Gh2EditValueParsers.ValidateRhinoLayerPath("Facade::", out _));
            Assert.False(Gh2EditValueParsers.ValidateRhinoLayerPath("Facade:: ::Panels", out _));
            Assert.False(Gh2EditValueParsers.ValidateRhinoLayerPath("Facade|Panels", out _));

            var docId = Guid.Parse("11111111-1111-1111-1111-111111111111");
            var reopenedDocId = Guid.Parse("55555555-5555-5555-5555-555555555555");
            var paramA = Guid.Parse("22222222-2222-2222-2222-222222222222");
            var paramB = Guid.Parse("33333333-3333-3333-3333-333333333333");
            var gA1 = Gh2EditValueParsers.DeriveDeterministicBakeProcessGuid(paramA, "panels");
            var gA2 = Gh2EditValueParsers.DeriveDeterministicBakeProcessGuid(paramA, "panels");
            var gAOtherKey = Gh2EditValueParsers.DeriveDeterministicBakeProcessGuid(paramA, "other_key");
            var gB = Gh2EditValueParsers.DeriveDeterministicBakeProcessGuid(paramB, "panels");
            var gALegacy = Gh2EditValueParsers.DeriveLegacyDocScopedBakeProcessGuid(docId, paramA, "panels");
            Assert.Equal(gA1, gA2);
            Assert.NotEqual(gA1, gAOtherKey);
            Assert.NotEqual(gA1, gB);
            Assert.NotEqual(gA1, gALegacy);

            var ledger = new Gh2BakeLedger();
            var o1 = Guid.NewGuid();
            var o2 = Guid.NewGuid();
            var o3 = Guid.NewGuid();
            ledger.UpdateOwnedGuids(1u, docId, paramA, "panels", new[] { o1, o2, o3 });
            Assert.Equal(3, ledger.GetOwnedGuids(1u, docId, paramA, "panels").Count);
            Assert.Equal(3, ledger.GetOwnedGuids(1u, reopenedDocId, paramA, "panels").Count);
            Assert.Empty(ledger.GetOwnedGuids(2u, docId, paramA, "panels"));
            Assert.Empty(ledger.GetOwnedGuids(1u, docId, paramB, "panels"));

            var surplus = Gh2BakeLedger.ComputeSurplusIds(ledger.GetOwnedGuids(1u, reopenedDocId, paramA, "panels"), new[] { o1 });
            Assert.Equal(2, surplus.Count);
            Assert.Contains(o2, surplus);
            Assert.Contains(o3, surplus);

            ledger.UpdateOwnedGuids(1u, reopenedDocId, paramA, "panels", new[] { o1 });
            ledger.ClearForGh2Doc(reopenedDocId);
            Assert.Empty(ledger.GetOwnedGuids(1u, docId, paramA, "panels"));
        }

        [Fact]
        public void OperationRegistry_SetDocIdentity_BindsPendingDocumentOpCleanly()
        {
            var reg = new Gh2OperationRegistry();
            Assert.True(reg.TryReserve("document:new", null, out var rec));
            Assert.Null(rec!.DocIdentity);

            var boundDoc = Guid.Parse("44444444-4444-4444-4444-444444444444");
            reg.SetDocIdentity(rec.OperationId, boundDoc);
            Assert.Equal(boundDoc.ToString(), reg.TryGet(rec.OperationId)?.DocIdentity);

            reg.Complete(rec.OperationId, "completed", editCommitted: true, solveState: "settled");
            Assert.Equal(boundDoc.ToString(), reg.TryGet(rec.OperationId)?.DocIdentity);
            Assert.Equal(0, reg.ActiveCount);
        }

        [Fact]
        public void ScriptValidator_SupportsPython3And19TypeHintAllowlist()
        {
            Assert.Equal("unsupported_script_language",
                Gh2ScriptValidator.ValidatePinsAndBody("T", "x = 1", Array.Empty<ScriptPinSpec>(), Array.Empty<ScriptPinSpec>(), "lua").ErrorCode);

            // Python 3 keywords & GH2 bindings rejected
            foreach (var bad in new[] { "def", "lambda", "None", "True", "import", "Console", "RhinoDocument", "GrasshopperDocument" })
            {
                var err = Gh2ScriptValidator.ValidatePinsAndBody(
                    "Py", "out_val = 1", new[] { new ScriptPinSpec(bad) }, Array.Empty<ScriptPinSpec>(), "python3");
                Assert.False(err.Valid);
                Assert.Equal("reserved_pin_identifier", err.ErrorCode);
            }

            // C# keyword allowed as Python 3 pin name, e.g. out_sum, and valid Python names pass
            var pyOk = Gh2ScriptValidator.ValidatePinsAndBody(
                "PyPts",
                "out_pts = pts",
                new[] { new ScriptPinSpec("pts", "list", "Point3d"), new ScriptPinSpec("scale", "item", "double") },
                new[] { new ScriptPinSpec("out_pts", "tree", "Curve") },
                "python3");
            Assert.True(pyOk.Valid);

            // All 19 allowlisted type hints normalize case-insensitively; unknown fails closed
            Assert.Equal(19, Gh2ScriptValidator.AllowedTypeHints.Count);
            foreach (var hint in Gh2ScriptValidator.AllowedTypeHints)
            {
                Assert.True(Gh2ScriptValidator.TryNormalizeTypeHint(hint.ToUpperInvariant(), out var norm));
                Assert.Equal(hint, norm);
            }
            Assert.False(Gh2ScriptValidator.TryNormalizeTypeHint("BrepFace", out _));
            Assert.Equal("unsupported_type_hint",
                Gh2ScriptValidator.ValidatePinsAndBody("Py", "a = 1", new[] { new ScriptPinSpec("x", "item", "BrepFace") }, Array.Empty<ScriptPinSpec>(), "python3").ErrorCode);
        }

        [Fact]
        public void PlanScriptPinUpdate_DeclarativeAndPinOpsInvariantsWork()
        {
            var p1 = Guid.NewGuid();
            var p2 = Guid.NewGuid();
            var o1 = Guid.NewGuid();
            var exIn = new[]
            {
                new ExistingScriptPin(p1, "pts", "list", "Point3d", HasWires: true),
                new ExistingScriptPin(p2, "scale", "item", "double", HasWires: false),
            };
            var exOut = new[]
            {
                new ExistingScriptPin(o1, "curves", "tree", "Curve", HasWires: true),
            };

            // Mixed mode rejected
            var mixed = Gh2ScriptValidator.PlanScriptPinUpdate(
                "python3", exIn, exOut,
                declarativeInputs: new[] { new ScriptPinSpec("pts") },
                declarativeOutputs: null,
                pinOps: new[] { new ScriptPinOpSpec("add", "output", Name: "extra") },
                disconnectRemovedPins: false);
            Assert.False(mixed.Valid);
            Assert.Equal("ambiguous_pin_update_mode", mixed.ErrorCode);

            // Declarative reorder retains ExistingParamId + omitted access/type_hint + untouched outputs
            var reordered = Gh2ScriptValidator.PlanScriptPinUpdate(
                "python3", exIn, exOut,
                declarativeInputs: new[] { new ScriptPinSpec("scale"), new ScriptPinSpec("pts") },
                declarativeOutputs: null,
                pinOps: null,
                disconnectRemovedPins: false);
            Assert.True(reordered.Valid);
            Assert.Equal(p2, reordered.FinalInputs[0].ExistingParamId);
            Assert.Equal(p1, reordered.FinalInputs[1].ExistingParamId);
            Assert.Equal("list", reordered.FinalInputs[1].Access);
            Assert.Equal("Point3d", reordered.FinalInputs[1].TypeHint);
            Assert.Single(reordered.FinalOutputs);
            Assert.Equal(o1, reordered.FinalOutputs[0].ExistingParamId);

            // Declarative rename via param_id with different name refused
            var badRename = Gh2ScriptValidator.PlanScriptPinUpdate(
                "python3", exIn, exOut,
                declarativeInputs: new[] { new ScriptPinSpec("points", ParamId: p1.ToString("D")), new ScriptPinSpec("scale") },
                declarativeOutputs: null,
                pinOps: null,
                disconnectRemovedPins: false);
            Assert.False(badRename.Valid);
            Assert.Equal("rename_requires_pin_ops", badRename.ErrorCode);

            // Removing wired pin without disconnect_removed_pins returns 409 with blockedWiredPins
            var blocked = Gh2ScriptValidator.PlanScriptPinUpdate(
                "python3", exIn, exOut,
                declarativeInputs: new[] { new ScriptPinSpec("scale") },
                declarativeOutputs: null,
                pinOps: null,
                disconnectRemovedPins: false);
            Assert.False(blocked.Valid);
            Assert.Equal(409, blocked.StatusCode);
            Assert.Equal("pin_has_active_wires", blocked.ErrorCode);
            Assert.Single(blocked.BlockedWiredPins);
            Assert.Equal(p1, blocked.BlockedWiredPins[0].ParamId);

            // disconnect_removed_pins=true succeeds cleanly
            var unblocked = Gh2ScriptValidator.PlanScriptPinUpdate(
                "python3", exIn, exOut,
                declarativeInputs: new[] { new ScriptPinSpec("scale") },
                declarativeOutputs: null,
                pinOps: null,
                disconnectRemovedPins: true);
            Assert.True(unblocked.Valid);
            Assert.Equal(new[] { p1 }, unblocked.RemovedInputIds);

            // Imperative pin_ops: rename retains ExistingParamId, update access/hint/index, add at index 0
            var opsPlan = Gh2ScriptValidator.PlanScriptPinUpdate(
                "python3", exIn, exOut,
                declarativeInputs: null,
                declarativeOutputs: null,
                pinOps: new[]
                {
                    new ScriptPinOpSpec("rename", "input", Name: "pts", NewName: "points"),
                    new ScriptPinOpSpec("update", "input", ParamId: p2.ToString("D"), Access: "list", TypeHint: "int", Index: 0),
                    new ScriptPinOpSpec("add", "output", Name: "report", Access: "item", TypeHint: "string", Index: 0),
                },
                disconnectRemovedPins: false);
            Assert.True(opsPlan.Valid);
            Assert.Equal(p2, opsPlan.FinalInputs[0].ExistingParamId);
            Assert.Equal("list", opsPlan.FinalInputs[0].Access);
            Assert.Equal("int", opsPlan.FinalInputs[0].TypeHint);
            Assert.Equal(p1, opsPlan.FinalInputs[1].ExistingParamId);
            Assert.Equal("points", opsPlan.FinalInputs[1].Name);
            Assert.Null(opsPlan.FinalOutputs[0].ExistingParamId);
            Assert.Equal("report", opsPlan.FinalOutputs[0].Name);
            Assert.Equal(o1, opsPlan.FinalOutputs[1].ExistingParamId);

            // Console removal blocked & post-op duplicate rejected
            var consoleErr = Gh2ScriptValidator.PlanScriptPinUpdate(
                "python3", exIn, exOut, null, null,
                new[] { new ScriptPinOpSpec("remove", "output", Name: "Console") }, false);
            Assert.Equal("reserved_pin_identifier", consoleErr.ErrorCode);

            var dupErr = Gh2ScriptValidator.PlanScriptPinUpdate(
                "python3", exIn, exOut, null, null,
                new[] { new ScriptPinOpSpec("add", "output", Name: "pts") }, false);
            Assert.Equal("duplicate_pin_identifier", dupErr.ErrorCode);
        }

        [Fact]
        public void Gh2Deadline_TracksRemainingAndExpirationMonotonically()
        {
            var dl = Gh2Deadline.Start(60);
            Assert.Equal(60, dl.TotalTimeoutMs);
            Assert.InRange(dl.RemainingMs, 0, 60);
            Assert.True(dl.CapMs(500) <= 60);
            System.Threading.Thread.Sleep(85);
            Assert.Equal(0, dl.RemainingMs);
            Assert.True(dl.IsExpired);
            Assert.Equal(0, dl.CapMs(5000));
        }

        [Fact]
        public void TryParseGroupColourFamily_SupportsAllNamesGreyAliasRgbAndHex()
        {
            var expectedFamilies = new[]
            {
                "Gray", "Red", "Pink", "Grape", "Violet", "Indigo", "Blue",
                "Cyan", "Teal", "Green", "Lime", "Yellow", "Orange", "Flat",
            };
            foreach (var fam in expectedFamilies)
            {
                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(fam.ToLowerInvariant()));
                Assert.True(Gh2EditValueParsers.TryParseGroupColourFamily(doc.RootElement, out var parsed, out var err), err);
                Assert.Equal(fam, parsed);
            }

            using (var greyDoc = JsonDocument.Parse("\"grey\""))
            {
                Assert.True(Gh2EditValueParsers.TryParseGroupColourFamily(greyDoc.RootElement, out var parsed, out var err), err);
                Assert.Equal("Gray", parsed);
            }

            using (var rgbDoc = JsonDocument.Parse("[255, 107, 107]"))
            {
                Assert.True(Gh2EditValueParsers.TryParseGroupColourFamily(rgbDoc.RootElement, out var parsed, out var err), err);
                Assert.Equal("Red", parsed);
            }

            using (var hexDoc = JsonDocument.Parse("\"#339AF0\""))
            {
                Assert.True(Gh2EditValueParsers.TryParseGroupColourFamily(hexDoc.RootElement, out var parsed, out var err), err);
                Assert.Equal("Blue", parsed);
            }

            // Even exact Gray/Flat neutral RGB (#bdbdbd) must never select Flat from RGB proximity
            using (var flatRgbDoc = JsonDocument.Parse("[189, 189, 189]"))
            {
                Assert.True(Gh2EditValueParsers.TryParseGroupColourFamily(flatRgbDoc.RootElement, out var parsed, out var err), err);
                Assert.NotEqual("Flat", parsed);
                Assert.Equal("Gray", parsed);
            }

            using (var badDoc = JsonDocument.Parse("\"not-a-colour\""))
            {
                Assert.False(Gh2EditValueParsers.TryParseGroupColourFamily(badDoc.RootElement, out _, out var err));
                Assert.False(string.IsNullOrWhiteSpace(err));
            }
        }

        [Fact]
        public void TryParseClusterPath_ValidatesDepthCyclesConflictsAndGuids()
        {
            using (var emptyDoc = JsonDocument.Parse("{}"))
            {
                Assert.True(Gh2EditValueParsers.TryParseClusterPath(emptyDoc.RootElement, out var path, out var ec, out var em), em);
                Assert.Empty(path);
                Assert.Equal("", Gh2EditValueParsers.FormatClusterPathKey(path));
            }

            var g1 = Guid.NewGuid();
            using (var singleDoc = JsonDocument.Parse($"{{\"cluster_id\":\"{g1:D}\"}}"))
            {
                Assert.True(Gh2EditValueParsers.TryParseClusterPath(singleDoc.RootElement, out var path, out _, out var em), em);
                Assert.Single(path);
                Assert.Equal(g1, path[0]);
                Assert.Equal(g1.ToString("D"), Gh2EditValueParsers.FormatClusterPathKey(path));
            }

            var guids8 = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
            using (var depth8Doc = JsonDocument.Parse($"{{\"cluster_path\":{JsonSerializer.Serialize(guids8.Select(g => g.ToString("D")))}}}"))
            {
                Assert.True(Gh2EditValueParsers.TryParseClusterPath(depth8Doc.RootElement, out var path, out _, out var em), em);
                Assert.Equal(8, path.Count);
                Assert.Equal(string.Join("/", guids8.Select(g => g.ToString("D"))), Gh2EditValueParsers.FormatClusterPathKey(path));
            }

            using (var conflictDoc = JsonDocument.Parse($"{{\"cluster_id\":\"{g1:D}\",\"cluster_path\":[\"{g1:D}\"]}}"))
            {
                Assert.False(Gh2EditValueParsers.TryParseClusterPath(conflictDoc.RootElement, out _, out var ec, out _));
                Assert.Equal("conflicting_cluster_selector", ec);
            }

            var guids9 = Enumerable.Range(0, 9).Select(_ => Guid.NewGuid()).ToArray();
            using (var depth9Doc = JsonDocument.Parse($"{{\"cluster_path\":{JsonSerializer.Serialize(guids9.Select(g => g.ToString("D")))}}}"))
            {
                Assert.False(Gh2EditValueParsers.TryParseClusterPath(depth9Doc.RootElement, out _, out var ec, out _));
                Assert.Equal("cluster_depth_exceeded", ec);
            }

            using (var cycleDoc = JsonDocument.Parse($"{{\"cluster_path\":[\"{g1:D}\",\"{Guid.NewGuid():D}\",\"{g1:D}\"]}}"))
            {
                Assert.False(Gh2EditValueParsers.TryParseClusterPath(cycleDoc.RootElement, out _, out var ec, out _));
                Assert.Equal("cluster_cycle_detected", ec);
            }

            using (var emptyGuidDoc = JsonDocument.Parse($"{{\"cluster_id\":\"{Guid.Empty:D}\"}}"))
            {
                Assert.False(Gh2EditValueParsers.TryParseClusterPath(emptyGuidDoc.RootElement, out _, out var ec, out _));
                Assert.Equal("invalid_cluster_id", ec);
            }
        }

        [Fact]
        public void Gh2Cursor_RejectsSolveGenerationDriftAcrossSameEpoch()
        {
            var host = "host-1";
            var filter = Gh2Json.ComputeSha256Hex("wires=true");
            var v0 = "11111111-1111-1111-1111-111111111111:5:s1";
            var v1 = "11111111-1111-1111-1111-111111111111:5:s2";

            var c0 = Gh2Cursor.Encode(new Gh2CursorToken(host, "snapshot", v0, filter, 10));
            Assert.True(Gh2Cursor.TryDecodeAndValidate(c0, host, "snapshot", v0, filter, out var tok, out var err), err);
            Assert.Equal(10, tok!.Offset);
            Assert.False(Gh2Cursor.TryDecodeAndValidate(c0, host, "snapshot", v1, filter, out _, out _));

            var w0 = Gh2Cursor.Encode(new Gh2CursorToken(host, "snapshot_wires", v0, filter, 25));
            Assert.False(Gh2Cursor.TryDecodeAndValidate(w0, host, "snapshot_wires", v1, filter, out _, out _));
        }

        [Fact]
        public void OperationRegistry_RetainsTimedOutSlotUntilLateCompletion()
        {
            var reg = new Gh2OperationRegistry();
            var docId = Guid.NewGuid();
            Assert.True(reg.TryReserve("bake", docId, out var op));
            Assert.NotNull(op);

            reg.MarkTimedOutCancelling(op!.OperationId, editCommitted: false, "Timed out waiting for pre-bake solve.");
            var mid = reg.TryGet(op.OperationId);
            Assert.NotNull(mid);
            Assert.Equal("timed_out_cancelling", mid!.State);
            Assert.False(mid.EditCommitted);

            reg.Complete(op.OperationId, "completed", editCommitted: false, solveState: "settled", message: "Late completion settled.");
            var done = reg.TryGet(op.OperationId);
            Assert.NotNull(done);
            Assert.Equal("completed", done!.State);
            Assert.Equal("settled", done.SolveState);
        }

        [Fact]
        public void BuildPagedInspectWithMetaFallback_WindowedSlicePreservesGlobalOffsetsAndCursor()
        {
            var bigMetaValue = new string('M', 5000);
            var entry50 = new InspectTwigEntry(
                FullTwig: new
                {
                    path = "{50}",
                    totalItems = 1,
                    nullCount = 0,
                    omittedItems = 0,
                    items = new object[] { 50.0 },
                    twigMeta = new[] { new { key = "Huge", type = "Text", value = bigMetaValue } },
                },
                StrippedTwig: new
                {
                    path = "{50}",
                    totalItems = 1,
                    nullCount = 0,
                    omittedItems = 0,
                    items = new object[] { 50.0 },
                    metaTruncated = true,
                    metaOmittedCount = 1,
                },
                HasMeta: true);
            var entry51 = new InspectTwigEntry(
                FullTwig: new
                {
                    path = "{51}",
                    totalItems = 1,
                    nullCount = 0,
                    omittedItems = 0,
                    items = new object[] { 51.0 },
                },
                StrippedTwig: new
                {
                    path = "{51}",
                    totalItems = 1,
                    nullCount = 0,
                    omittedItems = 0,
                    items = new object[] { 51.0 },
                },
                HasMeta: false);

            var res = Gh2EditValueParsers.BuildPagedInspectWithMetaFallback(
                maxBytes: 4096,
                twigEntries: new[] { entry50, entry51 },
                startOffset: 50,
                hostGenerationId: "host-1",
                versionKey: "doc:1:s1:p1",
                filterHash: "fh",
                buildData: (page, remaining, count, nextCursor, utf8Bytes) => new Dictionary<string, object?>
                {
                    ["totalTwigs"] = 200,
                    ["returnedCount"] = count,
                    ["unlistedCount"] = remaining,
                    ["nextCursor"] = nextCursor,
                    ["serializedUtf8Bytes"] = utf8Bytes,
                    ["twigs"] = page,
                },
                totalItemCount: 200,
                sliceBaseOffset: 50);

            Assert.Equal(200, res.StatusCode);
            using var parsed = JsonDocument.Parse(res.ResponseJson);
            var data = parsed.RootElement.GetProperty("data");
            Assert.Equal(200, data.GetProperty("totalTwigs").GetInt32());
            Assert.Equal(2, data.GetProperty("returnedCount").GetInt32());
            Assert.Equal(148, data.GetProperty("unlistedCount").GetInt32());
            Assert.True(data.GetProperty("twigs")[0].GetProperty("metaTruncated").GetBoolean());

            var nextCursor = data.GetProperty("nextCursor").GetString();
            Assert.True(Gh2Cursor.TryDecodeAndValidate(nextCursor, "host-1", "inspect_output", "doc:1:s1:p1", "fh", out var tok, out var err), err);
            Assert.Equal(52, tok!.Offset);
        }

        [Fact]
        public void PreservedNullBindings_ShadowRoundTripsAndClearsCleanly()
        {
            var docId = Guid.NewGuid();
            var otherDocId = Guid.NewGuid();
            var paramId = Guid.NewGuid();
            var otherParamId = Guid.NewGuid();
            var rhinoId1 = Guid.NewGuid();
            var rhinoId2 = Guid.NewGuid();
            var md1 = new object();
            var md2 = new object();

            try
            {
                Gh2PreservedNullBindingStore.Set(
                    docId,
                    paramId,
                    new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>
                    {
                        [("{0}", 0)] = (md1, rhinoId1),
                    });
                Gh2PreservedNullBindingStore.Set(
                    otherDocId,
                    otherParamId,
                    new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>
                    {
                        [("{0}", 0)] = (md2, rhinoId2),
                    });

                Assert.True(Gh2PreservedNullBindingStore.TryGet(docId, paramId, "{0}", 0, out var got));
                Assert.Same(md1, got);

                var json = Gh2PreservedNullBindingStore.SerializeDocumentBindings(docId);
                Assert.NotNull(json);
                var parsed = Gh2PreservedNullBindingStore.DeserializeBindings(json);
                Assert.Single(parsed);
                Assert.Equal(paramId, parsed[0].ParamId);
                Assert.Equal("{0}", parsed[0].PathStr);
                Assert.Equal(0, parsed[0].LeafIndex);
                Assert.Equal(rhinoId1, parsed[0].RhinoId);

                Gh2PreservedNullBindingStore.ClearDocument(docId);
                Assert.False(Gh2PreservedNullBindingStore.TryGet(docId, paramId, "{0}", 0, out _));
                Assert.Null(Gh2PreservedNullBindingStore.SerializeDocumentBindings(docId));
                Assert.True(Gh2PreservedNullBindingStore.TryGet(otherDocId, otherParamId, "{0}", 0, out var got2));
                Assert.Same(md2, got2);

                Gh2PreservedNullBindingStore.ClearParam(otherDocId, otherParamId);
                Assert.False(Gh2PreservedNullBindingStore.TryGet(otherDocId, otherParamId, "{0}", 0, out _));
                Assert.Empty(Gh2PreservedNullBindingStore.DeserializeBindings("{not json"));
            }
            finally
            {
                Gh2PreservedNullBindingStore.ClearAll();
            }
        }

        [Fact]
        public void PreservedNullBindings_SameParamIdAcrossTwoDocumentsIsIsolated()
        {
            var docA = Guid.NewGuid();
            var docB = Guid.NewGuid();
            var sharedParamId = Guid.NewGuid();
            var inactiveParamId = Guid.NewGuid();
            var rhinoA = Guid.NewGuid();
            var rhinoB = Guid.NewGuid();
            var rhinoInactive = Guid.NewGuid();
            var mdA = new object();
            var mdB = new object();

            try
            {
                Gh2PreservedNullBindingStore.Set(
                    docA,
                    sharedParamId,
                    new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>
                    {
                        [("{0}", 0)] = (mdA, rhinoA),
                    });
                Gh2PreservedNullBindingStore.Set(
                    docA,
                    inactiveParamId,
                    new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>
                    {
                        [("{0}", 0)] = (new object(), rhinoInactive),
                    });
                Gh2PreservedNullBindingStore.Set(
                    docB,
                    sharedParamId,
                    new Dictionary<(string PathStr, int LeafIndex), (object Meta, Guid RhinoId)>
                    {
                        [("{0}", 0)] = (mdB, rhinoB),
                    });

                Assert.True(Gh2PreservedNullBindingStore.TryGet(docA, sharedParamId, "{0}", 0, out var gotA));
                Assert.Same(mdA, gotA);
                Assert.True(Gh2PreservedNullBindingStore.TryGet(docB, sharedParamId, "{0}", 0, out var gotB));
                Assert.Same(mdB, gotB);

                var snapshotA = Gh2PreservedNullBindingStore.GetEntriesSnapshot(docA, sharedParamId);
                Assert.Single(snapshotA);
                Assert.Equal(rhinoA, snapshotA[("{0}", 0)].RhinoId);

                var activeIds = new HashSet<Guid> { sharedParamId };
                var boundGuidsA = Gh2PreservedNullBindingStore.GetBoundRhinoGuidsForDocument(docA, activeIds);
                Assert.Single(boundGuidsA);
                Assert.Equal(rhinoA, boundGuidsA[0]);

                Gh2PreservedNullBindingStore.ClearParam(docB, sharedParamId);
                Assert.False(Gh2PreservedNullBindingStore.TryGet(docB, sharedParamId, "{0}", 0, out _));
                Assert.True(Gh2PreservedNullBindingStore.TryGet(docA, sharedParamId, "{0}", 0, out var gotAAfter));
                Assert.Same(mdA, gotAAfter);

                Gh2PreservedNullBindingStore.ClearDocument(docB);
                var jsonA = Gh2PreservedNullBindingStore.SerializeDocumentBindings(docA);
                Assert.NotNull(jsonA);
                Assert.Contains(rhinoA.ToString("D"), jsonA, StringComparison.OrdinalIgnoreCase);

                var filteredJsonA = Gh2PreservedNullBindingStore.SerializeDocumentBindings(docA, activeIds);
                Assert.NotNull(filteredJsonA);
                Assert.Contains(rhinoA.ToString("D"), filteredJsonA, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(rhinoInactive.ToString("D"), filteredJsonA, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Gh2PreservedNullBindingStore.ClearAll();
            }
        }

        [Fact]
        public void BoundRhinoGuidIndex_FiltersUnrelatedGuidsAndTracksMultiDocBindings()
        {
            var docA = Guid.NewGuid();
            var docB = Guid.NewGuid();
            var sharedGuid = Guid.NewGuid();
            var onlyAGuid = Guid.NewGuid();
            var unrelatedGuid = Guid.NewGuid();

            try
            {
                Gh2BoundRhinoGuidIndex.SetDocumentBindings(docA, new[] { sharedGuid, onlyAGuid });
                Gh2BoundRhinoGuidIndex.SetDocumentBindings(docB, new[] { sharedGuid });

                Assert.False(Gh2BoundRhinoGuidIndex.TryGetDocsReferencing(unrelatedGuid, out _));
                Assert.True(Gh2BoundRhinoGuidIndex.TryGetDocsReferencing(onlyAGuid, out var onlyADocs));
                Assert.Single(onlyADocs);
                Assert.Equal(docA, onlyADocs[0]);

                Assert.True(Gh2BoundRhinoGuidIndex.TryGetDocsReferencing(sharedGuid, out var sharedDocs));
                Assert.Equal(2, sharedDocs.Count);
                Assert.Contains(docA, sharedDocs);
                Assert.Contains(docB, sharedDocs);

                Gh2BoundRhinoGuidIndex.RemoveDocument(docA);
                Assert.False(Gh2BoundRhinoGuidIndex.TryGetDocsReferencing(onlyAGuid, out _));
                Assert.True(Gh2BoundRhinoGuidIndex.TryGetDocsReferencing(sharedGuid, out var remainingDocs));
                Assert.Single(remainingDocs);
                Assert.Equal(docB, remainingDocs[0]);

                Gh2BoundRhinoGuidIndex.ClearAll();
                Assert.False(Gh2BoundRhinoGuidIndex.TryGetDocsReferencing(sharedGuid, out _));
            }
            finally
            {
                Gh2BoundRhinoGuidIndex.ClearAll();
            }
        }

        [Fact]
        public void PreservedNullBindingUndoDeltas_RoundTripsAndHandlesEmptyOrMalformedJson()
        {
            var paramId = Guid.NewGuid();
            var emptyBindParamId = Guid.NewGuid();
            var rhinoId = Guid.NewGuid();
            var entries = new List<PersistedNullRhinoUndoDeltaEntry>
            {
                new(
                    "node:abc",
                    "FALLBACK123",
                    paramId,
                    new List<PersistedNullRhinoBindingLeaf>
                    {
                        new("{0;1}", 2, rhinoId),
                    },
                    new List<PersistedNullRhinoBindingLeaf>()),
                new(
                    "node:empty-bind",
                    "FALLBACK_BIND",
                    emptyBindParamId,
                    new List<PersistedNullRhinoBindingLeaf>(),
                    new List<PersistedNullRhinoBindingLeaf>()),
            };

            var json = Gh2PreservedNullBindingStore.SerializeUndoDeltas(entries);
            Assert.NotNull(json);

            var decoded = Gh2PreservedNullBindingStore.DeserializeUndoDeltas(json);
            Assert.Equal(2, decoded.Count);
            Assert.Equal("node:abc", decoded[0].NodeKey);
            Assert.Equal("FALLBACK123", decoded[0].FallbackRecordKey);
            Assert.Equal(paramId, decoded[0].ParamId);
            Assert.Single(decoded[0].Before);
            Assert.Equal("{0;1}", decoded[0].Before[0].PathStr);
            Assert.Equal(2, decoded[0].Before[0].LeafIndex);
            Assert.Equal(rhinoId, decoded[0].Before[0].RhinoId);
            Assert.Empty(decoded[0].After);

            Assert.Equal("node:empty-bind", decoded[1].NodeKey);
            Assert.Equal("FALLBACK_BIND", decoded[1].FallbackRecordKey);
            Assert.Equal(emptyBindParamId, decoded[1].ParamId);
            Assert.Empty(decoded[1].Before);
            Assert.Empty(decoded[1].After);

            Assert.Null(Gh2PreservedNullBindingStore.SerializeUndoDeltas(Array.Empty<PersistedNullRhinoUndoDeltaEntry>()));
            Assert.Empty(Gh2PreservedNullBindingStore.DeserializeUndoDeltas(""));
            Assert.Empty(Gh2PreservedNullBindingStore.DeserializeUndoDeltas("{not json"));
        }
    }
}
