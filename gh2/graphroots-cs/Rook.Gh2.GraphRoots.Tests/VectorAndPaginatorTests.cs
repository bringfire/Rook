using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Rook.Gh2.GraphRoots.Tests;

public sealed class VectorAndPaginatorTests
{
    private static string VectorsDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "gh2", "contracts", "graphroots-vectors");
            if (Directory.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate gh2/contracts/graphroots-vectors.");
    }

    [Fact]
    public void Uuid5_MatchesSharedVectors()
    {
        var path = Path.Combine(VectorsDir(), "uuid5_vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            var ns = Guid.Parse(c.GetProperty("namespace").GetString()!);
            var kind = c.GetProperty("kind").GetString()!;
            var expected = Guid.Parse(c.GetProperty("expected").GetString()!);
            Guid actual = kind == "utf8"
                ? Uuid5.Generate(ns, c.GetProperty("input").GetString()!)
                : Uuid5.Generate(ns, Convert.FromHexString(c.GetProperty("inputHex").GetString()!));
            Assert.Equal(expected, actual);
        }
    }

    private static bool SemanticJsonEquals(JsonElement expected, JsonElement actual)
    {
        if (expected.ValueKind == JsonValueKind.Number && actual.ValueKind == JsonValueKind.Number)
            return Math.Abs(expected.GetDouble() - actual.GetDouble()) <= 1e-12;
        if (expected.ValueKind != actual.ValueKind)
            return false;
        return expected.ValueKind switch
        {
            JsonValueKind.Object => expected.EnumerateObject().Count() == actual.EnumerateObject().Count()
                && expected.EnumerateObject().All(p => actual.TryGetProperty(p.Name, out var ap) && SemanticJsonEquals(p.Value, ap)),
            JsonValueKind.Array => expected.EnumerateArray().Count() == actual.EnumerateArray().Count()
                && expected.EnumerateArray().Zip(actual.EnumerateArray()).All(pair => SemanticJsonEquals(pair.First, pair.Second)),
            _ => JsonNode.DeepEquals(JsonNode.Parse(expected.GetRawText()), JsonNode.Parse(actual.GetRawText())),
        };
    }

    [Fact]
    public void Extensions_MatchSharedVectors()
    {
        var path = Path.Combine(VectorsDir(), "extension_vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString()!;
            var entityType = c.GetProperty("entityType").GetString()!;
            var valid = c.GetProperty("valid").GetBoolean();
            var extJson = c.GetProperty("extensions").GetRawText();
            var exts = JsonSerializer.Deserialize<Dictionary<string, object?>>(extJson, GraphRootsJson.Portable)!;
            var core = ExtensionPropertiesValidator.CorePropertyNames(entityType);
            var target = new Dictionary<string, object>(StringComparer.Ordinal);

            if (valid)
            {
                ExtensionPropertiesValidator.ValidateAndFlatten(exts, core, target);
                var actualJson = JsonSerializer.Serialize(target, GraphRootsJson.Portable);
                using var actualDoc = JsonDocument.Parse(actualJson);
                Assert.True(SemanticJsonEquals(c.GetProperty("expectedFlattened"), actualDoc.RootElement),
                    $"Mismatch on vector '{name}': expected {c.GetProperty("expectedFlattened").GetRawText()}, got {actualJson}");
            }
            else
            {
                Assert.Throws<GraphRootsValidationException>(
                    () => ExtensionPropertiesValidator.ValidateAndFlatten(exts, core, target));
            }
        }
    }

    [Fact]
    public void SnapshotValidator_MatchesSharedVectors()
    {
        var path = Path.Combine(VectorsDir(), "snapshot_validation_vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        foreach (var c in doc.RootElement.GetProperty("cases").EnumerateArray())
        {
            var name = c.GetProperty("name").GetString()!;
            var valid = c.GetProperty("valid").GetBoolean();
            var snap = JsonSerializer.Deserialize<ImportSnapshot>(
                c.GetProperty("snapshot").GetRawText(),
                GraphRootsJson.Portable)!;

            if (valid)
            {
                ImportSnapshotValidator.Validate(snap);
            }
            else
            {
                var ex = Assert.Throws<GraphRootsValidationException>(() => ImportSnapshotValidator.Validate(snap));
                Assert.False(string.IsNullOrWhiteSpace(ex.Message), $"Vector '{name}' threw empty error.");
            }
        }
    }

    [Fact]
    public void SnapshotValidator_EnforcesDenseEntityCapIncludingNested()
    {
        var rootVer = Guid.Parse("11111111-1111-5111-8111-111111111111");
        var childVer = Guid.Parse("22222222-2222-5222-8222-222222222222");

        static ImportSnapshot BuildWithCounts(Guid rootVer, Guid childVer, int rootNodes, int childNodes)
        {
            var nodes = new List<ImportNode>(rootNodes + childNodes);
            for (var i = 0; i < rootNodes; i++)
            {
                nodes.Add(new ImportNode
                {
                    DocumentId = "doc-root",
                    VersionId = rootVer,
                    NodeId = $"r-{i}",
                    Origin = GraphOrigins.Grasshopper,
                    TypeId = "type-1",
                    Kind = NodeKinds.Operator,
                });
            }
            for (var i = 0; i < childNodes; i++)
            {
                nodes.Add(new ImportNode
                {
                    DocumentId = "doc-child",
                    VersionId = childVer,
                    NodeId = $"c-{i}",
                    Origin = GraphOrigins.Grasshopper,
                    TypeId = "type-1",
                    Kind = NodeKinds.Operator,
                });
            }
            return new ImportSnapshot
            {
                Documents =
                [
                    new ImportDocument { DocumentId = "doc-root", VersionId = rootVer, Origin = GraphOrigins.Grasshopper, IsNested = false },
                    new ImportDocument { DocumentId = "doc-child", VersionId = childVer, Origin = GraphOrigins.Grasshopper, IsNested = true },
                ],
                Nodes = nodes,
                NodeTypes = [new ImportNodeType { Origin = GraphOrigins.Grasshopper, TypeId = "type-1" }],
                Nests = [new ImportNest { ParentDocumentId = "doc-root", ParentVersionId = rootVer, ChildDocumentId = "doc-child", ChildVersionId = childVer }],
            };
        }

        ImportSnapshotValidator.Validate(BuildWithCounts(rootVer, childVer, 99_990, 10));
        var ex = Assert.Throws<GraphRootsValidationException>(() =>
            ImportSnapshotValidator.Validate(BuildWithCounts(rootVer, childVer, 99_990, 11)));
        Assert.Equal("result_too_large", ex.Code);
    }

    [Fact]
    public void GraphQlEncoder_MatchesSharedVectors()
    {
        var path = Path.Combine(VectorsDir(), "graphql_encoding_vectors.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
        var snap = JsonSerializer.Deserialize<ImportSnapshot>(
            doc.RootElement.GetProperty("portableSnapshot").GetRawText(),
            GraphRootsJson.Portable)!;
        var actual = GraphQlSnapshotEncoder.Encode(snap);
        var actualNode = JsonNode.Parse(JsonSerializer.Serialize(actual, GraphRootsJson.Portable));
        var expectedNode = JsonNode.Parse(doc.RootElement.GetProperty("expectedGraphQlInput").GetRawText());
        Assert.True(JsonNode.DeepEquals(expectedNode, actualNode),
            $"Expected: {expectedNode?.ToJsonString()}\nActual: {actualNode?.ToJsonString()}");
    }

    [Fact]
    public void SnapshotPaginator_PagesAcrossAll10SectionsAndDetectsOversizedNode()
    {
        var v1 = Guid.Parse("11111111-1111-5111-8111-111111111111");
        var v2 = Guid.Parse("22222222-2222-5222-8222-222222222222");
        var snapshot = new ImportSnapshot
        {
            Documents =
            [
                new ImportDocument { DocumentId = "d1", VersionId = v1, Origin = GraphOrigins.Grasshopper, IsNested = false },
                new ImportDocument { DocumentId = "d2", VersionId = v2, Origin = GraphOrigins.Grasshopper, IsNested = true },
            ],
            Nodes =
            [
                new ImportNode { DocumentId = "d1", VersionId = v1, NodeId = "n1", Origin = GraphOrigins.Grasshopper, TypeId = "t1", Kind = NodeKinds.Operator },
                new ImportNode { DocumentId = "d1", VersionId = v1, NodeId = "n2", Origin = GraphOrigins.Grasshopper, TypeId = "t1", Kind = NodeKinds.Group },
                new ImportNode { DocumentId = "d2", VersionId = v2, NodeId = "n3", Origin = GraphOrigins.Grasshopper, TypeId = "t1", Kind = NodeKinds.Parameter },
            ],
            Ports =
            [
                new ImportPort { DocumentId = "d1", VersionId = v1, NodeId = "n1", PortId = "p1", Direction = PortDirections.Out },
                new ImportPort { DocumentId = "d2", VersionId = v2, NodeId = "n3", PortId = "p2", Direction = PortDirections.In },
            ],
            Edges =
            [
                new ImportEdge { DocumentId = "d1", VersionId = v1, SourcePortId = "p1", TargetPortId = "p2" },
            ],
            GroupMemberships =
            [
                new ImportGroupMembership { VersionId = v1, MemberNodeId = "n1", GroupNodeId = "n2" },
            ],
            Nests =
            [
                new ImportNest { ParentDocumentId = "d1", ParentVersionId = v1, ChildDocumentId = "d2", ChildVersionId = v2 },
            ],
            Libraries =
            [
                new ImportLibrary { Origin = GraphOrigins.Grasshopper, LibraryId = "lib1", Name = "Core" },
            ],
            LibraryVersions =
            [
                new ImportLibraryVersion { Origin = GraphOrigins.Grasshopper, LibraryId = "lib1", Version = "1.0" },
            ],
            NodeTypes =
            [
                new ImportNodeType { Origin = GraphOrigins.Grasshopper, TypeId = "t1", LibraryId = "lib1", Version = "1.0" },
            ],
            UsedBy =
            [
                new ImportUsedBy { Origin = GraphOrigins.Grasshopper, LibraryId = "lib1", Version = "1.0", DocumentId = "d1", VersionId = v1 },
            ],
        };

        var seenSections = new HashSet<string>();
        string? cursor = null;
        int safety = 0;
        do
        {
            var page = SnapshotPaginator.ReadPage(
                snapshot,
                cursor,
                maxPageBytes: 350,
                (sec, items, next, more) => new { section = sec, items, nextCursor = next, hasMore = more, snapshotToken = "tok" });
            Assert.False(page.SingleItemTooLarge);
            Assert.True(page.SerializedEnvelopeBytes <= 350, $"Exceeded byte cap: {page.SerializedEnvelopeBytes}");
            seenSections.Add(page.SectionName);
            cursor = page.NextCursor;
            Assert.True(++safety < 50);
        } while (cursor != null);

        Assert.Equal(10, seenSections.Count);

        // Single 600 KiB script node signals SingleItemTooLarge
        var bigSnapshot = new ImportSnapshot
        {
            Documents = [new ImportDocument { DocumentId = "d1", VersionId = v1, Origin = GraphOrigins.Grasshopper, IsNested = false }],
            Nodes =
            [
                new ImportNode
                {
                    DocumentId = "d1",
                    VersionId = v1,
                    NodeId = "big",
                    Origin = GraphOrigins.Grasshopper,
                    TypeId = "t1",
                    Kind = NodeKinds.Operator,
                    Source = new string('x', 615_000),
                },
            ],
        };
        var bigPage = SnapshotPaginator.ReadPage(
            bigSnapshot,
            rawCursor: "1:0",
            maxPageBytes: GraphRootsConstants.DefaultMaxPageBytes,
            (sec, items, next, more) => new { section = sec, items, nextCursor = next, hasMore = more, snapshotToken = "tok" });
        Assert.True(bigPage.SingleItemTooLarge);
    }

    [Fact]
    public void ReadPage_WireEnvelope_RespectsTightAnd512KiBBoundaries()
    {
        var v1 = CanonicalVersionHasher.FromFileBytes("snap-wire"u8);
        var nodes = new System.Collections.Generic.List<ImportNode>();
        for (int i = 0; i < 6; i++)
        {
            nodes.Add(new ImportNode
            {
                DocumentId = "d1",
                VersionId = v1,
                NodeId = $"n-{i}",
                Origin = GraphOrigins.Grasshopper,
                TypeId = "t1",
                Kind = NodeKinds.Operator,
                Source = new string('s', 160),
            });
        }
        var snap = new ImportSnapshot
        {
            Documents = [new ImportDocument { DocumentId = "d1", VersionId = v1, Origin = GraphOrigins.Grasshopper }],
            Nodes = nodes,
        };

        string? cursor = "1:0";
        int seenNodes = 0;
        for (int guard = 0; guard < 12; guard++)
        {
            var page = SnapshotPaginator.ReadPage(
                snap,
                rawCursor: cursor,
                maxPageBytes: 600,
                (sec, pageItems, next, more, bytes) => new
                {
                    success = true,
                    data = new
                    {
                        snapshotToken = "tok-tight",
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
            Assert.True(actualBytes <= 600);
            if (page.SectionName == "nodes")
                seenNodes += page.Items.Count;
            if (!page.HasMore || page.SectionName != "nodes")
                break;
            cursor = page.NextCursor;
        }
        Assert.Equal(nodes.Count, seenNodes);

        var boundarySnap = new ImportSnapshot
        {
            Documents = [new ImportDocument { DocumentId = "d1", VersionId = v1, Origin = GraphOrigins.Grasshopper }],
            Nodes =
            [
                new ImportNode { DocumentId = "d1", VersionId = v1, NodeId = "b1", Origin = GraphOrigins.Grasshopper, TypeId = "t1", Kind = NodeKinds.Operator, Source = new string('a', 260_000) },
                new ImportNode { DocumentId = "d1", VersionId = v1, NodeId = "b2", Origin = GraphOrigins.Grasshopper, TypeId = "t1", Kind = NodeKinds.Operator, Source = new string('b', 264_000) },
            ],
        };
        var bPage = SnapshotPaginator.ReadPage(
            boundarySnap,
            rawCursor: "1:0",
            maxPageBytes: GraphRootsConstants.DefaultMaxPageBytes,
            (sec, pageItems, next, more, bytes) => new
            {
                success = true,
                data = new
                {
                    snapshotToken = "tok-512k",
                    section = sec,
                    items = pageItems,
                    nextCursor = next,
                    hasMore = more,
                    serializedUtf8Bytes = bytes,
                },
            });
        Assert.False(bPage.SingleItemTooLarge);
        Assert.Single(bPage.Items);
        Assert.True(bPage.HasMore);
        Assert.Equal("1:1", bPage.NextCursor);
        Assert.Equal(bPage.SerializedEnvelopeBytes, System.Text.Encoding.UTF8.GetByteCount(bPage.SerializedWireJson!));
        Assert.True(bPage.SerializedEnvelopeBytes <= GraphRootsConstants.DefaultMaxPageBytes);
    }

    [Fact]
    public void ReadPage_WireEnvelope_DecimalRollover999To1000MatchesEmbeddedSerializedUtf8Bytes()
    {
        var v1 = CanonicalVersionHasher.FromFileBytes("snap-dec"u8);
        var sawUnder1000 = false;
        var sawAtLeast1000 = false;
        for (var padLen = 620; padLen <= 820; padLen++)
        {
            var snap = new ImportSnapshot
            {
                Documents = [new ImportDocument { DocumentId = "d1", VersionId = v1, Origin = GraphOrigins.Grasshopper }],
                Nodes =
                [
                    new ImportNode
                    {
                        DocumentId = "d1",
                        VersionId = v1,
                        NodeId = "n-dec",
                        Origin = GraphOrigins.Grasshopper,
                        TypeId = "t1",
                        Kind = NodeKinds.Operator,
                        Source = new string('x', padLen),
                    },
                ],
            };
            var page = SnapshotPaginator.ReadPage(
                snap,
                rawCursor: "1:0",
                maxPageBytes: GraphRootsConstants.DefaultMaxPageBytes,
                (sec, pageItems, next, more, bytes) => new
                {
                    success = true,
                    data = new
                    {
                        snapshotToken = "tok-dec",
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
}
