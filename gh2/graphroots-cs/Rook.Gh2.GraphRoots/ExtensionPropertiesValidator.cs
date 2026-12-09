using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Rook.Gh2.GraphRoots;

/// <summary>
/// Mirrors GraphRoots.GraphDb.DbExtensionProperties normalization and collision rules.
/// </summary>
public static partial class ExtensionPropertiesValidator
{
    public const string PropertyName = "Extensions";

    private static readonly Regex KeyPattern = MyKeyRegex();

    private static readonly string[] ReservedNames =
    [
        "schemaVersion",
        "createdAt",
        "updatedAt",
        "ElementId",
        "Labels",
        "Type",
        "StartNodeElementId",
        "EndNodeElementId",
        PropertyName,
    ];

    private static readonly Dictionary<string, HashSet<string>> CoreNamesByEntity = new(StringComparer.Ordinal)
    {
        ["Document"] = MakeCoreSet(["DocumentId", "VersionId", "Origin", "FileName", "FilePath", "IsNested", "FileCreationTimeUtc", "FileLastWriteTimeUtc", "Committed"]),
        ["Node"] = MakeCoreSet(["VersionId", "NodeId", "Origin", "TypeId", "Name", "NickName", "Kind", "Locked", "X", "Y", "Source", "Language", "Text"]),
        ["Port"] = MakeCoreSet(["VersionId", "PortId", "Name", "Direction", "Access"]),
        ["Edge"] = MakeCoreSet(["VersionId", "SourcePortId", "TargetPortId", "SourceName", "TargetName"]),
        ["Library"] = MakeCoreSet(["Origin", "LibraryId", "Name", "Author"]),
        ["LibraryVersion"] = MakeCoreSet(["Origin", "LibraryId", "Version", "AssemblyVersion", "Name", "Author"]),
        ["NodeType"] = MakeCoreSet(["Origin", "TypeId", "Name"]),
    };

    private static HashSet<string> MakeCoreSet(IEnumerable<string> fields)
    {
        var set = new HashSet<string>(ReservedNames, StringComparer.OrdinalIgnoreCase);
        foreach (var f in fields)
            set.Add(f);
        return set;
    }

    public static IReadOnlySet<string> CorePropertyNames(string entityTypeName)
    {
        if (!CoreNamesByEntity.TryGetValue(entityTypeName, out var set))
            throw new ArgumentException($"Unknown GraphRoots entity type '{entityTypeName}'.", nameof(entityTypeName));
        return set;
    }

    public static bool IsValidKey([NotNullWhen(true)] string? key) =>
        !string.IsNullOrWhiteSpace(key) && KeyPattern.IsMatch(key);

    public static void ValidateKey(string? key, IReadOnlySet<string>? corePropertyNames = null)
    {
        if (!IsValidKey(key))
        {
            throw GraphRootsValidationException.InvalidArgument(
                $"Extension key '{key}' must match 'prefix.localName' with a lowercase namespace (e.g. gh.componentGuid).");
        }

        var localName = key![(key.LastIndexOf('.') + 1)..];
        if (corePropertyNames != null && (corePropertyNames.Contains(key) || corePropertyNames.Contains(localName)))
        {
            throw GraphRootsValidationException.InvalidArgument(
                $"Extension key '{key}' collides with a core property name.");
        }
    }

    public static void ValidateAndFlatten(
        IDictionary<string, object?>? extensions,
        IReadOnlySet<string> corePropertyNames,
        IDictionary<string, object> target)
    {
        if (extensions == null || extensions.Count == 0)
            return;

        foreach (var kvp in extensions)
        {
            ValidateKey(kvp.Key, corePropertyNames);
            if (kvp.Value == null)
                continue;
            var normalized = NormalizeValue(kvp.Value);
            if (normalized != null)
                target[kvp.Key] = normalized;
        }
    }

    public static object? NormalizeValue(object value)
    {
        if (value is JsonElement el)
            return NormalizeJsonElement(el);

        if (value is Guid guid)
            return guid.ToString("D");

        if (value is string or bool)
            return value;

        if (value is byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal)
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);

        if (value is IDictionary)
            throw GraphRootsValidationException.InvalidArgument(
                "Extension values cannot be JSON objects; use a scalar or an array of scalars.");

        if (value is IEnumerable enumerable and not string)
        {
            var list = new List<object>();
            foreach (var item in enumerable)
            {
                if (item == null)
                    throw GraphRootsValidationException.InvalidArgument("Extension arrays cannot contain null.");
                if (item is IDictionary || (item is IEnumerable and not string))
                    throw GraphRootsValidationException.InvalidArgument("Extension arrays cannot contain nested objects or arrays.");
                if (item is JsonElement jeItem && (jeItem.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Null or JsonValueKind.Undefined))
                    throw GraphRootsValidationException.InvalidArgument("Extension arrays cannot contain null, nested objects, or nested arrays.");
                var norm = NormalizeValue(item);
                if (norm == null)
                    throw GraphRootsValidationException.InvalidArgument("Extension arrays cannot contain null.");
                list.Add(norm);
            }
            return list;
        }

        throw GraphRootsValidationException.InvalidArgument($"Unsupported extension value type '{value.GetType().Name}'.");
    }

    private static object? NormalizeJsonElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.String => el.GetString()!,
        JsonValueKind.Number => el.GetDouble(),
        JsonValueKind.Object => throw GraphRootsValidationException.InvalidArgument(
            "Extension values cannot be JSON objects; use a scalar or an array of scalars."),
        JsonValueKind.Array => NormalizeJsonArray(el),
        _ => throw GraphRootsValidationException.InvalidArgument($"Unsupported JSON extension kind '{el.ValueKind}'."),
    };

    private static List<object> NormalizeJsonArray(JsonElement array)
    {
        var list = new List<object>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                throw GraphRootsValidationException.InvalidArgument("Extension arrays cannot contain null.");
            if (item.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                throw GraphRootsValidationException.InvalidArgument("Extension arrays cannot contain nested objects or arrays.");
            list.Add(NormalizeJsonElement(item)!);
        }
        return list;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9]*\.[A-Za-z0-9][A-Za-z0-9._-]*$", RegexOptions.Compiled)]
    private static partial Regex MyKeyRegex();
}
