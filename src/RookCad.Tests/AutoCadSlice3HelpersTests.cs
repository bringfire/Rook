using System;
using System.IO;
using System.Linq;
using System.Text;
using Rook.Cad;
using RookCad.AutoCad;
using Xunit;

namespace RookCad.Tests
{
    public class AutoCadSlice3HelpersTests
    {
        private static byte[] MakeSyntheticDwgHeader(string tag, ushort codePageId)
        {
            var bytes = new byte[24];
            Encoding.ASCII.GetBytes(tag, 0, Math.Min(6, tag.Length), bytes, 0);
            BitConverter.GetBytes(codePageId).CopyTo(bytes, 19);
            return bytes;
        }

        [Fact]
        public void CodePageGate_VerifiesLegacyNonWesternCodePages_AndBypassesOnlyWhenAllowed()
        {
            // Verified code_page_id -> Windows CP entries (28..41 + DOS)
            Assert.Equal(1250, AutoCadFileIdentity.LegacyCodePageMap[28]);
            Assert.Equal(1251, AutoCadFileIdentity.LegacyCodePageMap[29]);
            Assert.Equal(1252, AutoCadFileIdentity.LegacyCodePageMap[30]);
            Assert.Equal(936, AutoCadFileIdentity.LegacyCodePageMap[31]);
            Assert.Equal(1253, AutoCadFileIdentity.LegacyCodePageMap[32]);
            Assert.Equal(932, AutoCadFileIdentity.LegacyCodePageMap[38]);
            Assert.Equal(936, AutoCadFileIdentity.LegacyCodePageMap[39]);
            Assert.Equal(949, AutoCadFileIdentity.LegacyCodePageMap[40]);
            Assert.Equal(950, AutoCadFileIdentity.LegacyCodePageMap[41]);

            // Simulate Shift-JIS (38 -> 932) missing on host while ANSI 1252 (30 -> 1252) is present.
            var shiftJisHeader = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(
                MakeSyntheticDwgHeader("AC1015", 38),
                cp => cp == 1252);
            Assert.Equal(38, shiftJisHeader.HeaderCodePageId);
            Assert.Equal(932, shiftJisHeader.WindowsCodePage);
            Assert.False(shiftJisHeader.CodePageSupported);

            Assert.False(AutoCadFileIdentity.ValidateCodePageGate(
                shiftJisHeader,
                allowLossyCodePageConversion: false,
                out var blocked));
            Assert.Equal(CadErrorCode.CodePageConversionUnavailable, blocked!.ErrorCode);
            Assert.Equal(422, blocked.HttpStatus);

            Assert.True(AutoCadFileIdentity.ValidateCodePageGate(
                shiftJisHeader,
                allowLossyCodePageConversion: true,
                out _));

            // Unicode format (AC1032) never fails even if legacy code page check returns false.
            var unicodeHeader = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(
                MakeSyntheticDwgHeader("AC1032", 38),
                _ => false);
            Assert.True(unicodeHeader.IsUnicodeFormat);
            Assert.True(unicodeHeader.CodePageSupported);
        }

        [Fact]
        public void VersionMapping_HandlesAC1018ToAC1800RoundTrip()
        {
            Assert.True(AutoCadFileIdentity.TryMapHeaderTagToVersionEnumName("AC1018", out var ac1800Name));
            Assert.Equal("AC1800", ac1800Name);
            Assert.Equal("AC1018", AutoCadFileIdentity.MapVersionEnumNameToHeaderTag(ac1800Name));

            Assert.True(AutoCadFileIdentity.TryMapHeaderTagToVersionEnumName("AC1032", out var ac1032Name));
            Assert.Equal("AC1032", ac1032Name);
            Assert.Equal("AC1032", AutoCadFileIdentity.MapVersionEnumNameToHeaderTag(ac1032Name));
        }

        [Fact]
        public void PathPolicy_RejectsUncRelativeAndNonDwgPaths()
        {
            Assert.False(AutoCadFileIdentity.TryValidateLocalDwgPath(@"\\server\share\a.dwg", out _, out var uncErr));
            Assert.Equal(CadErrorCode.InvalidPathPolicy, uncErr!.ErrorCode);
            Assert.Equal(400, uncErr.HttpStatus);

            Assert.False(AutoCadFileIdentity.TryValidateLocalDwgPath(@"relative\a.dwg", out _, out var relErr));
            Assert.Equal(CadErrorCode.InvalidPathPolicy, relErr!.ErrorCode);

            Assert.False(AutoCadFileIdentity.TryValidateLocalDwgPath(@"C:\temp\a.dxf", out _, out var extErr));
            Assert.Equal(CadErrorCode.InvalidRequest, extErr!.ErrorCode);

            Assert.True(AutoCadFileIdentity.TryValidateLocalDwgPath(@"C:\temp\a.dwg", out var okPath, out _));
            Assert.Equal(@"C:\temp\a.dwg", okPath);
        }

        [Fact]
        public void WriteDenyingSnapshot_RefusesFileLockedWhenConcurrentWriterHoldsWriteShare()
        {
            var dir = Path.Combine(Path.GetTempPath(), "RookCadTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var src = Path.Combine(dir, "locked.dwg");
                var staged = Path.Combine(dir, "staged.dwg");
                File.WriteAllBytes(src, MakeSyntheticDwgHeader("AC1032", 30));

                // Writer opens with FileShare.Read, which still causes our write-denying
                // (FileShare.Read | FileShare.Delete, without FileShare.Write) snapshot to fail 409 file_locked.
                using (new FileStream(src, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                {
                    Assert.False(AutoCadFileIdentity.TryCaptureWriteDenyingSnapshot(
                        src, staged, out _, out _, out var err));
                    Assert.Equal(CadErrorCode.FileLocked, err!.ErrorCode);
                    Assert.Equal(409, err.HttpStatus);
                    Assert.True(err.Retryable);
                }

                // Once closed, snapshot succeeds and captures valid Windows file identity + header.
                Assert.True(AutoCadFileIdentity.TryCaptureWriteDenyingSnapshot(
                    src, staged, out var id, out var header, out _));
                Assert.True(id.FileSizeBytes == 24);
                Assert.Equal(24, header.Length);
                Assert.Equal("AC1032", AutoCadFileIdentity.AnalyzeHeaderAndCodePage(header).RawHeaderTag);
            }
            finally
            {
                AutoCadDwgHealthService.TryDeleteDirectoryQuietly(dir);
            }
        }

        [Fact]
        public void ReplaceWithBackup_DistinguishesPreSwapSharingRefusalFromPartialPublication()
        {
            var dir = Path.Combine(Path.GetTempPath(), "RookCadReplace_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var dest = Path.Combine(dir, "target.dwg");
                var staged = Path.Combine(dir, "staged.dwg");
                var backup = Path.Combine(dir, "backup.dwg");
                File.WriteAllText(dest, "orig");
                File.WriteAllText(staged, "new");

                Assert.True(AutoCadFileIdentity.TryGetOpenFileIdentity(dest, out var expectedId, out _));

                // 1) Confirmed pre-swap ERROR_SHARING_VIOLATION (32) with dest unchanged & backup absent -> 409 file_locked.
                Assert.False(AutoCadFileIdentity.TryPublishReplaceExisting(
                    staged,
                    dest,
                    backup,
                    keepBackup: true,
                    expectedId,
                    expectedId.LastWriteUtc,
                    out _,
                    out _,
                    out var lockedErr,
                    replaceInvoker: (_, _, _) =>
                    {
                        var ioEx = new IOException("locked") { HResult = unchecked((int)0x80070020) }; // WIN32 32
                        throw ioEx;
                    }));
                Assert.Equal(CadErrorCode.FileLocked, lockedErr!.ErrorCode);
                Assert.Equal(409, lockedErr.HttpStatus);
                Assert.True(lockedErr.Retryable);

                // 2) Uncertain partial state where backup WAS created before failing -> 500 partial_publication.
                Assert.False(AutoCadFileIdentity.TryPublishReplaceExisting(
                    staged,
                    dest,
                    backup,
                    keepBackup: true,
                    expectedId,
                    expectedId.LastWriteUtc,
                    out _,
                    out _,
                    out var partialErr,
                    replaceInvoker: (_, _, bak) =>
                    {
                        File.WriteAllText(bak, "moved_orig");
                        throw new IOException("mid-swap failure") { HResult = unchecked((int)0x80070020) };
                    }));
                Assert.Equal(CadErrorCode.PartialPublication, partialErr!.ErrorCode);
                Assert.Equal(500, partialErr.HttpStatus);
                Assert.False(partialErr.Retryable);
                Assert.Equal("indeterminate", partialErr.Outcome);
                Assert.NotNull(partialErr.SurvivingPaths);
                Assert.Equal("present", AutoCadFileIdentity.ProbePathPresence(backup).Status);
                Assert.Equal("absent", AutoCadFileIdentity.ProbePathPresence(Path.Combine(dir, "nope.dwg")).Status);

                // 3) Displaced backup does not match frozen destination identity when keepBackup=false -> 500 partial_publication and retains backup! (#3)
                Assert.False(AutoCadFileIdentity.TryPublishReplaceExisting(
                    staged,
                    dest,
                    backup,
                    keepBackup: false,
                    expectedId,
                    expectedId.LastWriteUtc,
                    out _,
                    out _,
                    out var mismatchErr,
                    replaceInvoker: (_, dst, bak) =>
                    {
                        File.WriteAllText(dst, "replaced");
                        File.WriteAllText(bak, "unexpected_different_revision_size");
                    }));
                Assert.Equal(CadErrorCode.PartialPublication, mismatchErr!.ErrorCode);
                Assert.Equal(500, mismatchErr.HttpStatus);
                Assert.True(File.Exists(backup));
            }
            finally
            {
                AutoCadDwgHealthService.TryDeleteDirectoryQuietly(dir);
            }
        }

        [Fact]
        public void ParseAdtReport_ParsesFullTotalsPastMaxAuditLinesCap()
        {
            var dir = Path.Combine(Path.GetTempPath(), "RookCadAdt_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var adtPath = Path.Combine(dir, "sample.adt");
                File.WriteAllLines(adtPath, new[]
                {
                    "Auditing Header",
                    "Pass 1 500 objects audited",
                    "Line finding 1",
                    "Line finding 2",
                    "Line finding 3",
                    "Line finding 4",
                    "Line finding 5",
                    "Total errors found 5 fixed 5",
                    "Erased 1 objects",
                });

                var parsed = AutoCadDwgHealthService.ParseAdtReport(adtPath, fixErrors: true, maxAuditLines: 2);
                Assert.True(parsed.ReportAvailable);
                Assert.Equal("parsed", parsed.ReportStatus);
                Assert.Equal(500, parsed.TotalObjectsAudited);
                Assert.Equal(5, parsed.TotalErrorsFound);
                Assert.Equal(5, parsed.TotalErrorsFixed);
                Assert.Equal(1, parsed.ErasedObjects);
                Assert.Equal(5, parsed.FindingsTotalCount);
                Assert.Equal(2, parsed.FindingsReturnedCount);
                Assert.True(parsed.Truncated);
            }
            finally
            {
                AutoCadDwgHealthService.TryDeleteDirectoryQuietly(dir);
            }
        }

        [Fact]
        public void ReceiptStore_EnforcesConflictActivePinningLruAnd15MinTtl()
        {
            var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
            var store = new CadOperationReceiptStore(() => now);

            var fp1 = CadOperationReceiptStore.ComputeFingerprint("recover_dwg", new { file = "a.dwg" });
            var fp2 = CadOperationReceiptStore.ComputeFingerprint("recover_dwg", new { file = "b.dwg" });

            // Reserve op-active -> queued receipt itself must be indeterminate & non-retryable (#14).
            var resActive = store.ReserveOrLookup("recover_dwg", "op-active", fp1);
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Reserved, resActive.Status);
            var queuedLookup = Assert.IsType<CadOperationReceiptResponse>(store.Lookup("op-active").Data);
            Assert.False(queuedLookup.Retryable);
            Assert.Equal("indeterminate", queuedLookup.Outcome);
            store.MarkRunning("op-active");

            // PartialPublication failure preserves SurvivingPaths & RecommendedNextStep in receipt (#6).
            var resPartial = store.ReserveOrLookup("recover_dwg", "op-partial", fp2);
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Reserved, resPartial.Status);
            var surviving = new { dest = new { status = "present", path = "C:\\d.dwg" }, staged = new { status = "present", path = "C:\\s.dwg" } };
            store.CompleteFailure(
                "op-partial",
                CadApiResponse.Fail(
                    CadErrorCode.PartialPublication,
                    "Partial swap",
                    500,
                    retryable: false,
                    outcome: "indeterminate",
                    recommendedNextStep: "Check survivingPaths",
                    autocadErrorStatus: "eFileInternalErr",
                    survivingPaths: surviving),
                "partial_publication",
                "indeterminate",
                "Partial swap");
            var partialReceipt = Assert.IsType<CadOperationReceiptResponse>(store.Lookup("op-partial").Data);
            Assert.NotNull(partialReceipt.SurvivingPaths);
            Assert.Equal("Check survivingPaths", partialReceipt.RecommendedNextStep);
            Assert.Equal("eFileInternalErr", partialReceipt.AutocadErrorStatus);

            // Different fingerprint with same operationId -> 409 operation_id_conflict.
            var conflict = store.ReserveOrLookup("recover_dwg", "op-active", fp2);
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Conflict, conflict.Status);
            Assert.Equal(409, conflict.ImmediateResponse!.HttpStatus);

            // Same fingerprint while running -> 504 cad_operation_in_flight.
            var inFlight = store.ReserveOrLookup("recover_dwg", "op-active", fp1);
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.InFlight, inFlight.Status);
            Assert.Equal(504, inFlight.ImmediateResponse!.HttpStatus);

            // Complete 255 more operations (total completed with op-partial = 256).
            for (var i = 0; i < 255; i++)
            {
                now = now.AddSeconds(1);
                var id = $"op-{i}";
                var r = store.ReserveOrLookup("manage_xref", id, fp1);
                Assert.Equal(CadOperationReceiptStore.ReservationStatus.Reserved, r.Status);
                store.CompleteSuccess(id, CadApiResponse.Ok(new { index = i }), $"ok-{i}");
            }

            // Touch oldest op-partial right before adding op-255 -> LRU refreshes recency so op-0 is evicted instead! (#15)
            Assert.True(store.Lookup("op-partial").Success);
            now = now.AddSeconds(1);
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Reserved, store.ReserveOrLookup("manage_xref", "op-255", fp1).Status);
            store.CompleteSuccess("op-255", CadApiResponse.Ok(new { index = 255 }), "ok-255");

            Assert.True(store.Lookup("op-partial").Success);
            var evictedLookup = store.Lookup("op-0");
            Assert.False(evictedLookup.Success);
            Assert.Equal(CadErrorCode.OperationReceiptNotFound, evictedLookup.ErrorCode);
            Assert.Equal(404, evictedLookup.HttpStatus);

            // Active running entry must STILL exist (not evicted by LRU)!
            Assert.True(store.Lookup("op-active").Success);

            // Latest op-255 exists within 15-min TTL, then expires after 15 minutes.
            Assert.True(store.Lookup("op-255").Success);
            now = now.AddMinutes(16);
            var expiredLookup = store.Lookup("op-255");
            Assert.False(expiredLookup.Success);
            Assert.Equal(404, expiredLookup.HttpStatus);

            // List view still contains active pinned entry even after 16 minutes!
            var list = store.Lookup(null);
            Assert.True(list.Success);
            var listData = Assert.IsType<CadOperationReceiptListResponse>(list.Data);
            Assert.Equal(1, listData.ActiveCount);
            Assert.Equal(0, listData.CompletedCount);
        }

        [Fact]
        public void PreCommitSnapshotVerification_AndAuditCtlFailureAndFontSubstitutionWorkCorrectly()
        {
            var dir = Path.Combine(Path.GetTempPath(), "RookCadMisc_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                // 1) Pre-commit identity drift detection at same pathname (#10)
                var target = Path.Combine(dir, "xref_target.dwg");
                File.WriteAllBytes(target, MakeSyntheticDwgHeader("AC1032", 30));
                Assert.True(AutoCadFileIdentity.TryGetOpenFileIdentity(target, out var validatedId, out _));
                Assert.True(AutoCadFileIdentity.VerifyLoadedPathMatchesSnapshot(target, validatedId));

                // External process replaces file at the exact same pathname with different content
                File.WriteAllBytes(target, MakeSyntheticDwgHeader("AC1027", 30).Concat(new byte[] { 1, 2, 3 }).ToArray());
                Assert.False(AutoCadFileIdentity.VerifyLoadedPathMatchesSnapshot(target, validatedId));

                // 2) AUDITCTL restoration failure must propagate rather than succeed silently (#11)
                var currentCtl = 0;
                Assert.Throws<InvalidOperationException>(() =>
                    AutoCadDwgHealthService.RunIsolatedAuditCore(
                        Path.Combine(dir, "missing.adt"),
                        false,
                        10,
                        () => null,
                        _ => { },
                        () => { }));

                var restoreErr = Assert.Throws<InvalidOperationException>(() =>
                    AutoCadDwgHealthService.RunIsolatedAuditCore(
                        Path.Combine(dir, "missing.adt"),
                        false,
                        10,
                        () => currentCtl,
                        v =>
                        {
                            if ((int)v == 0) throw new InvalidOperationException("restore blocked");
                            currentCtl = (int)v;
                        },
                        () => { }));
                Assert.Contains("restoring AUDITCTL", restoreErr.Message);

                // 3) Font substitution detection (#21)
                Assert.Null(AutoCadDwgHealthService.EvaluateResolvedFontMatch("STD", "shx", "txt", @"C:\Fonts\txt.shx"));
                var sub = AutoCadDwgHealthService.EvaluateResolvedFontMatch("ARCH", "shx", "archstyl.shx", @"C:\Fonts\simplex.shx");
                Assert.NotNull(sub);
                Assert.Equal("substituted", sub!.IssueStatus);
                Assert.Equal(@"C:\Fonts\simplex.shx", sub.ResolvedPath);

                // 4) Legacy non-ASCII encoding round-trip verification for CP932/CP1251/CP1250 (#17)
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                foreach (var (cpId, expectedWinCp, sample) in new[]
                {
                    ((ushort)38, 932, "\u5efa\u7bc9"), // Japanese
                    ((ushort)29, 1251, "\u041f\u043b\u0430\u043d"), // Cyrillic
                    ((ushort)28, 1250, "\u0158\u00e9z"), // Central European
                })
                {
                    var probe = AutoCadFileIdentity.AnalyzeHeaderAndCodePage(MakeSyntheticDwgHeader("AC1015", cpId));
                    Assert.Equal(expectedWinCp, probe.WindowsCodePage);
                    var enc = Encoding.GetEncoding(expectedWinCp);
                    Assert.Equal(sample, enc.GetString(enc.GetBytes(sample)));
                }
            }
            finally
            {
                AutoCadDwgHealthService.TryDeleteDirectoryQuietly(dir);
            }
        }

        [Fact]
        public void DestinationBaseline_FreezesCreateNewModeBeforeQueueing_AndPreservesConcurrentlyCreatedDest()
        {
            var dir = Path.Combine(Path.GetTempPath(), "rook_r2_baseline_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var destPath = Path.Combine(dir, "concurrent_created.dwg");
                var stagedOut = Path.Combine(dir, "staged.dwg");
                File.WriteAllBytes(stagedOut, new byte[] { 1, 2, 3, 4 });

                // Capture baseline BEFORE queueing when dest does not yet exist.
                var baseline = AutoCadFileIdentity.CaptureDestinationBaseline(destPath);
                Assert.False(baseline.ExistedAtPreflight);

                // Simulate another process creating destPath while operation waits in UI queue.
                var concurrentBytes = new byte[] { 9, 8, 7, 6, 5 };
                File.WriteAllBytes(destPath, concurrentBytes);

                // Even with overwrite=true, frozen baseline selects publishReplace=false (create-new)!
                Assert.True(AutoCadFileIdentity.EvaluateDestinationBaseline(
                    inPlace: false,
                    overwrite: true,
                    baseline,
                    destPath,
                    out var publishReplace,
                    out _,
                    out _,
                    out var evalErr));
                Assert.Null(evalErr);
                Assert.False(publishReplace);

                // Publication uses TryPublishCreateNew and fails 409 file_already_exists / not_started without overwriting!
                Assert.False(AutoCadFileIdentity.TryPublishCreateNew(stagedOut, destPath, out var pubErr));
                Assert.NotNull(pubErr);
                Assert.Equal(CadErrorCode.FileAlreadyExists, pubErr!.ErrorCode);
                Assert.Equal(409, pubErr.HttpStatus);
                Assert.Equal("not_started", pubErr.Outcome);
                Assert.Equal(concurrentBytes, File.ReadAllBytes(destPath));
            }
            finally
            {
                AutoCadDwgHealthService.TryDeleteDirectoryQuietly(dir);
            }
        }

        [Fact]
        public void DependencySnapshotVerification_AndChildPathPolicy_FailClosedOnTamperingOrUnc()
        {
            var dir = Path.Combine(Path.GetTempPath(), "rook_r2_deps_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                var rootA = Path.Combine(dir, "A.dwg");
                var childB = Path.Combine(dir, "B.dwg");
                File.WriteAllBytes(rootA, MakeSyntheticDwgHeader("AC1032", 30));
                File.WriteAllBytes(childB, MakeSyntheticDwgHeader("AC1032", 30));

                Assert.True(AutoCadFileIdentity.TryGetOpenFileIdentity(rootA, out var idA, out _));
                Assert.True(AutoCadFileIdentity.TryGetOpenFileIdentity(childB, out var idB, out _));

                var deps = new[]
                {
                    new AutoCadFileIdentity.InspectedDependencySnapshot { FullPath = rootA, Identity = idA },
                    new AutoCadFileIdentity.InspectedDependencySnapshot { FullPath = childB, Identity = idB },
                };

                Assert.True(AutoCadFileIdentity.VerifyAllInspectedDependenciesUnchanged(deps, out _));

                // Replace transitive child B.dwg on disk while root A.dwg stays unchanged.
                File.WriteAllBytes(childB, MakeSyntheticDwgHeader("AC1032", 30).Concat(new byte[] { 42, 43 }).ToArray());
                Assert.False(AutoCadFileIdentity.VerifyAllInspectedDependenciesUnchanged(deps, out var changedPath));
                Assert.Equal(childB, changedPath);

                // Child UNC candidate must be rejected BEFORE any filesystem probe.
                Assert.False(AutoCadFileIdentity.TryValidateChildCandidateBeforeProbe(
                    dir,
                    @"\\fileserver\share\bad.dwg",
                    out var validated,
                    out var policyRejected,
                    out var policyReason));
                Assert.Null(validated);
                Assert.True(policyRejected);
                Assert.False(string.IsNullOrWhiteSpace(policyReason));
            }
            finally
            {
                AutoCadDwgHealthService.TryDeleteDirectoryQuietly(dir);
            }
        }

        [Fact]
        public void FontResolution_ErrorPolicies_AndOversizedReceiptTruncation_MatchRevision4()
        {
            // 1. Anchored extensionless SHX probes project\romans.shx before project\romans (#12)
            var candidates = AutoCadFileIdentity.EnumerateAnchoredFontCandidates("romans", @"C:\Projects\Drawings");
            Assert.Equal(new[] { @"C:\Projects\Drawings\romans.shx", @"C:\Projects\Drawings\romans" }, candidates);

            // 2. Unresolved TTF filename with GDI family installed reports indeterminate (not substituted) (#12)
            var ttfIssue = AutoCadFileIdentity.ClassifyUnresolvedTtfFallback(
                "ARIAL_STYLE",
                "ttf",
                "arial_custom.ttf",
                "Arial",
                isGdiInstalled: true,
                "not_found");
            Assert.Equal("indeterminate", ttfIssue.IssueStatus);
            Assert.Null(ttfIssue.ResolvedPath);

            // 3. Revision 4 error policy outcome alignments (#11)
            Assert.Equal("not_started", CadErrorCode.FileAlreadyExists.GetErrorPolicy().Outcome);
            Assert.Equal("not_started", CadErrorCode.UnsupportedDwgVersion.GetErrorPolicy().Outcome);
            Assert.Equal("not_committed", CadErrorCode.DwgUnreadable.GetErrorPolicy().Outcome);
            Assert.Equal("not_committed", CadErrorCode.FileLocked.GetErrorPolicy().Outcome);

            // 4. Oversized scalar failure message is bounded in receipt store (#5)
            var store = new CadOperationReceiptStore();
            var res = store.ReserveOrLookup("recover_dwg", "op-bounded", "fp1");
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Reserved, res.Status);
            store.CompleteFailure(
                "op-bounded",
                CadApiResponse.Fail(
                    CadErrorCode.InternalError,
                    new string('X', 5000),
                    500,
                    outcome: "not_committed",
                    survivingPaths: new { dest = "present" }),
                "internal_error",
                "not_committed");
            var lookup = store.Lookup("op-bounded");
            Assert.True(lookup.Success);
            var receipt = Assert.IsType<CadOperationReceiptResponse>(lookup.Data);
            Assert.True(receipt.Message!.Length <= 1030);

            // Replay must also return the bounded failure snapshot without retaining the 5KB message (#6)
            var replay = store.ReserveOrLookup("recover_dwg", "op-bounded", "fp1");
            Assert.Equal(CadOperationReceiptStore.ReservationStatus.Replay, replay.Status);
            Assert.NotNull(replay.ImmediateResponse);
            Assert.True(replay.ImmediateResponse!.Message!.Length <= 1030);
            Assert.NotNull(replay.ImmediateResponse.SurvivingPaths);
        }

        [Fact]
        public void Round3_InPlacePreQueueBaselineAndChildEdgeResolution_DetectQueueDrift()
        {
            var dir = Path.Combine(Path.GetTempPath(), "rook_r3_drift_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                // 1. In-place recovery pre-queue baseline detects concurrent modification (#1)
                var dwgPath = Path.Combine(dir, "inplace.dwg");
                File.WriteAllBytes(dwgPath, MakeSyntheticDwgHeader("AC1032", 30));
                var baseline = AutoCadFileIdentity.CaptureDestinationBaseline(dwgPath);
                Assert.True(baseline.ExistedAtPreflight);
                Assert.True(AutoCadFileIdentity.TryGetOpenFileIdentity(dwgPath, out var idBefore, out _));
                Assert.True(AutoCadFileIdentity.VerifyInPlaceSourceMatchesPreQueueBaseline(baseline, idBefore, dwgPath, out var okErr));
                Assert.Null(okErr);

                // Modify file while queued before snapshot capture
                File.WriteAllBytes(dwgPath, MakeSyntheticDwgHeader("AC1032", 30).Concat(new byte[] { 1, 2, 3 }).ToArray());
                Assert.True(AutoCadFileIdentity.TryGetOpenFileIdentity(dwgPath, out var idAfter, out _));
                Assert.False(AutoCadFileIdentity.VerifyInPlaceSourceMatchesPreQueueBaseline(baseline, idAfter, dwgPath, out var driftErr));
                Assert.NotNull(driftErr);
                Assert.Equal(CadErrorCode.FileModifiedConcurrently, driftErr!.ErrorCode);
                Assert.Equal(409, driftErr.HttpStatus);
                Assert.Equal("not_started", driftErr.Outcome);

                // 2. Child xref edge re-check detects a newly appearing local child shadowing previous absence (#2)
                var projDir = Path.Combine(dir, "proj");
                Directory.CreateDirectory(projDir);
                Assert.False(AutoCadFileIdentity.TryResolveAnchoredChildPathForEdgeCheck(
                    projDir,
                    "child_b.dwg",
                    out var beforeResolved,
                    out var policyRejectedBefore));
                Assert.False(policyRejectedBefore);
                Assert.Null(beforeResolved);

                var localChild = Path.Combine(projDir, "child_b.dwg");
                File.WriteAllBytes(localChild, MakeSyntheticDwgHeader("AC1032", 30));
                Assert.True(AutoCadFileIdentity.TryResolveAnchoredChildPathForEdgeCheck(
                    projDir,
                    "child_b.dwg",
                    out var afterResolved,
                    out var policyRejectedAfter));
                Assert.False(policyRejectedAfter);
                Assert.Equal(localChild, afterResolved);
            }
            finally
            {
                AutoCadDwgHealthService.TryDeleteDirectoryQuietly(dir);
            }
        }
    }
}
