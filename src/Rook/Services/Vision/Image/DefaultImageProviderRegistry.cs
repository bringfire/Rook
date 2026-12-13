using System;
using System.Linq;
using Rook.Services.Vision.Fal.Models;
using System.Collections.Generic;

namespace Rook.Services.Vision.Image
{
    public sealed class DefaultImageProviderRegistry : IImageProviderRegistry
    {
        private readonly Dictionary<string, ResolvedImageModel> _byId;
        private readonly Dictionary<string, IImageProvider> _providerByName;
        private readonly List<ResolvedImageModel> _ordered;

        public FalCatalogSnapshot? Catalog { get; }
        public IReadOnlyList<FalCatalogDiagnostic> CatalogDiagnostics { get; }

        public DefaultImageProviderRegistry(IEnumerable<IImageProviderRegistration> registrations, FalCatalogSnapshot? catalog = null,
            IReadOnlyList<FalCatalogDiagnostic>? catalogDiagnostics = null)
        {
            Catalog = catalog;
            CatalogDiagnostics = Array.AsReadOnly((catalogDiagnostics ?? Array.Empty<FalCatalogDiagnostic>()).ToArray());
            if (registrations is null)
                throw new ArgumentNullException(nameof(registrations));

            _byId = new Dictionary<string, ResolvedImageModel>(StringComparer.Ordinal);
            _providerByName = new Dictionary<string, IImageProvider>(StringComparer.Ordinal);
            _ordered = new List<ResolvedImageModel>();

            foreach (var reg in registrations)
            {
                if (reg is null)
                    throw new InvalidOperationException("Registration is null.");
                if (string.IsNullOrWhiteSpace(reg.ProviderName))
                    throw new InvalidOperationException("Registration has empty ProviderName.");
                if (reg.Provider is null)
                    throw new InvalidOperationException(
                        $"Provider '{reg.ProviderName}' registration has null Provider.");
                if (reg.OptionsCodec is null)
                    throw new InvalidOperationException(
                        $"Provider '{reg.ProviderName}' registration has null OptionsCodec.");
                if (reg.Models is null)
                    throw new InvalidOperationException(
                        $"Provider '{reg.ProviderName}' registration has null Models.");
                if (!Enum.IsDefined(typeof(ImageSubmissionMode), reg.SubmissionMode))
                    throw new InvalidOperationException(
                        $"Provider '{reg.ProviderName}' registration has invalid SubmissionMode '{reg.SubmissionMode}'.");

                if (!_providerByName.ContainsKey(reg.ProviderName))
                    _providerByName[reg.ProviderName] = reg.Provider;

                foreach (var kvp in reg.Models)
                {
                    if (string.IsNullOrWhiteSpace(kvp.Key))
                        throw new InvalidOperationException(
                            $"Provider '{reg.ProviderName}' has empty model id in registration.");

                    var (cap, pricing) = kvp.Value;
                    if (cap is null)
                        throw new InvalidOperationException(
                            $"Provider '{reg.ProviderName}' model '{kvp.Key}' has null Capability.");
                    if (pricing is null)
                        throw new InvalidOperationException(
                            $"Provider '{reg.ProviderName}' model '{kvp.Key}' has null PricingModel.");
                    if (string.IsNullOrWhiteSpace(cap.Id))
                        throw new InvalidOperationException(
                            $"Provider '{reg.ProviderName}' model '{kvp.Key}' has empty Capability.Id.");
                    if (!string.Equals(cap.Id, kvp.Key, StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            $"Provider '{reg.ProviderName}' model registration key '{kvp.Key}' " +
                            $"does not match Capability.Id '{cap.Id}'.");
                    if (_byId.TryGetValue(kvp.Key, out var existing))
                        throw new InvalidOperationException(
                            $"Duplicate model id '{kvp.Key}' registered by providers " +
                            $"'{existing.ProviderName}' and '{reg.ProviderName}'.");

                    var submissionMode = SubmissionModeFor(reg, kvp.Key);
                    if (!Enum.IsDefined(typeof(ImageSubmissionMode), submissionMode))
                    {
                        throw new InvalidOperationException(
                            $"Provider '{reg.ProviderName}' model '{kvp.Key}' has invalid SubmissionMode '{submissionMode}'.");
                    }

                    var resolved = new ResolvedImageModel(
                        ModelId: kvp.Key,
                        ProviderName: reg.ProviderName,
                        SubmissionMode: submissionMode,
                        Provider: reg.Provider,
                        Capability: cap,
                        PricingModel: pricing,
                        OptionsCodec: reg.OptionsCodec);

                    _byId[kvp.Key] = resolved;
                    _ordered.Add(resolved);
                }
            }
        }

        public bool TryResolve(string modelId, out ResolvedImageModel model)
        {
            if (!string.IsNullOrWhiteSpace(modelId) &&
                _byId.TryGetValue(Gemini.GeminiImageCapabilities.ResolveRetiredId(modelId), out var found))
            {
                model = found;
                return true;
            }

            model = null!;
            return false;
        }

        public bool TryResolveProviderByName(string providerName, out IImageProvider provider)
        {
            if (!string.IsNullOrWhiteSpace(providerName)
                && _providerByName.TryGetValue(providerName, out var found))
            {
                provider = found;
                return true;
            }

            provider = null!;
            return false;
        }

        public IReadOnlyList<ImageModelDescriptor> EnumerateAllModels()
        {
            var list = new List<ImageModelDescriptor>(_ordered.Count);
            foreach (var m in _ordered)
            {
                list.Add(new ImageModelDescriptor(
                    ModelId: m.ModelId,
                    ProviderName: m.ProviderName,
                    SubmissionMode: m.SubmissionMode,
                    Capability: m.Capability,
                    PricingSource: m.PricingModel.PricingSource,
                    Operations: Catalog?.Definitions.FirstOrDefault(d => d.ModelId == m.ModelId)?.Operations.Select(o => new FalDescriptorProjector().Describe(o, null)).ToArray()));
            }
            return list;
        }

        private static ImageSubmissionMode SubmissionModeFor(
            IImageProviderRegistration registration,
            string modelId) =>
            registration is IImageModelSubmissionModeRegistration modelModes
                ? modelModes.GetSubmissionMode(modelId)
                : registration.SubmissionMode;
    }
}
