using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Rook.InternalBridge;

namespace Rook.Handlers
{
    public partial class GrasshopperHandler
    {
        #region Component Library & Discovery

        /// <summary>
        /// GET /gh/library?search=box&category=Surface&limit=20 - Search available GH components
        /// When audit=true, returns ALL components (including obsolete/hidden) with
        /// Obsolete flag and Exposure value for catalog maintenance.
        /// </summary>
        public ApiResponse SearchLibrary(string? search, string? category, int limit = 50, bool audit = false, bool exact = false)
        {
            var componentServer = GetGrasshopperComponentServerNoCanvas();
            if (!componentServer.Success)
                return new ApiResponse { Success = false, Data = componentServer.Error };

            try
            {
                var server = componentServer.Server!;
                if (audit)
                    return SearchLibraryAuditUnchanged(server, search, category, exact);

                return SearchLibraryFromComponentServer(server, search, category, limit, exact);
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"SearchLibrary failed: {ex.Message}"
                };
            }
        }

        internal ApiResponse SearchLibraryFromComponentServer(
            object server,
            string? search,
            string? category,
            int limit,
            bool exact)
        {
            try
            {
                var proxySnapshot = ReadObjectProxySnapshot(server);
                var hasSearch = !string.IsNullOrEmpty(search);
                var hasCategory = !string.IsNullOrEmpty(category);
                var candidates = new List<LibraryCandidate>();

                if (hasSearch)
                {
                    var findObjects = RequireHostMethod(server.GetType(), "FindObjects", 4);
                    var arguments = new object?[]
                    {
                        new[] { search! },
                        proxySnapshot.Count,
                        null,
                        null
                    };
                    var returnValue = findObjects.Invoke(server, arguments);
                    if (returnValue is not int returnedCount ||
                        arguments[2] is not Array foundProxies ||
                        arguments[3] is not Array foundScores ||
                        returnedCount != foundProxies.Length ||
                        returnedCount != foundScores.Length)
                    {
                        throw new InvalidOperationException("FindObjects returned an incomplete candidate projection.");
                    }

                    for (var index = 0; index < returnedCount; index++)
                    {
                        var proxy = foundProxies.GetValue(index)
                            ?? throw new InvalidOperationException("FindObjects returned a null proxy.");
                        var scoreValue = foundScores.GetValue(index);
                        if (scoreValue is not double score || double.IsNaN(score) || double.IsInfinity(score))
                            throw new InvalidOperationException("FindObjects returned an invalid native score.");
                        candidates.Add(ProjectLibraryCandidate(
                            proxy,
                            score,
                            exact ? "exact_name" : "native_search"));
                    }
                }
                else
                {
                    foreach (var proxy in proxySnapshot)
                        candidates.Add(ProjectLibraryCandidate(proxy, null, null));
                }

                var filtered = candidates
                    .Where(candidate => !candidate.Obsolete && !IsHiddenExposure(candidate.Exposure))
                    .Where(candidate => !hasCategory ||
                        ContainsOrdinalIgnoreCase(candidate.Category, category!) ||
                        ContainsOrdinalIgnoreCase(candidate.SubCategory, category!))
                    .Where(candidate => !hasSearch || !exact ||
                        string.Equals(candidate.Name, search, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                var compareProxies = RequireHostMethod(server.GetType(), "CompareProxies", 2);
                filtered.Sort((left, right) =>
                {
                    if (hasSearch)
                    {
                        var leftScore = left.NativeScore
                            ?? throw new InvalidOperationException("Search candidate lacked a native score.");
                        var rightScore = right.NativeScore
                            ?? throw new InvalidOperationException("Search candidate lacked a native score.");
                        var scoreComparison = rightScore.CompareTo(leftScore);
                        if (scoreComparison != 0)
                            return scoreComparison;
                    }

                    var proxyComparisonValue = compareProxies.Invoke(server, new[] { left.Proxy, right.Proxy });
                    if (proxyComparisonValue is not int proxyComparison)
                        throw new InvalidOperationException("CompareProxies returned a non-integer result.");
                    return proxyComparison != 0
                        ? proxyComparison
                        : StringComparer.Ordinal.Compare(left.Guid, right.Guid);
                });

                var returned = filtered
                    .Take(Math.Max(0, limit))
                    .Select(candidate => CandidatePayload(
                        candidate,
                        hasSearch ? CandidatePayloadShape.Search : CandidatePayloadShape.Catalog))
                    .ToList();

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Count = returned.Count,
                        ReturnedCount = returned.Count,
                        TotalMatches = filtered.Count,
                        Truncated = returned.Count < filtered.Count,
                        Components = returned
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"SearchLibrary failed: {UnwrapInvocationException(ex).Message}"
                };
            }
        }

        private ApiResponse SearchLibraryAuditUnchanged(
            object server,
            string? search,
            string? category,
            bool exact)
        {
            var proxiesProp = server.GetType().GetProperty("ObjectProxies");
            var proxies = proxiesProp?.GetValue(server) as System.Collections.IEnumerable;
            if (proxies == null)
                return new ApiResponse { Success = false, Data = "Could not retrieve proxies" };

            var results = new List<object>();
            var searchLower = search?.ToLowerInvariant();
            var totalScanned = 0;
            var obsoleteCount = 0;
            var hiddenCount = 0;

            foreach (var proxy in proxies)
            {
                var desc = proxy.GetType().GetProperty("Desc")?.GetValue(proxy);
                var name = desc?.GetType().GetProperty("Name")?.GetValue(desc)?.ToString() ?? "";
                var nickname = desc?.GetType().GetProperty("NickName")?.GetValue(desc)?.ToString();
                var componentDescription = desc?.GetType().GetProperty("Description")?.GetValue(desc)?.ToString();
                var componentCat = desc?.GetType().GetProperty("Category")?.GetValue(desc)?.ToString();
                var componentSubCat = desc?.GetType().GetProperty("SubCategory")?.GetValue(desc)?.ToString();
                var guid = proxy.GetType().GetProperty("Guid")?.GetValue(proxy)?.ToString();
                var obsolete = proxy.GetType().GetProperty("Obsolete")?.GetValue(proxy) as bool? ?? false;

                var exposure = ReadExposure(proxy);
                var hidden = IsHiddenExposure(exposure);
                var exposureLabel = DescribeExposure(exposure);

                totalScanned++;
                if (obsolete) obsoleteCount++;
                if (hidden) hiddenCount++;

                if (category is { Length: > 0 })
                {
                    var filterCatLower = category.ToLowerInvariant();
                    var catMatches = (componentCat ?? "").ToLowerInvariant().Contains(filterCatLower) ||
                                     (componentSubCat ?? "").ToLowerInvariant().Contains(filterCatLower);
                    if (!catMatches) continue;
                }

                if (!string.IsNullOrEmpty(searchLower))
                {
                    var matches = exact
                        ? name.ToLowerInvariant() == searchLower
                        : name.ToLowerInvariant().Contains(searchLower) ||
                          (nickname?.ToLowerInvariant().Contains(searchLower) ?? false) ||
                          (componentDescription?.ToLowerInvariant().Contains(searchLower) ?? false);
                    if (!matches) continue;
                }

                if (obsolete || hidden)
                {
                    results.Add(new
                    {
                        Name = name,
                        NickName = nickname,
                        Category = componentCat,
                        SubCategory = componentSubCat,
                        Guid = guid,
                        Obsolete = obsolete,
                        Exposure = exposure,
                        ExposureLabel = exposureLabel
                    });
                }
            }

            return new ApiResponse
            {
                Success = true,
                Data = new
                {
                    TotalScanned = totalScanned,
                    DeprecatedCount = results.Count,
                    ObsoleteCount = obsoleteCount,
                    HiddenCount = hiddenCount,
                    Components = results
                }
            };
        }

        private static List<object> ReadObjectProxySnapshot(object server)
        {
            var proxiesValue = RequireHostProperty(server, "ObjectProxies");
            if (proxiesValue is not System.Collections.IEnumerable proxies)
                throw new InvalidOperationException("ObjectProxies was not enumerable.");

            var snapshot = new List<object>();
            foreach (var proxy in proxies)
                snapshot.Add(proxy ?? throw new InvalidOperationException("ObjectProxies contained null."));
            return snapshot;
        }

        private static LibraryCandidate ProjectLibraryCandidate(
            object proxy,
            double? nativeScore,
            string? matchSource)
        {
            var desc = RequireHostProperty(proxy, "Desc")
                ?? throw new InvalidOperationException("Proxy Desc was null.");
            var guidValue = RequireHostProperty(proxy, "Guid");
            if (guidValue is not Guid guid)
                throw new InvalidOperationException("Proxy Guid was not a GUID.");
            var obsoleteValue = RequireHostProperty(proxy, "Obsolete");
            if (obsoleteValue is not bool obsolete)
                throw new InvalidOperationException("Proxy Obsolete was not boolean.");

            return new LibraryCandidate
            {
                Proxy = proxy,
                Name = RequireHostString(desc, "Name"),
                NickName = ReadNullableHostString(desc, "NickName"),
                Description = ReadNullableHostString(desc, "Description"),
                Category = ReadNullableHostString(desc, "Category"),
                SubCategory = ReadNullableHostString(desc, "SubCategory"),
                Guid = guid.ToString("D").ToLowerInvariant(),
                SourceKind = ReadSourceKind(proxy),
                Obsolete = obsolete,
                Exposure = ReadExposure(proxy),
                NativeScore = nativeScore,
                MatchSource = matchSource
            };
        }

        private static object CandidatePayload(
            LibraryCandidate candidate,
            CandidatePayloadShape shape)
        {
            if (shape == CandidatePayloadShape.Search)
            {
                if (candidate.NativeScore == null ||
                    candidate.MatchSource is not ("native_search" or "exact_name"))
                    throw new InvalidOperationException("Search candidate lacked search evidence.");
                return new
                {
                    candidate.Name,
                    candidate.NickName,
                    candidate.Description,
                    candidate.Category,
                    candidate.SubCategory,
                    candidate.Guid,
                    candidate.SourceKind,
                    NativeScore = candidate.NativeScore!.Value,
                    candidate.MatchSource
                };
            }

            if (shape == CandidatePayloadShape.Ambiguity)
            {
                if (candidate.NativeScore != null || candidate.MatchSource != "exact_name")
                    throw new InvalidOperationException("Ambiguity candidate had invalid match evidence.");
                return new
                {
                    candidate.Name,
                    candidate.NickName,
                    candidate.Description,
                    candidate.Category,
                    candidate.SubCategory,
                    candidate.Guid,
                    candidate.SourceKind,
                    candidate.NativeScore,
                    candidate.MatchSource
                };
            }

            if (shape == CandidatePayloadShape.Catalog)
            {
                if (candidate.NativeScore != null || candidate.MatchSource != null)
                    throw new InvalidOperationException("Catalog candidate carried match evidence.");

                return new
                {
                    candidate.Name,
                    candidate.NickName,
                    candidate.Description,
                    candidate.Category,
                    candidate.SubCategory,
                    candidate.Guid,
                    candidate.SourceKind
                };
            }

            throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown candidate payload shape.");
        }

        private static object? RequireHostProperty(object owner, string propertyName)
        {
            var property = owner.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)
                ?? throw new InvalidOperationException($"Required host property {propertyName} was missing.");
            return property.GetValue(owner);
        }

        private static string RequireHostString(object owner, string propertyName)
        {
            var value = RequireHostProperty(owner, propertyName);
            return value as string
                ?? throw new InvalidOperationException($"Required host property {propertyName} was not a string.");
        }

        private static string? ReadNullableHostString(object owner, string propertyName)
        {
            var value = RequireHostProperty(owner, propertyName);
            if (value == null || value is string)
                return (string?)value;
            throw new InvalidOperationException($"Host property {propertyName} was not a string or null.");
        }

        private static string ReadSourceKind(object proxy)
        {
            var value = RequireHostProperty(proxy, "Kind")
                ?? throw new InvalidOperationException("Proxy Kind was null.");
            if (!value.GetType().IsEnum)
                throw new InvalidOperationException("Proxy Kind was not an enum.");
            return value.ToString() switch
            {
                "CompiledObject" => "compiled",
                "UserObject" => "user_object",
                _ => throw new InvalidOperationException("Proxy Kind was unsupported.")
            };
        }

        private static int ReadExposure(object proxy)
        {
            var value = RequireHostProperty(proxy, "Exposure")
                ?? throw new InvalidOperationException("Proxy Exposure was null.");
            var type = value.GetType();
            if (!type.IsEnum)
                throw new InvalidOperationException("Proxy Exposure was not an enum.");
            return Convert.ToInt32(value);
        }

        // GH_Exposure.hidden is -1, so compare the whole value instead of testing a bit:
        // 16 is quarternary, the fourth toolbar row, which holds ordinary components.
        private static bool IsHiddenExposure(int exposure) => exposure == -1;

        private static string DescribeExposure(int exposure)
        {
            if (IsHiddenExposure(exposure))
                return "hidden";

            var flags = new List<string>();
            if ((exposure & 2) != 0) flags.Add("primary");
            if ((exposure & 4) != 0) flags.Add("secondary");
            if ((exposure & 8) != 0) flags.Add("tertiary");
            if ((exposure & 16) != 0) flags.Add("quarternary");
            if ((exposure & 32) != 0) flags.Add("quinary");
            if ((exposure & 64) != 0) flags.Add("senary");
            if ((exposure & 128) != 0) flags.Add("septenary");
            if ((exposure & 256) != 0) flags.Add("octonary");
            if ((exposure & 65536) != 0) flags.Add("obscure");
            return flags.Count > 0 ? string.Join("|", flags) : "none";
        }

        private static MethodInfo RequireHostMethod(Type ownerType, string methodName, int parameterCount)
        {
            var matches = ownerType
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
                .Where(method => method.Name == methodName && method.GetParameters().Length == parameterCount)
                .ToArray();
            return matches.Length == 1
                ? matches[0]
                : throw new InvalidOperationException($"Expected one host method {methodName}/{parameterCount}.");
        }

        private static bool ContainsOrdinalIgnoreCase(string? value, string search) =>
            value?.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;

        private static Exception UnwrapInvocationException(Exception exception) =>
            exception is TargetInvocationException { InnerException: not null } invocation
                ? invocation.InnerException
                : exception;

        private sealed class LibraryCandidate
        {
            public object Proxy { get; init; } = null!;
            public string Name { get; init; } = null!;
            public string? NickName { get; init; }
            public string? Description { get; init; }
            public string? Category { get; init; }
            public string? SubCategory { get; init; }
            public string Guid { get; init; } = null!;
            public string SourceKind { get; init; } = null!;
            public bool Obsolete { get; init; }
            public int Exposure { get; init; }
            public double? NativeScore { get; init; }
            public string? MatchSource { get; init; }
        }

        private enum CandidatePayloadShape
        {
            Catalog,
            Search,
            Ambiguity
        }

        /// <summary>
        /// GET /gh/categories - List all available component categories with counts
        /// </summary>
        public ApiResponse GetCategories()
        {
            var componentServer = GetGrasshopperComponentServerNoCanvas();
            if (!componentServer.Success)
                return new ApiResponse { Success = false, Data = componentServer.Error };

            try
            {
                var server = componentServer.Server!;

                var proxiesProp = server.GetType().GetProperty("ObjectProxies");
                var proxies = proxiesProp?.GetValue(server) as System.Collections.IEnumerable;

                if (proxies == null)
                    return new ApiResponse { Success = false, Data = "Could not retrieve proxies" };

                // Group by category and subcategory
                var categoryData = new Dictionary<string, Dictionary<string, int>>();
                int totalComponents = 0;

                foreach (var proxy in proxies)
                {
                    var obsoleteProp = proxy.GetType().GetProperty("Obsolete");
                    var obsolete = obsoleteProp?.GetValue(proxy) as bool? ?? false;
                    if (obsolete) continue;

                    var descProp = proxy.GetType().GetProperty("Desc");
                    var desc = descProp?.GetValue(proxy);

                    var categoryProp = desc?.GetType().GetProperty("Category");
                    var cat = categoryProp?.GetValue(desc)?.ToString() ?? "Unknown";

                    var subcategoryProp = desc?.GetType().GetProperty("SubCategory");
                    var subcat = subcategoryProp?.GetValue(desc)?.ToString() ?? "General";

                    if (!categoryData.ContainsKey(cat))
                        categoryData[cat] = new Dictionary<string, int>();

                    if (!categoryData[cat].ContainsKey(subcat))
                        categoryData[cat][subcat] = 0;

                    categoryData[cat][subcat]++;
                    totalComponents++;
                }

                // Convert to output format
                var categories = categoryData.Select(kvp => new
                {
                    Name = kvp.Key,
                    ComponentCount = kvp.Value.Values.Sum(),
                    SubCategories = kvp.Value.Select(sub => new
                    {
                        Name = sub.Key,
                        ComponentCount = sub.Value
                    }).OrderBy(s => s.Name).ToList()
                }).OrderBy(c => c.Name).ToList();

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        TotalCategories = categories.Count,
                        TotalComponents = totalComponents,
                        Categories = categories
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"GetCategories failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// Create a component instance from a GUID using 3-tier resolution:
        /// 1. Proxy GUID lookup in ObjectProxies → CreateInstance (handles GhPython/proxy GUIDs)
        /// 2. EmitObject (handles native C# component GUIDs where proxy GUID == runtime GUID)
        /// 3. Name scan fallback (only when fallbackName is provided)
        /// </summary>
        private object? CreateComponentFromGuid(object server, Guid guid, string? fallbackName)
        {
            var diag = new System.Text.StringBuilder();
            diag.AppendLine($"DIAG: guid={guid}, fallbackName={fallbackName ?? "(null)"}");

            // Tier 1: Find proxy by GUID in ObjectProxies, call CreateInstance.
            var guidStr_lookup = guid.ToString();
            var proxies = server.GetType().GetProperty("ObjectProxies")?.GetValue(server)
                as System.Collections.IEnumerable;
            diag.AppendLine($"DIAG: proxies={proxies != null}");
            int proxyCount = 0;
            int tier1Match = 0;
            if (proxies != null)
            {
                foreach (var p in proxies)
                {
                    proxyCount++;
                    var proxyGuidStr = p.GetType().GetProperty("Guid")?.GetValue(p)?.ToString() ?? "";
                    if (string.Equals(proxyGuidStr, guidStr_lookup, StringComparison.OrdinalIgnoreCase))
                    {
                        tier1Match++;
                        var createMethod = p.GetType().GetMethod("CreateInstance");
                        diag.AppendLine($"DIAG: Tier1 MATCH! proxy.Guid={proxyGuidStr}, CreateInstance method={createMethod != null}");
                        if (createMethod != null)
                        {
                            try
                            {
                                var instance = createMethod.Invoke(p, null);
                                diag.AppendLine($"DIAG: Tier1 CreateInstance result={instance != null}, type={instance?.GetType().Name ?? "null"}");
                                if (instance != null)
                                    return instance;
                            }
                            catch (Exception ex)
                            {
                                diag.AppendLine($"DIAG: Tier1 CreateInstance EXCEPTION: {ex.Message}");
                            }
                        }
                    }
                }
            }
            diag.AppendLine($"DIAG: Tier1 scanned {proxyCount} proxies, {tier1Match} matches");

            // Tier 2: Direct EmitObject
            var emitMethod = server.GetType().GetMethod("EmitObject", new[] { typeof(Guid) });
            var component = emitMethod?.Invoke(server, new object[] { guid });
            diag.AppendLine($"DIAG: Tier2 EmitObject result={component != null}");
            if (component != null)
                return component;

            // Tier 3: Name scan fallback
            int tier3Match = 0;
            if (!string.IsNullOrEmpty(fallbackName) && proxies != null)
            {
                var nameLower = fallbackName.ToLowerInvariant();
                foreach (var p in proxies)
                {
                    var desc = p.GetType().GetProperty("Desc")?.GetValue(p);
                    var pName = desc?.GetType().GetProperty("Name")?.GetValue(desc)?.ToString() ?? "";
                    var pNick = desc?.GetType().GetProperty("NickName")?.GetValue(desc)?.ToString() ?? "";
                    if (pName.ToLowerInvariant() == nameLower || pNick.ToLowerInvariant() == nameLower)
                    {
                        tier3Match++;
                        diag.AppendLine($"DIAG: Tier3 name match: Name={pName}, Nick={pNick}");
                        var inst = p.GetType().GetMethod("CreateInstance")?.Invoke(p, null);
                        diag.AppendLine($"DIAG: Tier3 CreateInstance result={inst != null}");
                        if (inst != null)
                            return inst;
                    }
                }
            }
            diag.AppendLine($"DIAG: Tier3 {tier3Match} name matches (fallbackName={fallbackName ?? "(null)"})");

            // Store diag for the caller to include in error
            _lastCreateDiag = diag.ToString();
            return null;
        }

        // Temporary diagnostic field
        private string? _lastCreateDiag;

        /// <summary>
        /// POST /gh/create-component - Create a component by name or GUID
        /// Body: { name?: string, guid?: string, x?: number, y?: number }
        /// </summary>
        internal ApiResponse CreateComponent(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_create_component");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_create_component", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            string? name = null;
            string? guidStr = null;
            float x = 100, y = 100;

            try
            {
                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                if (args != null)
                {
                    if (args.TryGetValue("name", out var n)) name = n.GetString();
                    if (args.TryGetValue("guid", out var g)) guidStr = g.GetString();
                    if (args.TryGetValue("x", out var xEl)) x = xEl.GetSingle();
                    if (args.TryGetValue("y", out var yEl)) y = yEl.GetSingle();
                }
            }
            catch
            {
                return new ApiResponse { Success = false, Data = "Invalid JSON body" };
            }

            if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(guidStr))
                return new ApiResponse { Success = false, Data = "Must provide 'name' or 'guid'" };

            try
            {
                var instancesType = gh.Assembly!.GetType("Grasshopper.Instances");
                var serverProp = instancesType?.GetProperty("ComponentServer", BindingFlags.Public | BindingFlags.Static);
                var server = serverProp?.GetValue(null);

                if (server == null)
                    return new ApiResponse { Success = false, Data = "ComponentServer not available" };

                object? component = null;

                if (!string.IsNullOrEmpty(guidStr) && Guid.TryParse(guidStr, out var componentGuid))
                {
                    // Create by GUID — proxy-first resolution (handles GhPython + native)
                    component = CreateComponentFromGuid(server, componentGuid, name);
                }
                else if (!string.IsNullOrEmpty(name))
                {
                    // Find component by name — detect ambiguity
                    var proxiesProp = server.GetType().GetProperty("ObjectProxies");
                    var proxies = proxiesProp?.GetValue(server) as System.Collections.IEnumerable;

                    var nameLower = name.ToLowerInvariant();
                    const int maxMatches = 5; // enough for ambiguity warning, avoids full 2000+ scan
                    var matches = new List<(object proxy, string fullName, string guid)>();
                    if (proxies == null)
                        return new ApiResponse { Success = false, Data = "ObjectProxies not available" };
                    foreach (var proxy in proxies)
                    {
                        var descProp = proxy.GetType().GetProperty("Desc");
                        var desc = descProp?.GetValue(proxy);
                        var nameVal = desc?.GetType().GetProperty("Name")?.GetValue(desc)?.ToString() ?? "";
                        var nicknameVal = desc?.GetType().GetProperty("NickName")?.GetValue(desc)?.ToString() ?? "";

                        if (nameVal.ToLowerInvariant() == nameLower || nicknameVal.ToLowerInvariant() == nameLower)
                        {
                            var compGuidProp = desc?.GetType().GetProperty("Guid");
                            var compGuid = compGuidProp?.GetValue(desc)?.ToString() ?? "?";
                            var category = desc?.GetType().GetProperty("Category")?.GetValue(desc)?.ToString() ?? "";
                            var subcat = desc?.GetType().GetProperty("SubCategory")?.GetValue(desc)?.ToString() ?? "";
                            matches.Add((proxy, $"{nameVal} ({category}/{subcat}) GUID={compGuid}", compGuid));
                            if (matches.Count >= maxMatches)
                                break;
                        }
                    }

                    if (matches.Count == 0)
                        return new ApiResponse { Success = false, Data = $"Component '{name}' not found" };

                    if (matches.Count > 1)
                    {
                        return new ApiResponse
                        {
                            Success = false,
                            Data = $"Ambiguous component name '{name}'. Use GUID instead. Matches: [{string.Join(", ", matches.Select(m => m.fullName))}]"
                        };
                    }

                    var createMethod = matches[0].proxy.GetType().GetMethod("CreateInstance");
                    component = createMethod?.Invoke(matches[0].proxy, null);

                    if (component == null)
                        return new ApiResponse { Success = false, Data = $"Component '{name}' found but CreateInstance returned null" };
                }

                if (component == null)
                {
                    var diagMsg = _lastCreateDiag ?? "no diagnostics";
                    return new ApiResponse { Success = false, Data = $"Failed to create component instance. Diag: {diagMsg}" };
                }

                // Create attributes and set position
                var createAttrMethod = component.GetType().GetMethod("CreateAttributes", BindingFlags.Public | BindingFlags.Instance);
                createAttrMethod?.Invoke(component, null);

                var attrProp = component.GetType().GetProperty("Attributes");
                if (attrProp != null)
                {
                    var attr = attrProp.GetValue(component);
                    var pivotProp = attr?.GetType().GetProperty("Pivot");
                    pivotProp?.SetValue(attr, new PointF(x, y));
                }

                // Add to document
                var resultGuid = AddObjectToDocument(gh.Document!, component);

                // Record undo for component creation
                try
                {
                    var undoUtil = gh.Document!.GetType().GetProperty("UndoUtil")?.GetValue(gh.Document);
                    if (undoUtil != null)
                        RecordUndoEvent(undoUtil, "Rook: create component", new List<object> { component }, isAdd: true);
                }
                catch { /* undo recording is best-effort */ }

                RefreshCanvas(gh.Canvas!);

                // Get component info
                var compName = component.GetType().GetProperty("Name")?.GetValue(component)?.ToString();
                var compNickname = component.GetType().GetProperty("NickName")?.GetValue(component)?.ToString();

                // Get params info
                var paramsInfo = GetComponentParams(component);

                var responseData = new Dictionary<string, object?>
                {
                    ["created"] = true,
                    ["type"] = component.GetType().Name,
                    ["name"] = compName,
                    ["nickName"] = compNickname,
                    ["guid"] = resultGuid,
                    ["position"] = new { X = x, Y = y },
                    ["params"] = paramsInfo,
                };

                return new ApiResponse { Success = true, Data = responseData };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"CreateComponent failed: {ex.InnerException?.Message ?? ex.Message}"
                };
            }
        }

        /// <summary>
        /// GET /gh/component?guid=xxx - Get detailed info about a component including params
        /// </summary>
        internal ApiResponse GetComponentInfo(string? guid)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_component");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_component", null, gh.Error);

            if (string.IsNullOrEmpty(guid))
                return new ApiResponse { Success = false, Data = "Missing guid parameter" };

            try
            {
                var target = FindObjectById(gh.Document!, guid);
                if (target == null)
                    return new ApiResponse { Success = false, Data = $"Object not found: {guid}" };

                var paramsInfo = GetComponentParams(target);
                var runtimeMessages = GetRuntimeMessages(target);
                var category = target.GetType().GetProperty("Category")?.GetValue(target)?.ToString();
                var subCategory = target.GetType().GetProperty("SubCategory")?.GetValue(target)?.ToString();

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Type = target.GetType().Name,
                        Name = target.GetType().GetProperty("Name")?.GetValue(target)?.ToString(),
                        NickName = target.GetType().GetProperty("NickName")?.GetValue(target)?.ToString(),
                        Description = target.GetType().GetProperty("Description")?.GetValue(target)?.ToString(),
                        Category = category ?? "",
                        SubCategory = subCategory ?? "",
                        Guid = guid,
                        Params = paramsInfo,
                        RuntimeMessages = runtimeMessages
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"GetComponentInfo failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// GET /gh/errors - Get all components with runtime errors or warnings
        /// Returns list of components with their error/warning messages and input states
        /// </summary>
        public ApiResponse GetCanvasErrors(bool debug = false)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_errors");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_errors", null, gh.Error);

            try
            {
                var objectsProp = gh.Document!.GetType().GetProperty("Objects");
                var objects = objectsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;

                var componentsWithErrors = new List<object>();
                var componentsWithWarnings = new List<object>();
                var debugComponents = new List<object>();
                int totalComponents = 0;

                foreach (var obj in objects!)
                {
                    // Skip non-components (like wires)
                    var typeName = obj.GetType().Name;
                    if (typeName.Contains("Wire")) continue;

                    totalComponents++;

                    // Get component identity first (need for debug output)
                    var guidProp = obj.GetType().GetProperty("InstanceGuid");
                    var guid = guidProp?.GetValue(obj)?.ToString() ?? "";
                    var name = obj.GetType().GetProperty("Name")?.GetValue(obj)?.ToString() ?? typeName;
                    var nickName = obj.GetType().GetProperty("NickName")?.GetValue(obj)?.ToString() ?? "";

                    var messages = GetRuntimeMessages(obj, debug);

                    // In debug mode, collect info about all components
                    if (debug)
                    {
                        var msgType = messages?.GetType();
                        var debugList = msgType?.GetProperty("Debug")?.GetValue(messages) as List<string> ?? new List<string>();
                        debugComponents.Add(new
                        {
                            Guid = guid,
                            Name = name,
                            NickName = nickName,
                            Type = typeName,
                            Debug = debugList,
                            HasMessages = messages != null
                        });
                    }

                    if (messages == null) continue;

                    // Get input connection state
                    var inputStates = new List<object>();
                    var paramsProp = obj.GetType().GetProperty("Params");
                    if (paramsProp != null)
                    {
                        var paramsObj = paramsProp.GetValue(obj);
                        var inputProp = paramsObj?.GetType().GetProperty("Input");
                        var inputs = inputProp?.GetValue(paramsObj) as System.Collections.IEnumerable;
                        if (inputs != null)
                        {
                            foreach (var input in inputs)
                            {
                                var inputNick = input.GetType().GetProperty("NickName")?.GetValue(input)?.ToString() ?? "?";
                                var sourcesProp = input.GetType().GetProperty("Sources");
                                var sources = sourcesProp?.GetValue(input) as System.Collections.IEnumerable;
                                var sourceCount = sources?.Cast<object>().Count() ?? 0;
                                var isOptional = input.GetType().GetProperty("Optional")?.GetValue(input) as bool? ?? false;

                                inputStates.Add(new
                                {
                                    Name = inputNick,
                                    Connected = sourceCount > 0,
                                    SourceCount = sourceCount,
                                    Optional = isOptional
                                });
                            }
                        }
                    }

                    // Extract warnings and errors from messages
                    var msgType2 = messages.GetType();
                    var warnings = msgType2.GetProperty("Warnings")?.GetValue(messages) as List<string> ?? new List<string>();
                    var errors = msgType2.GetProperty("Errors")?.GetValue(messages) as List<string> ?? new List<string>();

                    var componentInfo = new
                    {
                        Guid = guid,
                        Name = name,
                        NickName = nickName,
                        Type = typeName,
                        Inputs = inputStates,
                        Warnings = warnings,
                        Errors = errors
                    };

                    if (errors.Count > 0)
                        componentsWithErrors.Add(componentInfo);
                    else if (warnings.Count > 0)
                        componentsWithWarnings.Add(componentInfo);
                }

                if (debug)
                {
                    return new ApiResponse
                    {
                        Success = true,
                        Data = new
                        {
                            TotalComponents = totalComponents,
                            ErrorCount = componentsWithErrors.Count,
                            WarningCount = componentsWithWarnings.Count,
                            Errors = componentsWithErrors,
                            Warnings = componentsWithWarnings,
                            DebugInfo = debugComponents
                        }
                    };
                }

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        TotalComponents = totalComponents,
                        ErrorCount = componentsWithErrors.Count,
                        WarningCount = componentsWithWarnings.Count,
                        Errors = componentsWithErrors,
                        Warnings = componentsWithWarnings
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"GetCanvasErrors failed: {ex.Message}"
                };
            }
        }
        #endregion

        #region Batch Component Info

        /// <summary>
        /// POST /gh/batch-component-info - Resolve names or GUIDs to source-specific metadata and I/O.
        /// Body admits exactly one nonempty selector family: names or guids.
        /// </summary>
        public ApiResponse HandleBatchComponentInfo(string? body)
        {
            var componentServer = GetGrasshopperComponentServerNoCanvas();
            if (!componentServer.Success)
                return new ApiResponse { Success = false, Data = componentServer.Error };

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body" };

            return HandleBatchComponentInfoFromServer(
                componentServer.Server!,
                body!,
                CreateGrasshopperUserObject);
        }

        internal ApiResponse HandleBatchComponentInfoFromServer(
            object server,
            string body,
            Func<string, object>? userObjectFactory = null)
        {
            if (!TryReadMetadataSelectors(body, out var selectorKind, out var selectors, out var requestError))
                return new ApiResponse { Success = false, Data = requestError };

            try
            {
                var proxySnapshot = ReadObjectProxySnapshot(server);
                var results = new List<Dictionary<string, object?>>();
                foreach (var selectorValue in selectors)
                {
                    var selector = MetadataSelector(selectorKind, selectorValue);
                    if (selectorKind == "guid")
                    {
                        if (!Guid.TryParse(selectorValue, out var guid))
                        {
                            results.Add(MetadataFailure(selector, "invalid_guid", "invalid_guid"));
                            continue;
                        }

                        var canonicalGuid = guid.ToString("D").ToLowerInvariant();
                        object? proxy = null;
                        var duplicateGuid = false;
                        var incompleteGuidScan = false;
                        foreach (var candidateProxy in proxySnapshot)
                        {
                            try
                            {
                                var guidValue = RequireHostProperty(candidateProxy, "Guid");
                                if (guidValue is not Guid candidateGuid)
                                    throw new InvalidOperationException("Proxy Guid was not a GUID.");
                                if (candidateGuid != guid)
                                    continue;
                                if (proxy != null)
                                    duplicateGuid = true;
                                else
                                    proxy = candidateProxy;
                            }
                            catch
                            {
                                incompleteGuidScan = true;
                            }
                        }

                        if (duplicateGuid || (proxy == null && incompleteGuidScan))
                        {
                            results.Add(MetadataFailure(
                                selector,
                                "projection_failure",
                                "proxy_projection_failed",
                                canonicalGuid));
                            continue;
                        }

                        if (proxy == null)
                        {
                            results.Add(MetadataFailure(
                                selector,
                                "not_found",
                                "component_not_found",
                                canonicalGuid));
                            continue;
                        }

                        results.Add(ProjectSelectedMetadata(
                            server,
                            selector,
                            canonicalGuid,
                            proxy,
                            userObjectFactory));
                        continue;
                    }

                    var matches = new List<object>();
                    var incompleteNameScan = false;
                    foreach (var proxy in proxySnapshot)
                    {
                        object desc;
                        string name;
                        try
                        {
                            desc = RequireHostProperty(proxy, "Desc")
                                ?? throw new InvalidOperationException("Proxy Desc was null.");
                            name = RequireHostString(desc, "Name");
                        }
                        catch
                        {
                            incompleteNameScan = true;
                            continue;
                        }

                        if (!string.Equals(name, selectorValue, StringComparison.OrdinalIgnoreCase))
                            continue;

                        try
                        {
                            var obsolete = RequireHostProperty(proxy, "Obsolete");
                            if (obsolete is not bool obsoleteValue)
                                throw new InvalidOperationException("Proxy Obsolete was not boolean.");
                            if (obsoleteValue)
                                continue;
                            if (!IsHiddenExposure(ReadExposure(proxy)))
                                matches.Add(proxy);
                        }
                        catch
                        {
                            incompleteNameScan = true;
                        }
                    }

                    if (incompleteNameScan)
                    {
                        results.Add(MetadataFailure(
                            selector,
                            "projection_failure",
                            "proxy_projection_failed"));
                        continue;
                    }

                    if (matches.Count == 0)
                    {
                        results.Add(MetadataFailure(selector, "not_found", "component_not_found"));
                        continue;
                    }

                    if (matches.Count > 1)
                    {
                        try
                        {
                            var candidates = matches
                                .Select(proxy => ProjectLibraryCandidate(proxy, null, "exact_name"))
                                .ToList();
                            SortMetadataCandidates(server, candidates);
                            var failure = MetadataFailure(selector, "ambiguous_name", error: null);
                            failure["candidates"] = candidates
                                .Select(candidate => CandidatePayload(
                                    candidate,
                                    CandidatePayloadShape.Ambiguity))
                                .ToList();
                            results.Add(failure);
                        }
                        catch
                        {
                            results.Add(MetadataFailure(selector, "projection_failure", "proxy_projection_failed"));
                        }
                        continue;
                    }

                    var selected = matches[0];
                    try
                    {
                        var guidValue = RequireHostProperty(selected, "Guid");
                        if (guidValue is not Guid selectedGuid)
                            throw new InvalidOperationException("Proxy Guid was not a GUID.");
                        results.Add(ProjectSelectedMetadata(
                            server,
                            selector,
                            selectedGuid.ToString("D").ToLowerInvariant(),
                            selected,
                            userObjectFactory));
                    }
                    catch
                    {
                        results.Add(MetadataFailure(selector, "projection_failure", "proxy_projection_failed"));
                    }
                }

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Count = results.Count,
                        Errors = results.Count(result => !Equals(result["status"], "success")),
                        Results = results
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"BatchComponentInfo failed: {UnwrapInvocationException(ex).Message}"
                };
            }
        }

        private static bool TryReadMetadataSelectors(
            string body,
            out string selectorKind,
            out List<string> selectors,
            out string error)
        {
            selectorKind = "";
            selectors = new List<string>();
            error = "Invalid selector request";
            try
            {
                using var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                    return false;

                var hasNames = document.RootElement.TryGetProperty("names", out var names);
                var hasGuids = document.RootElement.TryGetProperty("guids", out var guids);
                if (hasNames == hasGuids)
                    return false;

                var selected = hasNames ? names : guids;
                if (selected.ValueKind != JsonValueKind.Array || selected.GetArrayLength() == 0)
                    return false;

                foreach (var item in selected.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        return false;
                    selectors.Add(item.GetString()!);
                }

                selectorKind = hasNames ? "name" : "guid";
                error = "";
                return true;
            }
            catch
            {
                error = "Invalid JSON body";
                return false;
            }
        }

        private Dictionary<string, object?> ProjectSelectedMetadata(
            object server,
            Dictionary<string, object?> selector,
            string canonicalGuid,
            object proxy,
            Func<string, object>? userObjectFactory)
        {
            LibraryCandidate candidate;
            try
            {
                candidate = ProjectLibraryCandidate(proxy, null, null);
            }
            catch
            {
                return MetadataFailure(selector, "projection_failure", "proxy_projection_failed", canonicalGuid);
            }

            var result = MetadataPrefix(selector, candidate);
            object provenance;
            object? userObject = null;
            try
            {
                if (candidate.SourceKind == "compiled")
                {
                    provenance = ProjectCompiledProvenance(server, proxy);
                }
                else
                {
                    var projection = ProjectUserObjectProvenance(proxy, userObjectFactory);
                    provenance = projection.Provenance;
                    userObject = projection.UserObject;
                }
            }
            catch
            {
                result["status"] = "projection_failure";
                result["error"] = "provenance_projection_failed";
                return result;
            }

            result["provenance"] = provenance;

            object component;
            try
            {
                var createInstance = RequireHostMethod(proxy.GetType(), "CreateInstance", 0);
                component = createInstance.Invoke(proxy, null)
                    ?? throw new InvalidOperationException("CreateInstance returned null.");
            }
            catch
            {
                result["status"] = "instantiation_failure";
                result["error"] = "component_instantiation_failed";
                return result;
            }

            try
            {
                result["implementation"] = ProjectImplementation(component, candidate.SourceKind, userObject);
            }
            catch
            {
                result["status"] = "projection_failure";
                result["error"] = "implementation_projection_failed";
                return result;
            }

            result["params"] = GetComponentParams(component);
            result["status"] = "success";
            return result;
        }

        private static object ProjectCompiledProvenance(object server, object proxy)
        {
            var libraryGuidValue = RequireHostProperty(proxy, "LibraryGuid");
            if (libraryGuidValue is not Guid libraryGuid)
                throw new InvalidOperationException("Proxy LibraryGuid was not a GUID.");
            var findAssembly = server.GetType().GetMethod(
                "FindAssembly",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: new[] { typeof(Guid) },
                modifiers: null)
                ?? throw new InvalidOperationException("FindAssembly(Guid) was missing.");
            var info = findAssembly.Invoke(server, new object[] { libraryGuid })
                ?? throw new InvalidOperationException("FindAssembly(Guid) returned null.");
            var assemblyValue = RequireHostProperty(info, "Assembly");
            if (assemblyValue != null && assemblyValue is not Assembly)
                throw new InvalidOperationException("Assembly was not a CLR assembly or null.");

            return new
            {
                LibraryGuid = libraryGuid.ToString("D").ToLowerInvariant(),
                LibraryName = ReadNullableHostString(info, "Name"),
                LibraryVersion = ReadNullableHostString(info, "Version"),
                AssemblyFullName = ((Assembly?)assemblyValue)?.FullName,
                AssemblyVersion = ReadNullableHostString(info, "AssemblyVersion"),
                AssemblyLocation = ReadNullableHostString(info, "Location")
            };
        }

        private static UserObjectProjection ProjectUserObjectProvenance(
            object proxy,
            Func<string, object>? userObjectFactory)
        {
            var location = RequireHostString(proxy, "Location");
            var userObject = (userObjectFactory ?? throw new InvalidOperationException("User-object factory unavailable."))(location)
                ?? throw new InvalidOperationException("User-object construction returned null.");
            var path = RequireHostString(userObject, "Path");
            if (!string.Equals(
                NormalizeWindowsPath(location),
                NormalizeWindowsPath(path),
                StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("User-object path did not match its selected proxy.");
            }

            var data = RequireHostProperty(userObject, "Data");
            long? byteLength = null;
            string? sha256 = null;
            if (data != null)
            {
                if (data is not byte[] bytes)
                    throw new InvalidOperationException("User-object Data was not byte[] or null.");
                using var hash = SHA256.Create();
                byteLength = bytes.LongLength;
                sha256 = BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "");
            }

            return new UserObjectProjection
            {
                UserObject = userObject,
                Provenance = new
                {
                    Path = path,
                    ContentByteLength = byteLength,
                    ContentSha256 = sha256
                }
            };
        }

        private static string NormalizeWindowsPath(string path) =>
            Path.GetFullPath(path).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);

        private static object ProjectImplementation(object component, string sourceKind, object? userObject)
        {
            var componentGuidValue = RequireHostProperty(component, "ComponentGuid");
            if (componentGuidValue is not Guid componentGuid)
                throw new InvalidOperationException("ComponentGuid was not a GUID.");
            var type = component.GetType();
            var runtimeType = type.FullName
                ?? throw new InvalidOperationException("Runtime type FullName was null.");
            var assembly = type.Assembly;
            var assemblyName = assembly.GetName();
            string? baseGuid = null;
            if (sourceKind == "user_object")
            {
                var baseGuidValue = RequireHostProperty(
                    userObject ?? throw new InvalidOperationException("User object was missing."),
                    "BaseGuid");
                if (baseGuidValue is not Guid parsedBaseGuid)
                    throw new InvalidOperationException("User-object BaseGuid was not a GUID.");
                baseGuid = parsedBaseGuid.ToString("D").ToLowerInvariant();
            }

            return new
            {
                BaseGuid = baseGuid,
                ComponentGuid = componentGuid.ToString("D").ToLowerInvariant(),
                RuntimeType = runtimeType,
                RuntimeAssemblyName = assemblyName.Name,
                RuntimeAssemblyVersion = assemblyName.Version?.ToString(),
                RuntimeAssemblyLocation = assembly.Location
            };
        }

        private object CreateGrasshopperUserObject(string path)
        {
            var type = _ghAssembly?.GetType("Grasshopper.Kernel.GH_UserObject")
                ?? throw new InvalidOperationException("Grasshopper GH_UserObject type was unavailable.");
            var constructor = type.GetConstructor(new[] { typeof(string) })
                ?? throw new InvalidOperationException("GH_UserObject(string) constructor was unavailable.");
            return constructor.Invoke(new object[] { path });
        }

        private static Dictionary<string, object?> MetadataSelector(string kind, string value) =>
            new()
            {
                ["kind"] = kind,
                ["value"] = value
            };

        private static Dictionary<string, object?> MetadataFailure(
            Dictionary<string, object?> selector,
            string status,
            string? error,
            string? guid = null)
        {
            var result = new Dictionary<string, object?>
            {
                ["selector"] = selector,
                ["status"] = status
            };
            if (guid != null)
                result["guid"] = guid;
            if (error != null)
                result["error"] = error;
            return result;
        }

        private static Dictionary<string, object?> MetadataPrefix(
            Dictionary<string, object?> selector,
            LibraryCandidate candidate) =>
            new()
            {
                ["selector"] = selector,
                ["status"] = "projection_failure",
                ["guid"] = candidate.Guid,
                ["name"] = candidate.Name,
                ["nickName"] = candidate.NickName,
                ["description"] = candidate.Description,
                ["category"] = candidate.Category,
                ["subCategory"] = candidate.SubCategory,
                ["sourceKind"] = candidate.SourceKind
            };

        private static void SortMetadataCandidates(object server, List<LibraryCandidate> candidates)
        {
            var compareProxies = RequireHostMethod(server.GetType(), "CompareProxies", 2);
            candidates.Sort((left, right) =>
            {
                var comparisonValue = compareProxies.Invoke(server, new[] { left.Proxy, right.Proxy });
                if (comparisonValue is not int comparison)
                    throw new InvalidOperationException("CompareProxies returned a non-integer result.");
                return comparison != 0
                    ? comparison
                    : StringComparer.Ordinal.Compare(left.Guid, right.Guid);
            });
        }

        private sealed class UserObjectProjection
        {
            public object UserObject { get; init; } = null!;
            public object Provenance { get; init; } = null!;
        }

        #endregion
    }
}
