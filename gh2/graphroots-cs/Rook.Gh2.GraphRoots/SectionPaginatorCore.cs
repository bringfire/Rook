using System.Collections;
using System.Text;
using System.Text.Json;

namespace Rook.Gh2.GraphRoots;

/// <summary>
/// Shared O(N) byte-bounded section paginator verifying exact serialized wire JSON size against maxPageBytes.
/// </summary>
internal static class SectionPaginatorCore
{
    public sealed record PageResult(
        string SectionName,
        IReadOnlyList<object> Items,
        bool HasMore,
        string? NextCursor,
        bool SingleItemTooLarge,
        int SerializedEnvelopeBytes,
        string SerializedWireJson);

    public static PageResult ReadPage(
        IReadOnlyList<string> sectionOrder,
        IReadOnlyList<IList> sections,
        int startSectionIndex,
        int startOffset,
        int maxPageBytes,
        Func<string, IReadOnlyList<object>, string?, bool, int, object> wireEnvelopeFactory,
        JsonSerializerOptions opts)
    {
        var effectiveMax = maxPageBytes > 0 ? maxPageBytes : GraphRootsConstants.DefaultMaxPageBytes;

        (string Json, int Bytes) SerializeExact(string secName, IReadOnlyList<object> items, string? nextCur, bool more)
        {
            var byteGuess = 0;
            string json = "";
            var byteLen = 0;
            for (var attempt = 0; attempt < 6; attempt++)
            {
                json = JsonSerializer.Serialize(wireEnvelopeFactory(secName, items, nextCur, more, byteGuess), opts);
                byteLen = Encoding.UTF8.GetByteCount(json);
                if (byteLen == byteGuess)
                    break;
                byteGuess = byteLen;
            }
            return (json, byteLen);
        }

        (bool HasMore, string? NextCursor) ComputeNext(int secIdx, int nextOffset)
        {
            var s = secIdx;
            var o = nextOffset;
            while (s < sectionOrder.Count && o >= sections[s].Count)
            {
                s++;
                o = 0;
            }
            if (s >= sectionOrder.Count)
                return (false, null);
            return (true, $"{s}:{o}");
        }

        var secIdx = startSectionIndex;
        var offset = startOffset;
        while (secIdx < sectionOrder.Count && offset >= sections[secIdx].Count)
        {
            secIdx++;
            offset = 0;
        }

        if (secIdx >= sectionOrder.Count)
        {
            var (emptyJson, emptyBytes) = SerializeExact(sectionOrder[^1], Array.Empty<object>(), null, false);
            return new PageResult(sectionOrder[^1], Array.Empty<object>(), false, null, false, emptyBytes, emptyJson);
        }

        var secName = sectionOrder[secIdx];
        var list = sections[secIdx];

        // Measure base wire envelope size once (worst-case nextCursor placeholder avoids cursor-length underestimates)
        var worstCursor = $"{sectionOrder.Count}:{list.Count + 1}";
        var (_, baseEnvelopeBytes) = SerializeExact(secName, Array.Empty<object>(), worstCursor, true);

        var pageItems = new List<object>();
        var idx = offset;
        var accumulatedItemBytes = 0;

        while (idx < list.Count)
        {
            var candidate = list[idx]!;
            var itemBytes = JsonSerializer.SerializeToUtf8Bytes(candidate, opts).Length;
            var commaBytes = pageItems.Count > 0 ? 1 : 0;
            var projected = baseEnvelopeBytes + accumulatedItemBytes + commaBytes + itemBytes;

            if (pageItems.Count == 0 && projected > effectiveMax - 16)
            {
                var singleList = new List<object>(1) { candidate };
                var (singleMore, singleCur) = ComputeNext(secIdx, idx + 1);
                var (_, singleBytes) = SerializeExact(secName, singleList, singleCur, singleMore);
                if (singleBytes > effectiveMax)
                {
                    return new PageResult(secName, Array.Empty<object>(), false, null, true, singleBytes, "");
                }

                pageItems.Add(candidate);
                accumulatedItemBytes = itemBytes;
                idx++;
                break;
            }

            if (projected > effectiveMax)
            {
                break;
            }

            pageItems.Add(candidate);
            accumulatedItemBytes += commaBytes + itemBytes;
            idx++;
        }

        var (hasMore, nextCursor) = ComputeNext(secIdx, idx);
        var (finalJson, finalBytes) = SerializeExact(secName, pageItems, nextCursor, hasMore);

        while (pageItems.Count > 1 && finalBytes > effectiveMax)
        {
            pageItems.RemoveAt(pageItems.Count - 1);
            idx--;
            (hasMore, nextCursor) = ComputeNext(secIdx, idx);
            (finalJson, finalBytes) = SerializeExact(secName, pageItems, nextCursor, hasMore);
        }

        if (pageItems.Count == 1 && finalBytes > effectiveMax)
        {
            return new PageResult(secName, Array.Empty<object>(), false, null, true, finalBytes, "");
        }

        return new PageResult(secName, pageItems, hasMore, nextCursor, false, finalBytes, finalJson);
    }
}
