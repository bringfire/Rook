using System.Collections;
using System.Text.Json;

namespace Rook.Gh2.GraphRoots;

/// <summary>
/// Byte-bounded page slicer over all 10 ImportSnapshot arrays honoring exact wire envelope+row byte budgets.
/// </summary>
public static class SnapshotPaginator
{
    public static readonly string[] SectionOrder =
    [
        "documents",
        "nodes",
        "ports",
        "edges",
        "groupMemberships",
        "nests",
        "libraries",
        "libraryVersions",
        "nodeTypes",
        "usedBy",
    ];

    public sealed record SnapshotCursor(int SectionIndex, int ItemOffset)
    {
        public string Encode() => $"{SectionIndex}:{ItemOffset}";

        public static bool TryDecode(string? raw, out SnapshotCursor? cursor)
        {
            cursor = null;
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            var parts = raw.Split(':');
            if (parts.Length != 2 ||
                !int.TryParse(parts[0], out var sec) ||
                !int.TryParse(parts[1], out var off) ||
                sec < 0 || sec >= SectionOrder.Length || off < 0)
            {
                return false;
            }
            cursor = new SnapshotCursor(sec, off);
            return true;
        }
    }

    public sealed record SnapshotPageResult(
        string SectionName,
        IReadOnlyList<object> Items,
        bool HasMore,
        string? NextCursor,
        bool SingleItemTooLarge,
        int SerializedEnvelopeBytes,
        string SerializedWireJson = "");

    public static SnapshotPageResult ReadPage(
        ImportSnapshot snapshot,
        string? rawCursor,
        int maxPageBytes,
        Func<string, IReadOnlyList<object>, string?, bool, object> envelopeFactory,
        JsonSerializerOptions? serializerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(envelopeFactory);
        return ReadPage(
            snapshot,
            rawCursor,
            maxPageBytes,
            (sec, items, next, more, _) => envelopeFactory(sec, items, next, more),
            serializerOptions);
    }

    public static SnapshotPageResult ReadPage(
        ImportSnapshot snapshot,
        string? rawCursor,
        int maxPageBytes,
        Func<string, IReadOnlyList<object>, string?, bool, int, object> wireEnvelopeFactory,
        JsonSerializerOptions? serializerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(wireEnvelopeFactory);

        var opts = serializerOptions ?? GraphRootsJson.Portable;
        SnapshotCursor cursor;
        if (string.IsNullOrWhiteSpace(rawCursor))
        {
            cursor = new SnapshotCursor(0, 0);
        }
        else if (!SnapshotCursor.TryDecode(rawCursor, out var decoded) || decoded == null)
        {
            throw GraphRootsValidationException.InvalidArgument($"Invalid snapshot cursor '{rawCursor}'.");
        }
        else
        {
            cursor = decoded;
        }

        IReadOnlyList<IList> sections =
        [
            (IList)snapshot.Documents,
            (IList)snapshot.Nodes,
            (IList)snapshot.Ports,
            (IList)snapshot.Edges,
            (IList)snapshot.GroupMemberships,
            (IList)snapshot.Nests,
            (IList)snapshot.Libraries,
            (IList)snapshot.LibraryVersions,
            (IList)snapshot.NodeTypes,
            (IList)snapshot.UsedBy,
        ];

        var res = SectionPaginatorCore.ReadPage(
            SectionOrder,
            sections,
            cursor.SectionIndex,
            cursor.ItemOffset,
            maxPageBytes,
            wireEnvelopeFactory,
            opts);

        return new SnapshotPageResult(
            res.SectionName,
            res.Items,
            res.HasMore,
            res.NextCursor,
            res.SingleItemTooLarge,
            res.SerializedEnvelopeBytes,
            res.SerializedWireJson);
    }
}
