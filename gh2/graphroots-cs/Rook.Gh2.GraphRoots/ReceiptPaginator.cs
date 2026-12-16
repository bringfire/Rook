using System.Collections;
using System.Text.Json;

namespace Rook.Gh2.GraphRoots;

/// <summary>
/// Byte-bounded page slicer over all 7 ExecutionReceipt sections honoring exact wire envelope+row byte budgets.
/// </summary>
public static class ReceiptPaginator
{
    public static readonly string[] SectionOrder =
    [
        "executionHeader",
        "inputs",
        "rhinoRefs",
        "deletedRhinoGuids",
        "bakedArtifacts",
        "preservedArtifactIds",
        "preservedRhinoGuids",
    ];

    public sealed record ReceiptCursor(int SectionIndex, int ItemOffset)
    {
        public string Encode() => $"{SectionIndex}:{ItemOffset}";

        public static bool TryDecode(string? raw, out ReceiptCursor? cursor)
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
            cursor = new ReceiptCursor(sec, off);
            return true;
        }
    }

    public sealed record ReceiptPageResult(
        string SectionName,
        IReadOnlyList<object> Items,
        bool HasMore,
        string? NextCursor,
        bool SingleItemTooLarge,
        int SerializedEnvelopeBytes,
        string SerializedWireJson = "");

    public static ReceiptPageResult ReadPage(
        ExecutionReceipt receipt,
        string? rawCursor,
        int maxPageBytes,
        Func<string, IReadOnlyList<object>, string?, bool, object> envelopeFactory,
        JsonSerializerOptions? serializerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(envelopeFactory);
        return ReadPage(
            receipt,
            rawCursor,
            maxPageBytes,
            (sec, items, next, more, _) => envelopeFactory(sec, items, next, more),
            serializerOptions);
    }

    public static ReceiptPageResult ReadPage(
        ExecutionReceipt receipt,
        string? rawCursor,
        int maxPageBytes,
        Func<string, IReadOnlyList<object>, string?, bool, int, object> wireEnvelopeFactory,
        JsonSerializerOptions? serializerOptions = null)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(wireEnvelopeFactory);

        var opts = serializerOptions ?? GraphRootsJson.Portable;
        ReceiptCursor cursor;
        if (string.IsNullOrWhiteSpace(rawCursor))
        {
            cursor = new ReceiptCursor(0, 0);
        }
        else if (!ReceiptCursor.TryDecode(rawCursor, out var decoded) || decoded == null)
        {
            throw GraphRootsValidationException.InvalidArgument($"Invalid receipt cursor '{rawCursor}'.");
        }
        else
        {
            cursor = decoded;
        }

        IReadOnlyList<IList> sections =
        [
            new List<ExecutionReceiptHeader> { receipt.ToHeader() },
            AsList(receipt.Inputs),
            AsList(receipt.RhinoRefs),
            AsList(receipt.DeletedRhinoGuids),
            AsList(receipt.BakedArtifacts),
            AsList(receipt.PreservedArtifactIds),
            AsList(receipt.PreservedRhinoGuids),
        ];

        var res = SectionPaginatorCore.ReadPage(
            SectionOrder,
            sections,
            cursor.SectionIndex,
            cursor.ItemOffset,
            maxPageBytes,
            wireEnvelopeFactory,
            opts);

        return new ReceiptPageResult(
            res.SectionName,
            res.Items,
            res.HasMore,
            res.NextCursor,
            res.SingleItemTooLarge,
            res.SerializedEnvelopeBytes,
            res.SerializedWireJson);
    }

    private static IList AsList<T>(IReadOnlyList<T> src) => src is IList list ? list : src.ToList();
}
