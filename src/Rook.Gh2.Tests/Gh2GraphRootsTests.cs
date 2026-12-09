using System;
using System.Collections.Generic;
using Rook.Gh2.GraphRoots;
using Xunit;

namespace Rook.Gh2.Tests;

public sealed class Gh2GraphRootsTests
{
    [Fact]
    public void CanonicalVersionHasher_IsOrderIndependentAcrossPermutations()
    {
        var n1 = new CanonicalVersionHasher.CanonicalNode("a", "t1", NodeKinds.Operator, "Add", null, false, false, 10f, 20f, null, null, null, null, null);
        var n2 = new CanonicalVersionHasher.CanonicalNode("b", "t2", NodeKinds.Parameter, "Slider", "S1", false, true, 1f, 2f, null, null, null, null, null);

        var p1 = new CanonicalVersionHasher.CanonicalPort("p1", "a", PortDirections.In, "tree", "A", null);
        var p2 = new CanonicalVersionHasher.CanonicalPort("b", "b", PortDirections.Out, "item", "S1", null);

        var e1 = new CanonicalVersionHasher.CanonicalEdge("b", "p1", 0, null, null);
        var g1 = new CanonicalVersionHasher.CanonicalGroup("g1", "Red", null, ["b", "a"]);
        var g1Permuted = new CanonicalVersionHasher.CanonicalGroup("g1", "Red", null, ["a", "b"]);
        var l1 = new CanonicalVersionHasher.CanonicalLibraryVersion("lib1", "1.0", "1.0");

        var v1 = CanonicalVersionHasher.ComputeLiveDocumentVersionId([n1, n2], [p1, p2], [e1], [g1], [l1]);
        var v2 = CanonicalVersionHasher.ComputeLiveDocumentVersionId([n2, n1], [p2, p1], [e1], [g1Permuted], [l1]);
        Assert.Equal(v1, v2);
    }

    [Fact]
    public void SnapshotPaginator_EnforcesStrictEnvelopeBudgetAndOversizedSignal()
    {
        var v1 = Guid.NewGuid();
        var nodes = new List<ImportNode>();
        for (var i = 0; i < 6; i++)
        {
            nodes.Add(new ImportNode
            {
                DocumentId = "doc1",
                VersionId = v1,
                NodeId = $"n-{i}",
                Origin = GraphOrigins.Grasshopper,
                TypeId = "t1",
                Kind = NodeKinds.Operator,
                Source = new string((char)('a' + i), 120),
            });
        }
        var snap = new ImportSnapshot
        {
            Documents = [new ImportDocument { DocumentId = "doc1", VersionId = v1, Origin = GraphOrigins.Grasshopper, IsNested = false }],
            Nodes = nodes,
        };

        var collectedNodes = 0;
        string? cursor = null;
        do
        {
            var page = SnapshotPaginator.ReadPage(
                snap,
                cursor,
                maxPageBytes: 420,
                (sec, items, next, more) => new { section = sec, items, nextCursor = next, hasMore = more, snapshotToken = "t" });
            Assert.False(page.SingleItemTooLarge);
            Assert.True(page.SerializedEnvelopeBytes <= 420);
            if (page.SectionName == "nodes")
                collectedNodes += page.Items.Count;
            cursor = page.NextCursor;
        } while (cursor != null);

        Assert.Equal(6, collectedNodes);
    }

    [Fact]
    public void FileBytesBasis_SaveVsSaveCopyYieldDistinctFileHashesAndUuids()
    {
        byte[] bytes1 = System.Text.Encoding.UTF8.GetBytes("saved-v1");
        byte[] bytesCopy = System.Text.Encoding.UTF8.GetBytes("saved-copy");

        var mainSha = CanonicalVersionHasher.Sha256Hex(bytes1);
        var copySha = CanonicalVersionHasher.Sha256Hex(bytesCopy);
        var mainVer = CanonicalVersionHasher.FromFileBytes(bytes1);
        var copyVer = CanonicalVersionHasher.FromFileBytes(bytesCopy);

        Assert.NotEqual(mainSha, copySha);
        Assert.NotEqual(mainVer, copyVer);
        Assert.Equal(mainVer, CanonicalVersionHasher.FromFileBytes(bytes1));
    }

    [Fact]
    public void RealFixtures_SharedClustersAndTopologyValidateAndMatchPortableClusterVersionIds()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? repoRoot = null;
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "gh2", "contracts", "limits.json")))
            {
                repoRoot = dir.FullName;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(repoRoot);

        string topoPath = Path.Combine(repoRoot!, "gh2", "contracts", "graphroots-vectors", "fixtures", "phase3_topology.ghz");
        string sharedPath = Path.Combine(repoRoot!, "gh2", "contracts", "graphroots-vectors", "fixtures", "phase3_shared_clusters.ghz");
        Assert.True(File.Exists(topoPath), $"Missing required fixture: {topoPath}");
        Assert.True(File.Exists(sharedPath), $"Missing required fixture: {sharedPath}");

        var lim = Rook.Gh2.Reader.Limits.Parse(File.ReadAllBytes(Path.Combine(repoRoot!, "gh2", "contracts", "limits.json")));
        var tbl = Rook.Gh2.Reader.ExaminedTypesTable.Parse(File.ReadAllBytes(Path.Combine(repoRoot!, "gh2", "contracts", "examined-types-table.json")));

        foreach (var path in new[] { topoPath, sharedPath })
        {
            byte[] raw = File.ReadAllBytes(path);
            var outcome = Rook.Gh2.Reader.GhzReader.ExtractTopology(new MemoryStream(raw), tbl, lim);
            Assert.Null(outcome.Refusal);
            Assert.NotNull(outcome.CanonicalJson);

            var snapshot = Gh2TopologySnapshotMapper.MapToImportSnapshot(
                outcome.CanonicalJson!,
                raw,
                filePath: path,
                includeExtensions: true);
            ImportSnapshotValidator.Validate(snapshot);

            if (path == sharedPath)
            {
                var rootDoc = snapshot.Documents.Single(d => d.IsNested != true);
                var nestedDocs = snapshot.Documents.Where(d => d.IsNested == true).ToList();
                Assert.Single(nestedDocs);
                string childVer = nestedDocs[0].VersionId.ToString("D");

                var parentClusterNodes = snapshot.Nodes
                    .Where(n => n.VersionId == rootDoc.VersionId
                                && n.Extensions != null
                                && n.Extensions.ContainsKey("gh.clusterVersionId"))
                    .ToList();
                Assert.Equal(2, parentClusterNodes.Count);
                foreach (var pNode in parentClusterNodes)
                    Assert.Equal(childVer, pNode.Extensions!["gh.clusterVersionId"]?.ToString());
            }
        }
    }
}
