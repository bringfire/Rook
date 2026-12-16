using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Rook.Bim;

namespace RookBim.Revit
{
    /// <summary>
    /// Reads bounded document-wide Revit catalogs (materials, levels, loaded
    /// family types) without modifying the active document.
    /// </summary>
    internal sealed class RevitCatalogService
    {
        private const double FeetToMeters = 0.3048;

        public BimApiResponse Execute(
            Document document,
            BimDocumentCatalogRequest request,
            RevitDocumentIdentityEvidence evidence,
            BimDiagnosticContext diagnostics)
        {
            if (document == null)
            {
                return BimApiResponse.Fail(
                    BimErrorCode.NoActiveDocument,
                    "No active Revit document is open.",
                    409);
            }

            if (evidence == null || !RevitDocumentIdentityResolver.IsSameDocument(document, evidence.Owner))
            {
                return BimApiResponse.Fail(
                    BimErrorCode.DocumentIdentityInvalid,
                    "Catalog document does not match the captured identity evidence.",
                    400);
            }

            request ??= new BimDocumentCatalogRequest();
            var validation = request.Validate();
            if (!validation.Success)
            {
                return BimApiResponse.Fail(
                    validation.ErrorCode,
                    validation.Message ?? "Document catalog validation failed.",
                    400);
            }

            var limit = request.EffectiveLimit;
            var filter = string.IsNullOrWhiteSpace(request.Contains) ? null : request.Contains!.Trim();
            var result = new BimDocumentCatalogResult
            {
                Document = RevitDocumentIdentityResolver.ProjectDocument(evidence),
            };

            if (request.IncludesSection("materials"))
            {
                result.Materials = CollectMaterials(document, filter, limit);
            }

            if (request.IncludesSection("levels"))
            {
                result.Levels = CollectLevels(document, filter, limit);
            }

            if (request.IncludesSection("family_types"))
            {
                var (section, resolution, failure) = CollectFamilyTypes(
                    document,
                    request.Category,
                    filter,
                    limit,
                    evidence,
                    diagnostics);
                if (failure != null)
                {
                    return failure;
                }

                result.FamilyTypes = section;
                result.CategoryResolution = resolution;
            }

            return BimApiResponse.Ok(result);
        }

        private static BimCatalogSection<BimMaterialSummary> CollectMaterials(
            Document document,
            string? contains,
            int limit)
        {
            var matched = new FilteredElementCollector(document)
                .OfClass(typeof(Material))
                .Cast<Material>()
                .Select(m => new BimMaterialSummary
                {
                    Id = m.Id.Value,
                    Name = NullIfWhiteSpace(m.Name),
                    MaterialClass = NullIfWhiteSpace(m.MaterialClass),
                })
                .Where(m => ContainsMatch(contains, m.Name, m.MaterialClass))
                .OrderBy(m => m.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(m => m.Id)
                .ToList();

            return SliceSection(matched, limit);
        }

        private static BimCatalogSection<BimLevelSummary> CollectLevels(
            Document document,
            string? contains,
            int limit)
        {
            var matched = new FilteredElementCollector(document)
                .OfCategory(BuiltInCategory.OST_Levels)
                .WhereElementIsNotElementType()
                .OfType<Level>()
                .Select(l => new BimLevelSummary
                {
                    Id = l.Id.Value,
                    Name = NullIfWhiteSpace(l.Name),
                    ElevationMeters = SafeRoundMeters(l.Elevation * FeetToMeters),
                    ProjectElevationMeters = SafeRoundMeters(l.ProjectElevation * FeetToMeters),
                })
                .Where(l => ContainsMatch(contains, l.Name))
                .OrderBy(l => l.ElevationMeters)
                .ThenBy(l => l.Id)
                .ToList();

            return SliceSection(matched, limit);
        }

        private static (BimCatalogSection<BimFamilyTypeSummary>? Section, BimCategoryResolution? Resolution, BimApiResponse? Failure)
            CollectFamilyTypes(
                Document document,
                string? categoryName,
                string? contains,
                int limit,
                RevitDocumentIdentityEvidence evidence,
                BimDiagnosticContext diagnostics)
        {
            var collector = new FilteredElementCollector(document).WhereElementIsElementType();
            BimCategoryResolution? resolution = null;

            if (!string.IsNullOrWhiteSpace(categoryName))
            {
                resolution = new RevitCategoryResolver().Resolve(document, categoryName, evidence, diagnostics);
                if (resolution.Status == BimCategoryResolutionStatus.Ambiguous)
                {
                    var response = BimApiResponse.Fail(
                        BimErrorCode.AmbiguousCategory,
                        $"Revit category '{categoryName}' is ambiguous.",
                        400);
                    response.Data = new { resolution };
                    return (null, resolution, response);
                }

                if (resolution.Status != BimCategoryResolutionStatus.Resolved || resolution.Category == null)
                {
                    var response = BimApiResponse.Fail(
                        BimErrorCode.InvalidCategory,
                        $"Unknown Revit category '{categoryName}'.",
                        400);
                    response.Data = new { resolution };
                    return (null, resolution, response);
                }

                if (!resolution.Category.Id.HasValue)
                {
                    resolution.Queryable = false;
                    var response = BimApiResponse.Fail(
                        BimErrorCode.CategoryNotQueryable,
                        $"Revit category '{categoryName}' cannot be filtered for element types.",
                        400);
                    response.Data = new { resolution };
                    return (null, resolution, response);
                }

                try
                {
                    var catId = new ElementId((long)resolution.Category.Id.Value);
                    collector.WherePasses(new ElementCategoryFilter(catId));
                }
                catch (Exception)
                {
                    resolution.Queryable = false;
                    var response = BimApiResponse.Fail(
                        BimErrorCode.CategoryNotQueryable,
                        $"Revit category '{categoryName}' cannot be filtered for element types.",
                        400);
                    response.Data = new { resolution };
                    return (null, resolution, response);
                }
            }

            var matched = collector
                .OfType<ElementType>()
                .Select(t => new BimFamilyTypeSummary
                {
                    Id = t.Id.Value,
                    UniqueId = NullIfWhiteSpace(t.UniqueId),
                    FamilyName = NullIfWhiteSpace(t.FamilyName),
                    Name = NullIfWhiteSpace(t.Name),
                    Category = t.Category == null
                        ? null
                        : new BimCategorySummary
                        {
                            Id = ToInt32OrNull(t.Category.Id),
                            Name = NullIfWhiteSpace(t.Category.Name),
                        },
                })
                .Where(t => ContainsMatch(contains, t.FamilyName, t.Name))
                .OrderBy(t => t.FamilyName ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Id)
                .ToList();

            return (SliceSection(matched, limit), resolution, null);
        }

        private static BimCatalogSection<T> SliceSection<T>(List<T> all, int limit)
        {
            var items = all.Take(limit).ToList();
            return new BimCatalogSection<T>
            {
                TotalCount = all.Count,
                Returned = items.Count,
                Truncated = all.Count > limit,
                Items = items,
            };
        }

        private static bool ContainsMatch(string? needle, params string?[] fields)
        {
            if (string.IsNullOrEmpty(needle))
            {
                return true;
            }

            foreach (var f in fields)
            {
                if (!string.IsNullOrEmpty(f) &&
                    f!.IndexOf(needle!, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        private static string? NullIfWhiteSpace(string? value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }

        private static double SafeRoundMeters(double meters)
        {
            if (double.IsNaN(meters) || double.IsInfinity(meters))
            {
                return 0.0;
            }

            return Math.Round(meters, 6);
        }

        private static int? ToInt32OrNull(ElementId? id)
        {
            if (id == null)
            {
                return null;
            }

            var value = id.Value;
            if (value < int.MinValue || value > int.MaxValue)
            {
                return null;
            }

            return (int)value;
        }
    }
}
