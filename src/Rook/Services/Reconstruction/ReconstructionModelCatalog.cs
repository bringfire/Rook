using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Rook.Services.Reconstruction;

public sealed record ReconstructionModelEntry(
    [property: JsonPropertyName("model_id")] string ModelId,
    [property: JsonPropertyName("provider")] string Provider,
    [property: JsonPropertyName("task")] string Task,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("pipeline_roles")] string[] PipelineRoles,
    [property: JsonPropertyName("input_types")] string[] InputTypes,
    [property: JsonPropertyName("output_roles")] string[] OutputRoles,
    [property: JsonPropertyName("preferred_asset_role")] string PreferredAssetRole,
    [property: JsonPropertyName("fallback_order")] string[] FallbackOrder,
    [property: JsonPropertyName("supports_pbr")] bool SupportsPbr,
    [property: JsonPropertyName("preprocessing")] ReconstructionPreprocessingMetadata Preprocessing,
    [property: JsonPropertyName("docs_url")] string DocsUrl,
    [property: JsonPropertyName("default_texture_expected")] bool DefaultTextureExpected,
    [property: JsonPropertyName("input")] ReconstructionInputMetadata? Input = null,
    [property: JsonPropertyName("prompt")] ReconstructionPromptMetadata? Prompt = null,
    [property: JsonPropertyName("options")] ReconstructionOptionDescriptor[]? Options = null,
    [property: JsonPropertyName("display_name")] string? DisplayName = null,
    [property: JsonPropertyName("provider_model_id")] string? ProviderModelId = null,
    [property: JsonPropertyName("operation_kind")] string? OperationKind = null,
    [property: JsonPropertyName("output_topology")] string? OutputTopology = null,
    [property: JsonPropertyName("advisory_cost")] string? AdvisoryCost = null)
{
    [JsonIgnore]
    public string EffectiveProviderModelId
        => string.IsNullOrWhiteSpace(ProviderModelId) ? ModelId : ProviderModelId!;

    [JsonIgnore]
    public string EffectiveOperationKind
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(OperationKind))
                return OperationKind!;
            if (string.Equals(Task, "remove_background", StringComparison.Ordinal))
                return ReconstructionOperationKind.RemoveBackground;
            if (string.Equals(Input?.Mode, "text_only", StringComparison.Ordinal))
                return ReconstructionOperationKind.TextToModel;
            if (string.Equals(Input?.Mode, "multi_view_labeled", StringComparison.Ordinal)
                && string.Equals(Task, "multi_image_to_3d", StringComparison.Ordinal))
                return ReconstructionOperationKind.MultiviewToModel;
            return ReconstructionOperationKind.ImageToModel;
        }
    }
}

public sealed record ReconstructionPreprocessingMetadata(
    [property: JsonPropertyName("recommended")] bool Recommended,
    [property: JsonPropertyName("required")] bool Required);

/// <summary>
/// Input descriptor: the provider input <see cref="Mode"/> (e.g. <c>single_image</c>) and the
/// provider input field (<see cref="SourceField"/>, e.g. <c>image_url</c> for fal-ai/birefnet/v2, or
/// <c>input_image_url</c> for the 3D models) the source image URL is keyed under. The descriptive
/// <see cref="ViewSlots"/> (labeled multi-view) and <see cref="Array"/> (array multi-view) shapes are
/// additive metadata for a future multi-view/prompt UI; no production catalog entry uses them today
/// (exercised by synthetic fixtures only). Nullable on the entry so catalog JSON lacking an
/// <c>input</c> block still deserializes (Input == null).
/// </summary>
public sealed record ReconstructionInputMetadata(
    [property: JsonPropertyName("mode")] string? Mode,
    [property: JsonPropertyName("source_field")] string? SourceField,
    [property: JsonPropertyName("view_slots")] ReconstructionViewSlot[]? ViewSlots = null,
    [property: JsonPropertyName("array")] ReconstructionArraySpec? Array = null,
    [property: JsonPropertyName("min_views")] int MinViews = 1);

/// <summary>Labeled multi-view slot descriptor (e.g. {role:"front", field:"front_image_url", required:true}).</summary>
public sealed record ReconstructionViewSlot(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("required")] bool Required);

/// <summary>Array multi-view descriptor (a single field taking min..max images).</summary>
public sealed record ReconstructionArraySpec(
    [property: JsonPropertyName("field")] string Field,
    [property: JsonPropertyName("min")] int Min,
    [property: JsonPropertyName("max")] int Max);

/// <summary>
/// Prompt-capability descriptor for a model: whether a text prompt is <see cref="Supported"/>,
/// whether it is <see cref="Required"/>, and the prompt <see cref="Kind"/> (e.g. <c>texture</c>).
/// Additive/nullable so older catalog JSON without a <c>prompt</c> block still deserializes.
/// </summary>
public sealed record ReconstructionPromptMetadata(
    [property: JsonPropertyName("supported")] bool Supported,
    [property: JsonPropertyName("required")] bool Required,
    [property: JsonPropertyName("kind")] string? Kind);

/// <summary>
/// Bounded, structured descriptor for a single model option (e.g. generate_type / enable_pbr /
/// face_count). Consumed by the shared <see cref="ReconstructionOptionsValidator"/> and surfaced to
/// the UI via the models endpoint. <see cref="Kind"/> ∈ { "enum", "boolean", "integer" }. Additive /
/// nullable on the entry so catalog JSON without an <c>options</c> block still deserializes.
/// </summary>
public sealed record ReconstructionOptionDescriptor(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("default")] JsonNode? Default = null,
    [property: JsonPropertyName("allowed_values")] string[]? AllowedValues = null,
    [property: JsonPropertyName("min")] long? Min = null,
    [property: JsonPropertyName("max")] long? Max = null,
    [property: JsonPropertyName("step")] long? Step = null,
    [property: JsonPropertyName("ignored_when")] ReconstructionOptionIgnoredWhen? IgnoredWhen = null);

/// <summary>
/// Conditional-omit rule for an option: when the sibling option <see cref="Key"/> equals
/// <see cref="EqualsValue"/>, this option is ignored (omitted from the submit payload). The C#
/// property is <c>EqualsValue</c> (not <c>Equals</c>, which would collide with the record's
/// synthesized equality members); the JSON key remains <c>equals</c>.
/// </summary>
public sealed record ReconstructionOptionIgnoredWhen(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("equals")] JsonNode? EqualsValue);

public sealed class ReconstructionModelCatalog
{
    private static readonly HashSet<string> ReservedWireOptionKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "input",
        "inputs",
        "model",
        "prompt",
        "original_model_task_id",
        "format",
        "type",
        "file",
        "files",
        "task_id",
        "image_url",
        "input_image_url",
        "back_image_url",
        "left_image_url",
        "right_image_url",
        "top_image_url",
        "bottom_image_url",
        "left_front_image_url",
        "right_front_image_url",
    };

    private static readonly HashSet<string> ValidOptionKinds = new(StringComparer.Ordinal)
    {
        "enum", "boolean", "integer", "string",
    };

    private readonly IReadOnlyList<ReconstructionModelEntry> _models;

    private ReconstructionModelCatalog(
        IReadOnlyList<ReconstructionModelEntry> models,
        IReadOnlyList<string>? warnings = null)
    {
        _models = models;
        Warnings = warnings ?? Array.Empty<string>();
    }

    public IReadOnlyList<string> Warnings { get; }

    public static ReconstructionModelCatalog FromJson(string json)
    {
        var envelope = DeserializeCatalog(json);
        return new ReconstructionModelCatalog(envelope.Models);
    }

    internal static IReadOnlyList<string> ReadEmbeddedCatalogJsons()
    {
        var assembly = typeof(ReconstructionModelCatalog).Assembly;
        var resourceNames = new[]
        {
            "Rook.Services.Reconstruction.Fal.fal-model-catalog.json",
            "Rook.Services.Reconstruction.Tripo.tripo-model-catalog.json",
        };
        var payloads = new List<string>(resourceNames.Length);
        foreach (var resourceName in resourceNames)
        {
            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Embedded reconstruction model catalog '{resourceName}' was not found.");
            using var reader = new StreamReader(stream);
            payloads.Add(reader.ReadToEnd());
        }
        return payloads;
    }

    public static ReconstructionModelCatalog LoadMergedWithOverrideFile(
        IEnumerable<string> embeddedCatalogJsons,
        string? overrideFilePath,
        IReadOnlyCollection<string>? registeredProviders = null)
    {
        string? overrideJson = null;
        string? ioWarning = null;

        if (!string.IsNullOrWhiteSpace(overrideFilePath) && File.Exists(overrideFilePath))
        {
            try
            {
                overrideJson = File.ReadAllText(overrideFilePath!);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ioWarning = $"Reconstruction catalog override file could not be read ({ex.Message}); using embedded defaults.";
            }
        }

        var merged = LoadMerged(embeddedCatalogJsons, overrideJson, registeredProviders);
        if (ioWarning is null)
            return merged;

        var warnings = new List<string> { ioWarning };
        warnings.AddRange(merged.Warnings);
        return new ReconstructionModelCatalog(merged._models, warnings);
    }

    public static ReconstructionModelCatalog LoadMerged(
        IEnumerable<string> embeddedCatalogJsons,
        string? overrideJson = null,
        IReadOnlyCollection<string>? registeredProviders = null)
    {
        if (embeddedCatalogJsons is null) throw new ArgumentNullException(nameof(embeddedCatalogJsons));

        var baseEntries = new List<ReconstructionModelEntry>();
        foreach (var json in embeddedCatalogJsons)
        {
            var envelope = DeserializeCatalog(json);
            if (envelope.Models is not null)
                baseEntries.AddRange(envelope.Models);
        }

        if (baseEntries.Count == 0)
            throw new InvalidOperationException("Embedded reconstruction catalogs produced no models.");

        if (!TryValidateCatalog(baseEntries, registeredProviders, out var baseError))
            throw new InvalidOperationException($"Embedded reconstruction catalog is invalid: {baseError}");

        if (string.IsNullOrWhiteSpace(overrideJson))
            return new ReconstructionModelCatalog(baseEntries.ToArray());

        try
        {
            var overrideEnvelope = DeserializeCatalog(overrideJson!);
            var overrideModels = overrideEnvelope.Models ?? Array.Empty<ReconstructionModelEntry>();

            var seenOverrideIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var ov in overrideModels)
            {
                if (ov is null || string.IsNullOrWhiteSpace(ov.ModelId))
                    throw new InvalidOperationException("Catalog override entry is missing model_id.");
                if (!seenOverrideIds.Add(ov.ModelId))
                    throw new InvalidOperationException($"Catalog override contains duplicate model_id '{ov.ModelId}'.");
            }

            var candidate = new List<ReconstructionModelEntry>(baseEntries);
            foreach (var ov in overrideModels)
            {
                var idx = candidate.FindIndex(e => string.Equals(e.ModelId, ov.ModelId, StringComparison.Ordinal));
                if (idx >= 0)
                    candidate[idx] = ov;
                else
                    candidate.Add(ov);
            }

            if (!TryValidateCatalog(candidate, registeredProviders, out var overrideError))
            {
                return new ReconstructionModelCatalog(
                    baseEntries.ToArray(),
                    new[] { $"Ignored reconstruction catalog overrides atomically: {overrideError}" });
            }

            return new ReconstructionModelCatalog(candidate.ToArray());
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new ReconstructionModelCatalog(
                baseEntries.ToArray(),
                new[] { $"Ignored reconstruction catalog overrides atomically: {ex.Message}" });
        }
    }

    private static CatalogEnvelope DeserializeCatalog(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new InvalidOperationException("Reconstruction catalog JSON is empty.");
        var envelope = JsonSerializer.Deserialize<CatalogEnvelope>(json)
            ?? throw new InvalidOperationException("Reconstruction catalog JSON is empty.");
        if (envelope.Models is null)
            throw new InvalidOperationException("Reconstruction catalog JSON is missing 'models'.");
        return envelope;
    }

    private static bool TryValidateCatalog(
        IReadOnlyList<ReconstructionModelEntry> entries,
        IReadOnlyCollection<string>? registeredProviders,
        out string? error)
    {
        var seenModelIds = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string>? providerSet = registeredProviders is null
            ? null
            : new HashSet<string>(registeredProviders, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (entry is null)
            {
                error = "Catalog entry cannot be null.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(entry.ModelId))
            {
                error = "Model entry is missing 'model_id'.";
                return false;
            }
            if (!seenModelIds.Add(entry.ModelId))
            {
                error = $"Duplicate model_id '{entry.ModelId}'.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(entry.Provider))
            {
                error = $"Model '{entry.ModelId}' is missing 'provider'.";
                return false;
            }
            if (providerSet is not null && !providerSet.Contains(entry.Provider))
            {
                error = $"Model '{entry.ModelId}' references unregistered provider '{entry.Provider}'.";
                return false;
            }
            if (entry.OutputRoles is null || entry.OutputRoles.Length == 0
                || entry.OutputRoles.Any(string.IsNullOrWhiteSpace))
            {
                error = $"Model '{entry.ModelId}' must declare non-empty 'output_roles'.";
                return false;
            }
            if (entry.Preprocessing is null)
            {
                error = $"Model '{entry.ModelId}' is missing 'preprocessing'.";
                return false;
            }
            if (!ValidateTaskAndOperation(entry, out error))
                return false;
            if (!ValidateInput(entry, out error))
                return false;
            if (!ValidateOptions(entry, out error))
                return false;
        }

        error = null;
        return true;
    }

    private static bool ValidateTaskAndOperation(ReconstructionModelEntry entry, out string? error)
    {
        var op = entry.EffectiveOperationKind;
        switch (entry.Task)
        {
            case "remove_background":
                if (!string.Equals(op, ReconstructionOperationKind.RemoveBackground, StringComparison.Ordinal))
                {
                    error = $"Model '{entry.ModelId}' with task 'remove_background' has incompatible operation_kind '{op}'.";
                    return false;
                }
                break;

            case "postprocess_3d":
                if (!string.Equals(op, ReconstructionOperationKind.Retopology, StringComparison.Ordinal)
                    && !string.Equals(op, ReconstructionOperationKind.Convert, StringComparison.Ordinal))
                {
                    error = $"Model '{entry.ModelId}' with task 'postprocess_3d' must use operation_kind 'retopology' or 'convert'.";
                    return false;
                }
                break;

            case "text_to_3d":
                if (!string.Equals(op, ReconstructionOperationKind.TextToModel, StringComparison.Ordinal)
                    || !string.Equals(entry.Input?.Mode, "text_only", StringComparison.Ordinal))
                {
                    error = $"Model '{entry.ModelId}' with task 'text_to_3d' must use operation_kind 'text_to_model' and input.mode 'text_only'.";
                    return false;
                }
                break;

            case "multi_image_to_3d":
                if (!string.Equals(op, ReconstructionOperationKind.MultiviewToModel, StringComparison.Ordinal))
                {
                    error = $"Model '{entry.ModelId}' with task 'multi_image_to_3d' must use operation_kind 'multiview_to_model'.";
                    return false;
                }
                break;

            case "single_image_to_3d":
                if (!string.Equals(op, ReconstructionOperationKind.ImageToModel, StringComparison.Ordinal)
                    && !string.Equals(op, ReconstructionOperationKind.MultiviewToModel, StringComparison.Ordinal))
                {
                    error = $"Model '{entry.ModelId}' with task 'single_image_to_3d' has incompatible operation_kind '{op}'.";
                    return false;
                }
                break;

            default:
                error = $"Model '{entry.ModelId}' has unrecognized task '{entry.Task}'.";
                return false;
        }

        error = null;
        return true;
    }

    private static bool ValidateInput(ReconstructionModelEntry entry, out string? error)
    {
        if (entry.Input is null)
        {
            error = null;
            return true;
        }

        var isTextOnly = string.Equals(entry.Input.Mode, "text_only", StringComparison.Ordinal);
        if (isTextOnly)
        {
            if (!string.Equals(entry.EffectiveOperationKind, ReconstructionOperationKind.TextToModel, StringComparison.Ordinal))
            {
                error = $"Model '{entry.ModelId}' with input.mode 'text_only' must use operation_kind 'text_to_model'.";
                return false;
            }
            if (entry.Input.MinViews < 0)
            {
                error = $"Model '{entry.ModelId}' cannot have negative min_views.";
                return false;
            }
        }
        else if (entry.Input.MinViews < 1)
        {
            error = $"Model '{entry.ModelId}' must require min_views >= 1.";
            return false;
        }

        if (entry.Input.ViewSlots is { } slots)
        {
            var seenRoles = new HashSet<string>(StringComparer.Ordinal);
            var seenFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var slot in slots)
            {
                if (slot is null || string.IsNullOrWhiteSpace(slot.Role) || string.IsNullOrWhiteSpace(slot.Field))
                {
                    error = $"Model '{entry.ModelId}' declares an invalid view slot.";
                    return false;
                }
                if (!ReconstructionViewSlots.Allowed.Contains(slot.Role))
                {
                    error = $"Model '{entry.ModelId}' declares unsupported view slot role '{slot.Role}'.";
                    return false;
                }
                if (!seenRoles.Add(slot.Role))
                {
                    error = $"Model '{entry.ModelId}' declares duplicate view slot role '{slot.Role}'.";
                    return false;
                }
                if (!seenFields.Add(slot.Field))
                {
                    error = $"Model '{entry.ModelId}' declares duplicate view slot field '{slot.Field}'.";
                    return false;
                }
            }

            if (slots.Length > 0 && entry.Input.MinViews > slots.Length)
            {
                error = $"Model '{entry.ModelId}' sets min_views ({entry.Input.MinViews}) > view_slots count ({slots.Length}).";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static bool ValidateOptions(ReconstructionModelEntry entry, out string? error)
    {
        if (entry.Options is null || entry.Options.Length == 0)
        {
            error = null;
            return true;
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var opt in entry.Options)
        {
            if (opt is null || string.IsNullOrWhiteSpace(opt.Key))
            {
                error = $"Model '{entry.ModelId}' declares an option without a key.";
                return false;
            }
            if (IsReservedWireKey(opt.Key))
            {
                error = $"Model '{entry.ModelId}' option '{opt.Key}' collides with a reserved provider wire key.";
                return false;
            }
            if (!keys.Add(opt.Key))
            {
                error = $"Model '{entry.ModelId}' declares duplicate option key '{opt.Key}'.";
                return false;
            }
            if (!ValidOptionKinds.Contains(opt.Kind))
            {
                error = $"Model '{entry.ModelId}' option '{opt.Key}' has unsupported kind '{opt.Kind}'.";
                return false;
            }

            if (!ValidateOptionDescriptor(entry.ModelId, opt, out error))
                return false;
        }

        foreach (var opt in entry.Options)
        {
            if (opt.IgnoredWhen is null)
                continue;
            if (string.IsNullOrWhiteSpace(opt.IgnoredWhen.Key)
                || string.Equals(opt.IgnoredWhen.Key, opt.Key, StringComparison.Ordinal)
                || !keys.Contains(opt.IgnoredWhen.Key))
            {
                error = $"Model '{entry.ModelId}' option '{opt.Key}' has invalid ignored_when target '{opt.IgnoredWhen.Key}'.";
                return false;
            }
        }

        error = null;
        return true;
    }

    private static bool ValidateOptionDescriptor(string modelId, ReconstructionOptionDescriptor opt, out string? error)
    {
        switch (opt.Kind)
        {
            case "enum":
                if (opt.AllowedValues is null || opt.AllowedValues.Length == 0 || opt.AllowedValues.Any(string.IsNullOrWhiteSpace))
                {
                    error = $"Model '{modelId}' enum option '{opt.Key}' must declare non-empty allowed_values.";
                    return false;
                }
                if (opt.Default is not null)
                {
                    if (opt.Default is not JsonValue ev || !ev.TryGetValue<string>(out var defStr)
                        || !opt.AllowedValues.Contains(defStr, StringComparer.Ordinal))
                    {
                        error = $"Model '{modelId}' enum option '{opt.Key}' has invalid default.";
                        return false;
                    }
                }
                break;

            case "boolean":
                if (opt.Default is not null && (opt.Default is not JsonValue bv || !bv.TryGetValue<bool>(out _)))
                {
                    error = $"Model '{modelId}' boolean option '{opt.Key}' default must be a boolean.";
                    return false;
                }
                break;

            case "integer":
                if (opt.Min.HasValue && opt.Max.HasValue && opt.Min.Value > opt.Max.Value)
                {
                    error = $"Model '{modelId}' integer option '{opt.Key}' has min > max.";
                    return false;
                }
                if (opt.Step.HasValue && opt.Step.Value <= 0)
                {
                    error = $"Model '{modelId}' integer option '{opt.Key}' must have step > 0.";
                    return false;
                }
                if (opt.Default is not null)
                {
                    if (opt.Default is not JsonValue iv || !TryGetLong(iv, out var defLong))
                    {
                        error = $"Model '{modelId}' integer option '{opt.Key}' default must be an integer.";
                        return false;
                    }
                    if ((opt.Min.HasValue && defLong < opt.Min.Value)
                        || (opt.Max.HasValue && defLong > opt.Max.Value))
                    {
                        error = $"Model '{modelId}' integer option '{opt.Key}' default is outside [min, max].";
                        return false;
                    }
                }
                break;

            case "string":
                if (opt.Default is not null && (opt.Default is not JsonValue sv || !sv.TryGetValue<string>(out _)))
                {
                    error = $"Model '{modelId}' string option '{opt.Key}' default must be a string.";
                    return false;
                }
                break;
        }

        error = null;
        return true;
    }

    private static bool IsReservedWireKey(string key)
    {
        var trimmed = key.Trim();
        return ReservedWireOptionKeys.Contains(trimmed)
            || trimmed.EndsWith("_image_url", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetLong(JsonValue value, out long result)
    {
        if (value.TryGetValue<long>(out result)) return true;
        if (value.TryGetValue<int>(out var i)) { result = i; return true; }
        result = 0;
        return false;
    }

    public IReadOnlyList<ReconstructionModelEntry> List(
        bool includeExperimental,
        bool includeHidden)
        => _models
            .Where(m => m.Enabled)
            .Where(m => includeHidden ||
                !string.Equals(m.Status, "hidden", StringComparison.OrdinalIgnoreCase))
            .Where(m => includeExperimental ||
                string.Equals(m.Status, "stable", StringComparison.OrdinalIgnoreCase))
            .ToArray();

    public ReconstructionModelEntry? Find(string modelId)
        => _models.FirstOrDefault(m =>
            string.Equals(m.ModelId, modelId, StringComparison.Ordinal));

    private sealed record CatalogEnvelope(
        [property: JsonPropertyName("schema_version")] int SchemaVersion,
        [property: JsonPropertyName("models")] ReconstructionModelEntry[] Models);
}
