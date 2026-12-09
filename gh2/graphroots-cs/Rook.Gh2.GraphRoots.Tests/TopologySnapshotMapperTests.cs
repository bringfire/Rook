using System.Text;
using Xunit;

namespace Rook.Gh2.GraphRoots.Tests;

public sealed class TopologySnapshotMapperTests
{
    [Fact]
    public void MapToImportSnapshot_HandlesBothParentSharedClustersAndPreservesClusterVersionWithoutExtensions()
    {
        const string sampleTopology = """
        {
          "archive": {"format_version": 2, "sha256": "deadbeef", "size": 100},
          "documents": [
            {
              "doc": "",
              "inner_hash": null,
              "is_nested": false,
              "objects": [
                {
                  "blob_index": 0, "blob_kind": "component", "cluster": {"inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "param_map": {}, "stored": true},
                  "group": null, "hidden": false, "id": "aaaaaaaa-0000-0000-0000-000000000001", "kind": "Cluster",
                  "listen": null, "locked": false, "name": "Cluster", "nick_name": "SharedC", "pivot_hex": ["00002041", "00004041"],
                  "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                  "ports": [], "script": null, "shout": null,
                  "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": null
                },
                {
                  "blob_index": 1, "blob_kind": "component", "cluster": {"inner_doc": "/1", "inner_hash": "22222222-2222-2222-2222-222222222222", "param_map": {}, "stored": true},
                  "group": null, "hidden": false, "id": "aaaaaaaa-0000-0000-0000-000000000002", "kind": "Cluster",
                  "listen": null, "locked": false, "name": "Cluster", "nick_name": "Outer1", "pivot_hex": null,
                  "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                  "ports": [], "script": null, "shout": null,
                  "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": null
                },
                {
                  "blob_index": 2, "blob_kind": "component", "cluster": {"inner_doc": "/2", "inner_hash": "33333333-3333-3333-3333-333333333333", "param_map": {}, "stored": true},
                  "group": null, "hidden": false, "id": "aaaaaaaa-0000-0000-0000-000000000003", "kind": "Cluster",
                  "listen": null, "locked": false, "name": "Cluster", "nick_name": "Outer2", "pivot_hex": null,
                  "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                  "ports": [], "script": null, "shout": null,
                  "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": null
                }
              ],
              "wires": []
            },
            {
              "doc": "/0",
              "inner_hash": "11111111-1111-1111-1111-111111111111",
              "is_nested": true,
              "objects": [
                {
                  "blob_index": 0, "blob_kind": "parameter", "cluster": null, "group": null, "hidden": false,
                  "id": "bbbbbbbb-0000-0000-0000-000000000001", "kind": "Parameter", "listen": null, "locked": false,
                  "name": "Number", "nick_name": "X", "pivot_hex": null,
                  "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                  "ports": [{"access": "item", "cluster_mediator_id": null, "direction": "Out", "input_ids": [], "modifiers": null, "name": "X", "output_ids": [], "port_id": "bbbbbbbb-0000-0000-0000-000000000001", "rhino_ref_ids": []}],
                  "script": null, "shout": null,
                  "type_id": "00000000-1111-1111-1111-111111111111", "type_name": "Grasshopper2.Parameters.Standard.NumberParameter", "widget": null
                }
              ],
              "wires": []
            },
            {
              "doc": "/1",
              "inner_hash": "22222222-2222-2222-2222-222222222222",
              "is_nested": true,
              "objects": [
                {
                  "blob_index": 0, "blob_kind": "component", "cluster": {"inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "param_map": {"cccccccc-0000-0000-0000-000000000001": "dddddddd-0000-0000-0000-000000000001"}, "stored": false},
                  "group": null, "hidden": false, "id": "cccccccc-0000-0000-0000-000000000010", "kind": "Cluster",
                  "listen": null, "locked": false, "name": "Cluster", "nick_name": null, "pivot_hex": null,
                  "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                  "ports": [], "script": null, "shout": null,
                  "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": null
                }
              ],
              "wires": []
            },
            {
              "doc": "/2",
              "inner_hash": "33333333-3333-3333-3333-333333333333",
              "is_nested": true,
              "objects": [
                {
                  "blob_index": 0, "blob_kind": "component", "cluster": {"inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "param_map": {"eeeeeeee-0000-0000-0000-000000000001": "dddddddd-0000-0000-0000-000000000001"}, "stored": false},
                  "group": null, "hidden": false, "id": "eeeeeeee-0000-0000-0000-000000000020", "kind": "Cluster",
                  "listen": null, "locked": false, "name": "Cluster", "nick_name": null, "pivot_hex": null,
                  "plugin_id": "00000000-390c-4df5-8778-eca7227dc7cb", "plugin_name": "Grasshopper",
                  "ports": [], "script": null, "shout": null,
                  "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster", "widget": null
                }
              ],
              "wires": []
            }
          ],
          "plugins": [
            {"core": true, "id": "00000000-390c-4df5-8778-eca7227dc7cb", "name": "Grasshopper", "object_type_ids": [], "version": "9.1.26315.13001"}
          ],
          "schema": "rook.gh2.topology/1"
        }
        """;

        byte[] rawFile = Encoding.UTF8.GetBytes("sample-ghz-bytes");
        var snapFull = Gh2TopologySnapshotMapper.MapToImportSnapshot(
            Encoding.UTF8.GetBytes(sampleTopology),
            rawFile,
            filePath: @"C:\tmp\both_parent.ghz",
            includeExtensions: true);

        Assert.Equal(4, snapFull.Documents.Count);
        var sharedChild = snapFull.Documents[1];
        Assert.True(sharedChild.IsNested);

        // Expect Nests: root -> /0, root -> /1, root -> /2, /1 -> /0, /2 -> /0 (both distinct parents target SAME sharedChild!)
        Assert.Equal(5, snapFull.Nests.Count);
        var targetingShared = snapFull.Nests.Where(n => n.ChildVersionId == sharedChild.VersionId).ToList();
        Assert.Equal(3, targetingShared.Count);

        // Encodes cleanly for GraphQL ImportSnapshotInput
        var encoded = GraphQlSnapshotEncoder.Encode(snapFull);
        Assert.NotNull(encoded["documents"]);

        // Re-map with includeExtensions=false -> gh.clusterVersionId MUST still be preserved
        var snapMin = Gh2TopologySnapshotMapper.MapToImportSnapshot(
            Encoding.UTF8.GetBytes(sampleTopology),
            rawFile,
            includeExtensions: false);
        var clusterNodes = snapMin.Nodes.Where(n => n.Kind == NodeKinds.Cluster).ToList();
        Assert.All(clusterNodes, n => Assert.True(n.Extensions?.ContainsKey(WellKnownExtensionKeys.ClusterVersionId) == true));
    }

    [Fact]
    public void MapToImportSnapshot_ChildNickNameAndPortModifierChangesVersionId_WhileClonesDeduplicate()
    {
        static string BuildJson(string childNick, bool grafted)
        {
            var modJson = grafted
                ? "{\"graft\":true,\"flatten\":false,\"simplify\":false,\"reverse\":false,\"remove_nulls\":false,\"remove_empty_twigs\":false,\"remove_invalid_items\":false,\"sort\":false,\"expression_enabled\":false,\"expression_text\":null}"
                : "null";
            return $$"""
            {
              "schema": "rook.gh2.topology/1",
              "archive": { "format_version": 2, "sha256": "deadbeef", "size": 100 },
              "documents": [
                {
                  "doc": "", "inner_hash": null, "is_nested": false,
                  "objects": [
                    {
                      "blob_index": 0, "blob_kind": "component", "id": "aaaaaaaa-0000-0000-0000-000000000001",
                      "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster",
                      "kind": "Cluster", "name": "Cluster", "nick_name": "C1", "locked": false, "hidden": false,
                      "ports": [], "group": null, "script": null, "widget": null, "listen": null, "shout": null,
                      "cluster": { "inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "stored": true, "param_map": {} }
                    },
                    {
                      "blob_index": 1, "blob_kind": "component", "id": "aaaaaaaa-0000-0000-0000-000000000002",
                      "type_id": "00000000-5b8c-4ffa-b0d9-38e86ca1f51d", "type_name": "Grasshopper2.Components.Standard.Cluster",
                      "kind": "Cluster", "name": "Cluster", "nick_name": "C2", "locked": false, "hidden": false,
                      "ports": [], "group": null, "script": null, "widget": null, "listen": null, "shout": null,
                      "cluster": { "inner_doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "stored": false, "param_map": {} }
                    }
                  ],
                  "wires": []
                },
                {
                  "doc": "/0", "inner_hash": "11111111-1111-1111-1111-111111111111", "is_nested": true,
                  "objects": [
                    {
                      "blob_index": 0, "blob_kind": "parameter", "id": "bbbbbbbb-0000-0000-0000-000000000001",
                      "type_id": "00000000-1111-1111-1111-111111111111", "type_name": "Grasshopper2.Parameters.Standard.NumberParameter",
                      "kind": "Parameter", "name": "Number", "nick_name": "{{childNick}}", "locked": false, "hidden": false,
                      "ports": [{ "port_id": "bbbbbbbb-0000-0000-0000-000000000001", "direction": "Out", "access": "item", "name": "{{childNick}}", "cluster_mediator_id": null, "input_ids": [], "output_ids": [], "modifiers": {{modJson}}, "rhino_ref_ids": [] }],
                      "cluster": null, "group": null, "script": null, "widget": null, "listen": null, "shout": null
                    }
                  ],
                  "wires": []
                }
              ],
              "plugins": []
            }
            """;
        }

        byte[] raw = [1, 2, 3];
        var snapBase = Gh2TopologySnapshotMapper.MapToImportSnapshot(Encoding.UTF8.GetBytes(BuildJson("InnerNum", false)), raw);
        var snapRenamed = Gh2TopologySnapshotMapper.MapToImportSnapshot(Encoding.UTF8.GetBytes(BuildJson("RenamedMediator", false)), raw);
        var snapGrafted = Gh2TopologySnapshotMapper.MapToImportSnapshot(Encoding.UTF8.GetBytes(BuildJson("InnerNum", true)), raw);

        // Two clones in snapBase share ONE deduplicated child VersionId
        Assert.Equal(2, snapBase.Documents.Count);
        var baseChildVer = snapBase.Documents[1].VersionId;
        Assert.All(snapBase.Nodes.Where(n => n.Kind == NodeKinds.Cluster),
            c => Assert.Equal(baseChildVer.ToString("D"), c.Extensions![WellKnownExtensionKeys.ClusterVersionId]?.ToString()));

        // Renaming nick_name or flipping port modifier changes childVersionId!
        Assert.NotEqual(baseChildVer, snapRenamed.Documents[1].VersionId);
        Assert.NotEqual(baseChildVer, snapGrafted.Documents[1].VersionId);
        Assert.NotEqual(snapRenamed.Documents[1].VersionId, snapGrafted.Documents[1].VersionId);
    }
}
