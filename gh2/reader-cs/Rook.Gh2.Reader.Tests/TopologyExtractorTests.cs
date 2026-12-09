using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    public sealed class TopologyExtractorTests
    {
        private static string? FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "gh2", "contracts", "limits.json")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            return null;
        }

        [Fact]
        public void ExtractTopology_RefusesNonZipIdenticallyToInspect()
        {
            byte[] junk = Encoding.ASCII.GetBytes("not a zip archive");
            Limits lim = TestLimits.Default;
            ExaminedTypesTable tbl = Ghz.Table;

            InspectionOutcome outcome = GhzReader.ExtractTopology(new MemoryStream(junk), tbl, lim);
            Ghz.AssertRefused(outcome, "not_a_zip");
        }

        [Fact]
        public void ExtractTopology_ResolvesBothParentSharedClusterToSingleAncestorDocument()
        {
            // Parent0 ("/0") carries shared nested doc H0; Parent1 ("/1") and Parent2 ("/2") BOTH hold
            // hash-only Cluster objects bound to H0!
            string h0 = "11111111-1111-1111-1111-111111111111";
            string h1 = "22222222-2222-2222-2222-222222222222";
            string h2 = "33333333-3333-3333-3333-333333333333";

            N doc = Ghz.Document(
                Ghz.ClusterObj(1, h0, Ghz.InnerDocument(Ghz.PlainObj(10))),
                Ghz.ClusterObj(2, h1, Ghz.InnerDocument(Ghz.ClusterObj(20, h0))),
                Ghz.ClusterObj(3, h2, Ghz.InnerDocument(Ghz.ClusterObj(30, h0))));

            byte[] file = Ghz.File(doc);
            InspectionOutcome outcome = GhzReader.ExtractTopology(new MemoryStream(file), Ghz.Table, TestLimits.Default);
            string json = Ghz.AssertRead(outcome);

            using JsonDocument jdoc = JsonDocument.Parse(json);
            JsonElement root = jdoc.RootElement;
            Assert.Equal("rook.gh2.topology/1", root.GetProperty("schema").GetString());

            JsonElement docs = root.GetProperty("documents");
            Assert.Equal(4, docs.GetArrayLength()); // "", "/0", "/1", "/2"
            Assert.Equal("", docs[0].GetProperty("doc").GetString());
            Assert.Equal("/0", docs[1].GetProperty("doc").GetString());
            Assert.Equal("/1", docs[2].GetProperty("doc").GetString());
            Assert.Equal("/2", docs[3].GetProperty("doc").GetString());

            // Outer Carrier /0 stored=true; inside /1 and /2 the bound clusters reference inner_doc="/0" stored=false
            Assert.True(docs[0].GetProperty("objects")[0].GetProperty("cluster").GetProperty("stored").GetBoolean());
            Assert.Equal("/0", docs[2].GetProperty("objects")[0].GetProperty("cluster").GetProperty("inner_doc").GetString());
            Assert.False(docs[2].GetProperty("objects")[0].GetProperty("cluster").GetProperty("stored").GetBoolean());
            Assert.Equal("/0", docs[3].GetProperty("objects")[0].GetProperty("cluster").GetProperty("inner_doc").GetString());
            Assert.False(docs[3].GetProperty("objects")[0].GetProperty("cluster").GetProperty("stored").GetBoolean());
        }

        [Fact]
        public void ExtractTopology_ReadsPhase30RealFixturesWhenPresent()
        {
            string? repoRoot = FindRepoRoot();
            Assert.NotNull(repoRoot);

            string topoPath = Path.Combine(repoRoot!, "gh2", "contracts", "graphroots-vectors", "fixtures", "phase3_topology.ghz");
            string sharedPath = Path.Combine(repoRoot!, "gh2", "contracts", "graphroots-vectors", "fixtures", "phase3_shared_clusters.ghz");
            Assert.True(File.Exists(topoPath), $"Missing required fixture: {topoPath}");
            Assert.True(File.Exists(sharedPath), $"Missing required fixture: {sharedPath}");

            Limits lim = Limits.Parse(File.ReadAllBytes(Path.Combine(repoRoot, "gh2", "contracts", "limits.json")));
            ExaminedTypesTable tbl = ExaminedTypesTable.Parse(File.ReadAllBytes(Path.Combine(repoRoot, "gh2", "contracts", "examined-types-table.json")));

            // 1. Topology fixture
            InspectionOutcome topoOut = GhzReader.ExtractTopology(new MemoryStream(File.ReadAllBytes(topoPath)), tbl, lim);
            string topoJson = Ghz.AssertRead(topoOut);
            using (JsonDocument jdoc = JsonDocument.Parse(topoJson))
            {
                JsonElement root = jdoc.RootElement;
                Assert.True(root.GetProperty("plugins").GetArrayLength() >= 1);
                JsonElement rootDoc = root.GetProperty("documents")[0];
                Assert.Equal(14, rootDoc.GetProperty("objects").GetArrayLength());
                Assert.Equal(4, rootDoc.GetProperty("wires").GetArrayLength());
            }

            // 2. Shared clusters fixture
            InspectionOutcome sharedOut = GhzReader.ExtractTopology(new MemoryStream(File.ReadAllBytes(sharedPath)), tbl, lim);
            string sharedJson = Ghz.AssertRead(sharedOut);
            using (JsonDocument jdoc = JsonDocument.Parse(sharedJson))
            {
                JsonElement docs = jdoc.RootElement.GetProperty("documents");
                Assert.Equal(2, docs.GetArrayLength());
                JsonElement objs = docs[0].GetProperty("objects");
                Assert.Equal("/2", objs[2].GetProperty("cluster").GetProperty("inner_doc").GetString());
                Assert.True(objs[2].GetProperty("cluster").GetProperty("stored").GetBoolean());
                Assert.Equal("/2", objs[3].GetProperty("cluster").GetProperty("inner_doc").GetString());
                Assert.False(objs[3].GetProperty("cluster").GetProperty("stored").GetBoolean());
                Assert.Equal(2, objs[2].GetProperty("cluster").GetProperty("param_map").EnumerateObject().Count());
                Assert.Equal(2, objs[3].GetProperty("cluster").GetProperty("param_map").EnumerateObject().Count());
            }
        }
    }
}
