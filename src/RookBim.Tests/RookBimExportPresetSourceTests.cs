using System;
using System.IO;
using Xunit;

namespace RookBim.Tests
{
    public class RookBimExportPresetSourceTests
    {
        private static readonly string RepoRoot = FindRepoRoot();

        [Fact]
        public void ExportService_ThreadsOrganizationPolicyAndGatesPresetDecoration()
        {
            var src = Read("src/RookBim/Revit/RevitExportService.cs");

            // Generalized: a resolved-export path that takes a policy + optional preset context.
            Assert.Contains("ExportResolved", src);
            Assert.Contains("BimExportOrganizationPolicy", src);
            Assert.Contains("RevitPresetContext", src);

            // Raw path keeps Legacy + null context (parity seam).
            Assert.Contains("BimExportOrganizationPolicy.Legacy", src);

            // Policy-driven layer + name + metadata via the pure helpers.
            Assert.Contains("BimExportLayerNamer.LayerPath", src);
            Assert.Contains("BimExportObjectNamer.ObjectName", src);

            // Read-only invariant preserved.
            Assert.DoesNotContain("Transaction", src);
        }

        [Fact]
        public void PresetResolver_LoopsCategoriesUsesTrustedLiveElementsAndDegradesGracefully()
        {
            var src = Read("src/RookBim/Revit/RevitPresetResolver.cs");
            var resolve = ExtractExecutableMember(
                src,
                "internal sealed class RevitPresetResolver",
                "public RevitPresetResolution Resolve(Document document, View? activeView, BimExportPresetRequest request, RevitDocumentIdentityEvidence evidence, BimDiagnosticContext diagnostics)");

            // Reuses the existing single-category query path per category.
            Assert.Contains("RevitQueryService", src);
            Assert.Contains("BimPresetCatalog.TryGet", src);

            // Same-operation elements are owner-checked, then deduplicated by the live ElementId.
            RookBimModuleSourceTests.AssertPresetTrustedElementFlow(resolve);
            Assert.DoesNotContain("RevitIdentitySerializer", src);

            // include/exclude overrides.
            Assert.Contains("IncludeCategories", src);
            Assert.Contains("ExcludeCategories", src);

            // Missing category = warning; all-missing (non rooms-driven) = NoCategoriesResolved.
            Assert.Contains("category_unavailable", src);
            Assert.Contains("NoCategoriesResolved", src);
            Assert.Contains("RoomsDriven", src);

            // Per-category truncation honors allowTruncated (same rule as v1).
            Assert.Contains("QueryTruncated", src);

            // Read-only.
            Assert.DoesNotContain("Transaction", src);
        }

        [Fact]
        public void PresetTrustedElementGuardRejectsWrongScopeAndCommentOnlyOwnerOrDedupEvidence()
        {
            const string decoy = @"
public RevitPresetResolution Resolve()
{
    // var seen = new HashSet<long>();
    var literal = ""RevitDocumentIdentityResolver.IsSameDocument(element.Document, evidence.Owner) execution.Elements HashSet<long>"";
    foreach (var element in result.Elements)
    {
        var elementId = element.Id.Value;
        ordered.Add(element);
    }
    return result;
}";
            var source = Read("src/RookBim/Revit/RevitPresetResolver.cs");
            var resolve = ExtractExecutableMember(
                source,
                "internal sealed class RevitPresetResolver",
                "public RevitPresetResolution Resolve(Document document, View? activeView, BimExportPresetRequest request, RevitDocumentIdentityEvidence evidence, BimDiagnosticContext diagnostics)");
            var wrongCollection = RookBimModuleSourceTests.ReplaceSingle(
                resolve,
                "execution.Elements",
                "result.Elements");
            var wrongOwner = RookBimModuleSourceTests.ReplaceSingle(
                resolve,
                "evidence.Owner",
                "document");
            var missingDedup = RookBimModuleSourceTests.ReplaceSingle(
                resolve,
                "seen.Add(elementId)",
                "seen.Contains(elementId)");

            Assert.ThrowsAny<Exception>(() =>
                RookBimModuleSourceTests.AssertPresetTrustedElementFlow(decoy));
            Assert.ThrowsAny<Exception>(() =>
                RookBimModuleSourceTests.AssertPresetTrustedElementFlow(wrongCollection));
            Assert.ThrowsAny<Exception>(() =>
                RookBimModuleSourceTests.AssertPresetTrustedElementFlow(wrongOwner));
            Assert.ThrowsAny<Exception>(() =>
                RookBimModuleSourceTests.AssertPresetTrustedElementFlow(missingDedup));
        }

        [Fact]
        public void PresetResolver_RejectsRoomsDrivenPresetsWhenRoomsAreExcluded()
        {
            var src = Read("src/RookBim/Revit/RevitPresetResolver.cs");

            Assert.Contains("definition.RoomsDriven && effectiveRooms == BimRoomsMode.Exclude", src);
            Assert.Contains("Rooms-driven preset", src);
        }

        [Fact]
        public void PresetResolver_ThreadsTheRequestDiagnosticContextThroughEveryCategoryQuery()
        {
            var preset = Read("src/RookBim/Revit/RevitPresetResolver.cs");
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var resolve = ExtractExecutableMember(
                preset,
                "internal sealed class RevitPresetResolver",
                "public RevitPresetResolution Resolve(Document document, View? activeView, BimExportPresetRequest request, RevitDocumentIdentityEvidence evidence, BimDiagnosticContext diagnostics)");
            var exportPreset = ExtractExecutableMember(
                runtime,
                "public sealed class RevitRookBimRuntime : IRookBimRuntime",
                "public BimApiResponse ExportPreset(BimDiagnosticContext diagnostics, BimExportPresetRequest request)");

            AssertSingleInvocationArguments(
                resolve,
                "query.Execute",
                "document",
                "activeView",
                "selector",
                "evidence",
                "diagnostics");
            AssertSingleInvocationArguments(
                exportPreset,
                "presetResolver.Resolve",
                "document",
                "view",
                "request",
                "evidence",
                "diagnostics");
        }

        [Fact]
        public void ExportService_FailsRoomsDrivenPresetWhenNoRoomsExported()
        {
            var src = Read("src/RookBim/Revit/RevitExportService.cs");

            Assert.Contains("presetContext.RoomsDriven && counts.Rooms == 0", src);
            Assert.Contains("resolved no rooms", src);
        }

        [Fact]
        public void ExportService_CreatesStructuralLayerHierarchy()
        {
            var src = Read("src/RookBim/Revit/RevitExportService.cs");

            Assert.Contains("EnsureLayerPath", src);
            Assert.Contains("Split(new[] { \"::\" }", src);
            Assert.Contains("ParentLayerId = LayerAt(file, parentIndex.Value).Id", src);
            Assert.Contains("FindChildLayer", src);
            Assert.DoesNotContain("var layer = new Rhino.DocObjects.Layer { Name = name, Index = index };", src);
        }

        [Fact]
        public void Summary_AndRelationships_ArePresetPathOnlyAndFactual()
        {
            var service = Read("src/RookBim/Revit/RevitExportService.cs");
            var rel = Read("src/RookBim/Revit/RevitRelationshipIndex.cs");

            // Summary structured fields + digest.
            Assert.Contains("digest", service);
            Assert.Contains("resolvedCategories", service);
            Assert.Contains("geometryQuality", service);
            Assert.Contains("layerPolicy", service);
            Assert.Contains("warnings", service);

            // Policy echoes use the wire serializers, NOT C# enum names.
            Assert.Contains("BimExportOrganizationPolicy.LayerToWire", service);
            Assert.DoesNotContain("Policy.LayerScheme.ToString()", service);

            // Model audit proves names + stamps from the actual File3dm objects.
            Assert.Contains("BuildModelObjectAudit", service);
            Assert.Contains("namedObjectCount", service);

            // Relationships are facts only (carry source/confidence), three membership lists.
            Assert.Contains("roomMembership", rel);
            Assert.Contains("hostMembership", rel);
            Assert.Contains("levelMembership", rel);
            Assert.Contains("confidence", rel);

            // Decoration stays gated on the preset context.
            Assert.Contains("presetContext == null", service);
        }

        [Fact]
        public void Runtime_WiresExportPresetThroughResolverAndExportTimeout()
        {
            var runtime = Read("src/RookBim/Revit/RevitRookBimRuntime.cs");
            var exportPreset = ExtractExecutableMember(
                runtime,
                "public sealed class RevitRookBimRuntime : IRookBimRuntime",
                "public BimApiResponse ExportPreset(BimDiagnosticContext diagnostics, BimExportPresetRequest request)");

            Assert.Contains("presetResolver.Resolve", exportPreset);
            Assert.Contains("ExportResolved", exportPreset);
            Assert.Contains("ExportDispatchTimeout", exportPreset);
            AssertSingleInvocationArguments(
                exportPreset,
                "presetResolver.Resolve",
                "document",
                "view",
                "request",
                "evidence",
                "diagnostics");
        }

        [Fact]
        public void PresetResolver_And_ExportService_SupportLevelsDocumentKeyAndColors()
        {
            var presetSrc = Read("src/RookBim/Revit/RevitPresetResolver.cs");
            var querySrc = Read("src/RookBim/Revit/RevitQueryService.cs");
            var roomSrc = Read("src/RookBim/Revit/RevitRoomExporter.cs");
            var exportSrc = Read("src/RookBim/Revit/RevitExportService.cs");

            Assert.Contains("EffectiveLevels", presetSrc);
            Assert.Contains("LevelNamesFilter", presetSrc);
            Assert.Contains("anyTruncated", presetSrc);
            Assert.Contains("LevelNamesFilter", querySrc);
            Assert.Contains("MatchesLevel", querySrc);
            Assert.Contains("RevitLabelExtractor.ExtractLevel(", querySrc);
            Assert.DoesNotContain("new RevitLabelExtractor()", querySrc);
            Assert.Contains("levelFilter", roomSrc);
            Assert.Contains("RevitLabelExtractor.ExtractLevel(", roomSrc);
            Assert.DoesNotContain("new RevitLabelExtractor()", roomSrc);
            Assert.Contains("revit.documentKey", exportSrc);
            Assert.Contains("BimColorPolicy.ByCategory", exportSrc);
            Assert.Contains("BimExportLayerColorPalette", exportSrc);
            Assert.Contains("BimExportOrganizationPolicy.ColorToWire", exportSrc);
            Assert.Contains("roomLevelFilter", exportSrc);
        }

        [Fact]
        public void LabelExtractor_IteratesLevelFallbackParametersWithoutShortCircuiting()
        {
            var extractorSrc = Read("src/RookBim/Revit/RevitLabelExtractor.cs");
            var extractLevel = ExtractExecutableMember(
                extractorSrc,
                "internal sealed class RevitLabelExtractor",
                "internal static BimSemanticLabel ExtractLevel(Document document, Element element)");

            Assert.Contains("LevelFallbackParameters", extractorSrc);
            Assert.Contains("BuiltInParameter.SCHEDULE_LEVEL_PARAM", extractorSrc);
            Assert.Contains("BuiltInParameter.FAMILY_LEVEL_PARAM", extractorSrc);
            Assert.Contains("BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM", extractorSrc);
            Assert.Contains("BuiltInParameter.FAMILY_BASE_LEVEL_PARAM", extractorSrc);
            Assert.Contains("foreach (var builtInParam in LevelFallbackParameters)", extractLevel);
            Assert.Contains("StorageType.ElementId", extractLevel);
            Assert.Contains("AsElementId()", extractLevel);
            Assert.Contains("continue;", extractLevel);
            Assert.Contains("AsValueString()", extractLevel);
            Assert.Contains("instance.Host is Level", extractLevel);
            Assert.DoesNotContain("?? element.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM)", extractLevel);
        }

        private static string ExtractExecutableMember(
            string source,
            string typeDeclaration,
            string memberDeclaration)
        {
            return RookBimModuleSourceTests.ExtractExecutableMember(
                source,
                typeDeclaration,
                memberDeclaration);
        }

        private static void AssertSingleInvocationArguments(
            string source,
            string invocationTarget,
            params string[] expectedArguments)
        {
            RookBimModuleSourceTests.AssertSingleInvocationArguments(
                source,
                invocationTarget,
                expectedArguments);
        }

        internal static string Read(string relativePath)
        {
            return File.ReadAllText(Path.Combine(RepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        }

        private static string FindRepoRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "Rook.sln")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            throw new InvalidOperationException("Could not find repository root.");
        }
    }
}
