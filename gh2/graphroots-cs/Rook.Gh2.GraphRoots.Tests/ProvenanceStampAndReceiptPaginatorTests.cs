using System.Text;
using Xunit;

namespace Rook.Gh2.GraphRoots.Tests;

public sealed class ProvenanceStampAndReceiptPaginatorTests
{
    [Fact]
    public void ComputeArtifactId_IsDeterministicAndMatchesVector()
    {
        var execId = Guid.Parse("0194b7f2-1111-4111-8111-111111111111");
        var rhinoObjId = Guid.Parse("22222222-3333-4444-8555-666666666666");

        var a1 = ProvenanceStamp.ComputeArtifactId(execId, rhinoObjId);
        var a2 = ProvenanceStamp.ComputeArtifactId(execId, rhinoObjId);
        var different = ProvenanceStamp.ComputeArtifactId(execId, Guid.Parse("22222222-3333-4444-8555-666666666667"));

        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, different);
        Assert.Equal(5, (int)((a1.ToByteArray()[7] >> 4) & 0x0F));
    }

    [Fact]
    public void BuildBoundedStampJson_EnforcesFinalUtf8ByteCapAcrossFallbacks()
    {
        var docId = Guid.Parse("4f8e1a2c-0000-4000-8000-000000000001");
        var verId = Guid.Parse("9c21d4e0-0000-4000-8000-000000000002");
        var execId = Guid.Parse("0194b7f2-0000-4000-8000-000000000003");
        var aid = ProvenanceStamp.ComputeArtifactId(execId, Guid.Parse("c840a11b-0000-4000-8000-000000000004"));
        var nodeId = Guid.Parse("7a31b800-0000-4000-8000-000000000005");
        var portId = Guid.Parse("7a31b801-0000-4000-8000-000000000006");

        // 1. Normal stamp preserves all fields within 512 UTF-8 bytes
        var normal = ProvenanceStamp.BuildBoundedStampJson(docId, verId, execId, aid, nodeId, portId, "{0;1}", 2, "facade_ribs");
        Assert.True(Encoding.UTF8.GetByteCount(normal) <= ProvenanceStamp.MaxStampUtf8Bytes);
        Assert.True(ProvenanceStamp.TryParseStamp(normal, out var pNormal));
        Assert.Equal(aid.ToString("D"), pNormal!.Aid);
        Assert.Equal("{0;1}", pNormal.Path);
        Assert.Equal(2, pNormal.Idx);
        Assert.Equal("facade_ribs", pNormal.Bk);

        // 2. Huge bk drops bk while keeping path & idx
        var hugeBk = new string('K', 450);
        var droppedBk = ProvenanceStamp.BuildBoundedStampJson(docId, verId, execId, aid, nodeId, portId, "{0;1}", 2, hugeBk);
        Assert.True(Encoding.UTF8.GetByteCount(droppedBk) <= ProvenanceStamp.MaxStampUtf8Bytes);
        Assert.True(ProvenanceStamp.TryParseStamp(droppedBk, out var pNoBk));
        Assert.Null(pNoBk!.Bk);
        Assert.Equal("{0;1}", pNoBk.Path);
        Assert.Equal(2, pNoBk.Idx);

        // 3. Huge escaping/Unicode path drops path & idx too
        var hugeEscapedPath = string.Concat(Enumerable.Repeat("\\\"\\u00e9", 80));
        var droppedPath = ProvenanceStamp.BuildBoundedStampJson(docId, verId, execId, aid, nodeId, portId, hugeEscapedPath, 99, hugeBk);
        Assert.True(Encoding.UTF8.GetByteCount(droppedPath) <= ProvenanceStamp.MaxStampUtf8Bytes);
        Assert.True(ProvenanceStamp.TryParseStamp(droppedPath, out var pNoPath));
        Assert.Null(pNoPath!.Bk);
        Assert.Null(pNoPath.Path);
        Assert.Null(pNoPath.Idx);
        Assert.Equal(nodeId.ToString("D"), pNoPath.Node);

        // 4. Canonical fixed pointer fits comfortably <= 250 UTF-8 bytes
        var minimal = ProvenanceStamp.BuildBoundedStampJson(docId, verId, execId, aid);
        Assert.True(Encoding.UTF8.GetByteCount(minimal) <= 230);
        Assert.True(ProvenanceStamp.TryParseStamp(minimal, out var pMin));
        Assert.Equal(docId.ToString("D"), pMin!.Doc);
        Assert.Equal(execId.ToString("D"), pMin.Exec);
    }

    [Fact]
    public void ReceiptPaginator_PagesAllSectionsWithinBudgetAndFlagsSingleOversizedArtifact()
    {
        var artifacts = Enumerable.Range(0, 5)
            .Select(i => new BakedArtifactEntry
            {
                ArtifactId = Guid.NewGuid().ToString("D"),
                RhinoObjectGuid = Guid.NewGuid().ToString("D"),
                SourceObjectId = Guid.NewGuid().ToString("D"),
                SourceParamId = Guid.NewGuid().ToString("D"),
                BakeKey = "k1",
                TreePath = $"{{{i}}}",
                LeafIndex = i,
                Layer = "Facade::Panels",
                Name = $"panel-{i}",
                GeometryType = "Brep",
                OutputGeometrySha256 = new string('a', 64),
                StampedUserString = true,
            })
            .ToList();

        var receipt = new ExecutionReceipt
        {
            ExecutionId = Guid.NewGuid().ToString("D"),
            OperationId = "op-1",
            Gh2DocIdentity = Guid.NewGuid().ToString("D"),
            VersionId = Guid.NewGuid().ToString("D"),
            VersionBasis = "canonical_live_graph",
            ExtractionSource = "live_rhino9",
            Epoch = 4,
            SolveGeneration = 7,
            SolveState = "settled",
            RhinoDocSerial = 11,
            RhinoUndoSerial = 22,
            BakeKey = "k1",
            UpdateMode = "replace",
            BakedCount = 5,
            UnchangedCount = 2,
            InputsDigestSha256 = new string('b', 64),
            CreatedUtc = "2026-12-09T00:00:00Z",
            TargetParamIds = [Guid.NewGuid().ToString("D")],
            Inputs = [new ExecutionInputEntry("n1", "Parameter", "Slider", "S1", new string('c', 64), "{\"value\":1}")],
            RhinoRefs = [new ExecutionRhinoRefEntry("p1", "n2", Guid.NewGuid().ToString("D"), true, "Curve", new string('d', 64))],
            DeletedRhinoGuids = [Guid.NewGuid().ToString("D")],
            BakedArtifacts = artifacts,
            PreservedArtifactIds = [Guid.NewGuid().ToString("D"), Guid.NewGuid().ToString("D")],
            PreservedRhinoGuids = [Guid.NewGuid().ToString("D")],
        };

        var seenSections = new HashSet<string>();
        var collectedArtifacts = 0;
        string? cursor = null;
        do
        {
            var page = ReceiptPaginator.ReadPage(
                receipt,
                cursor,
                maxPageBytes: 900,
                (sec, items, next, more) => new { executionId = receipt.ExecutionId, section = sec, items, nextCursor = next, hasMore = more });
            Assert.False(page.SingleItemTooLarge);
            Assert.True(page.SerializedEnvelopeBytes <= 900);
            seenSections.Add(page.SectionName);
            if (page.SectionName == "bakedArtifacts")
                collectedArtifacts += page.Items.Count;
            cursor = page.NextCursor;
        } while (cursor != null);

        Assert.Equal(ReceiptPaginator.SectionOrder.ToHashSet(), seenSections);
        Assert.Equal(5, collectedArtifacts);

        // Oversized single artifact row triggers SingleItemTooLarge
        var hugeReceipt = new ExecutionReceipt
        {
            ExecutionId = receipt.ExecutionId,
            OperationId = receipt.OperationId,
            Gh2DocIdentity = receipt.Gh2DocIdentity,
            VersionId = receipt.VersionId,
            InputsDigestSha256 = receipt.InputsDigestSha256,
            CreatedUtc = receipt.CreatedUtc,
            BakedArtifacts =
            [
                new BakedArtifactEntry
                {
                    ArtifactId = Guid.NewGuid().ToString("D"),
                    RhinoObjectGuid = Guid.NewGuid().ToString("D"),
                    SourceObjectId = Guid.NewGuid().ToString("D"),
                    SourceParamId = Guid.NewGuid().ToString("D"),
                    Layer = new string('L', 620 * 1024),
                    StampedUserString = true,
                }
            ],
        };

        // Cursor "4:0" points directly at bakedArtifacts[0]
        var ovPage = ReceiptPaginator.ReadPage(
            hugeReceipt,
            "4:0",
            GraphRootsConstants.DefaultMaxPageBytes,
            (sec, items, next, more) => new { executionId = hugeReceipt.ExecutionId, section = sec, items, nextCursor = next, hasMore = more });
        Assert.True(ovPage.SingleItemTooLarge);
        Assert.True(ovPage.SerializedEnvelopeBytes > GraphRootsConstants.DefaultMaxPageBytes);
    }

    [Fact]
    public void ReadPage_WireEnvelope_RespectsTightAndDefaultMaxPageByteBoundaries()
    {
        var items = new System.Collections.Generic.List<BakedArtifactEntry>();
        for (int i = 0; i < 6; i++)
        {
            items.Add(new BakedArtifactEntry
            {
                ArtifactId = $"art-{i}",
                RhinoObjectGuid = Guid.NewGuid().ToString(),
                SourceObjectId = $"src-{i}",
                SourceParamId = "p-out",
                BakeKey = new string('b', 220),
            });
        }

        var receipt = new ExecutionReceipt
        {
            ExecutionId = "exec-wire",
            OperationId = "op-wire",
            Gh2DocIdentity = Guid.NewGuid().ToString(),
            VersionId = Guid.NewGuid().ToString(),
            CreatedUtc = "2026-12-09T00:00:00Z",
            BakedArtifacts = items,
        };

        // Tight budget (750 B) checks multi-page envelope packing on full {success:true, data:...} wire JSON.
        string? cursor = null;
        int collected = 0;
        for (int guard = 0; guard < 12; guard++)
        {
            var page = ReceiptPaginator.ReadPage(
                receipt,
                cursor,
                750,
                (sec, pageItems, next, more, bytes) => new
                {
                    success = true,
                    data = new
                    {
                        executionId = receipt.ExecutionId,
                        section = sec,
                        items = pageItems,
                        nextCursor = next,
                        hasMore = more,
                        serializedUtf8Bytes = bytes,
                    },
                });
            Assert.False(page.SingleItemTooLarge);
            Assert.NotNull(page.SerializedWireJson);
            int actualBytes = System.Text.Encoding.UTF8.GetByteCount(page.SerializedWireJson!);
            Assert.Equal(page.SerializedEnvelopeBytes, actualBytes);
            Assert.True(actualBytes <= 750);
            if (page.SectionName == "bakedArtifacts")
                collected += page.Items.Count;
            if (!page.HasMore)
                break;
            cursor = page.NextCursor;
        }
        Assert.Equal(items.Count, collected);

        // Exact 512 KiB boundary check
        var boundaryReceipt = new ExecutionReceipt
        {
            ExecutionId = "exec-512k",
            OperationId = "op-512k",
            Gh2DocIdentity = Guid.NewGuid().ToString(),
            VersionId = Guid.NewGuid().ToString(),
            CreatedUtc = "2026-12-09T00:00:00Z",
            BakedArtifacts =
            [
                new BakedArtifactEntry
                {
                    ArtifactId = "a1",
                    RhinoObjectGuid = Guid.NewGuid().ToString(),
                    SourceObjectId = "s1",
                    SourceParamId = "p1",
                    BakeKey = new string('x', 260_000),
                },
                new BakedArtifactEntry
                {
                    ArtifactId = "a2",
                    RhinoObjectGuid = Guid.NewGuid().ToString(),
                    SourceObjectId = "s2",
                    SourceParamId = "p2",
                    BakeKey = new string('y', 264_000),
                },
            ],
        };
        var bPage1 = ReceiptPaginator.ReadPage(
            boundaryReceipt,
            "4:0",
            GraphRootsConstants.DefaultMaxPageBytes,
            (sec, pageItems, next, more, bytes) => new
            {
                success = true,
                data = new
                {
                    executionId = boundaryReceipt.ExecutionId,
                    section = sec,
                    items = pageItems,
                    nextCursor = next,
                    hasMore = more,
                    serializedUtf8Bytes = bytes,
                },
            });
        Assert.False(bPage1.SingleItemTooLarge);
        Assert.Single(bPage1.Items);
        Assert.True(bPage1.HasMore);
        Assert.Equal("4:1", bPage1.NextCursor);
        Assert.Equal(bPage1.SerializedEnvelopeBytes, System.Text.Encoding.UTF8.GetByteCount(bPage1.SerializedWireJson!));
        Assert.True(bPage1.SerializedEnvelopeBytes <= GraphRootsConstants.DefaultMaxPageBytes);
    }

    [Fact]
    public void ReadPage_WireEnvelope_DecimalRollover999To1000MatchesEmbeddedSerializedUtf8Bytes()
    {
        var sawUnder1000 = false;
        var sawAtLeast1000 = false;
        for (var padLen = 580; padLen <= 760; padLen++)
        {
            var receipt = new ExecutionReceipt
            {
                ExecutionId = "exec-dec",
                OperationId = "op-dec",
                Gh2DocIdentity = "11111111-1111-1111-1111-111111111111",
                VersionId = "22222222-2222-2222-2222-222222222222",
                CreatedUtc = "2026-12-09T00:00:00Z",
                BakedArtifacts =
                [
                    new BakedArtifactEntry
                    {
                        ArtifactId = "a-dec",
                        RhinoObjectGuid = "33333333-3333-3333-3333-333333333333",
                        SourceObjectId = "s-dec",
                        SourceParamId = "p-dec",
                        BakeKey = new string('d', padLen),
                    },
                ],
            };
            var page = ReceiptPaginator.ReadPage(
                receipt,
                "4:0",
                GraphRootsConstants.DefaultMaxPageBytes,
                (sec, pageItems, next, more, bytes) => new
                {
                    success = true,
                    data = new
                    {
                        executionId = receipt.ExecutionId,
                        section = sec,
                        items = pageItems,
                        nextCursor = next,
                        hasMore = more,
                        serializedUtf8Bytes = bytes,
                    },
                });
            Assert.NotNull(page.SerializedWireJson);
            var actual = System.Text.Encoding.UTF8.GetByteCount(page.SerializedWireJson!);
            if (actual < 1000) sawUnder1000 = true;
            if (actual >= 1000) sawAtLeast1000 = true;
            using var doc = System.Text.Json.JsonDocument.Parse(page.SerializedWireJson!);
            var embedded = doc.RootElement.GetProperty("data").GetProperty("serializedUtf8Bytes").GetInt32();
            Assert.Equal(actual, page.SerializedEnvelopeBytes);
            Assert.Equal(actual, embedded);
        }
        Assert.True(sawUnder1000 && sawAtLeast1000, "Expected sweep to span decimal boundary <1000 to >=1000 UTF-8 bytes.");
    }

    [Fact]
    public void ReceiptPaginator_EmptyPreservedSectionsAutoSkip_AndLegacyHeaderDefaults()
    {
        var paramId = Guid.NewGuid().ToString("D");
        var receipt = new ExecutionReceipt
        {
            ExecutionId = Guid.NewGuid().ToString("D"),
            OperationId = "op-empty-preserved",
            Gh2DocIdentity = Guid.NewGuid().ToString("D"),
            VersionId = Guid.NewGuid().ToString("D"),
            BakedCount = 1,
            UnchangedCount = 0,
            TargetParamIds = [paramId],
            InputsDigestSha256 = new string('e', 64),
            CreatedUtc = "2026-12-09T00:00:00Z",
            BakedArtifacts =
            [
                new BakedArtifactEntry
                {
                    ArtifactId = Guid.NewGuid().ToString("D"),
                    RhinoObjectGuid = Guid.NewGuid().ToString("D"),
                    SourceObjectId = Guid.NewGuid().ToString("D"),
                    SourceParamId = paramId,
                    BakeKey = "k1",
                    StampedUserString = true,
                },
            ],
        };

        var seenSections = new System.Collections.Generic.List<string>();
        string? cursor = null;
        do
        {
            var page = ReceiptPaginator.ReadPage(
                receipt,
                cursor,
                maxPageBytes: GraphRootsConstants.DefaultMaxPageBytes,
                (sec, items, next, more) => new { executionId = receipt.ExecutionId, section = sec, items, nextCursor = next, hasMore = more });
            seenSections.Add(page.SectionName);
            cursor = page.NextCursor;
        } while (cursor != null);

        Assert.Equal(["executionHeader", "bakedArtifacts"], seenSections);

        const string legacyJson = """
            {"executionId":"e1","operationId":"op1","gh2DocIdentity":"d1","versionId":"v1","bakedCount":2}
            """;
        var parsed = System.Text.Json.JsonSerializer.Deserialize<ExecutionReceipt>(legacyJson, GraphRootsJson.Portable)!;
        Assert.Equal(0, parsed.UnchangedCount);
        Assert.Empty(parsed.TargetParamIds);
        Assert.Empty(parsed.PreservedArtifactIds);
        Assert.Empty(parsed.PreservedRhinoGuids);
    }
}
