using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using Rook.Gh2.Reader;
using Rook.Gh2.Support;

namespace Rook.Gh2
{
    public sealed record TrustedRootsSnapshot(
        string Status, // "unconfigured" | "configured" | "malformed"
        string Path,
        IReadOnlyList<string> Roots,
        IReadOnlyList<string> UnresolvableRoots,
        string? Error);

    public sealed record N1SlotDiagnostic(
        string ConsumerPath,
        string? ObjectTypeName,
        string? TypeId,
        int SlotIndex,
        string? MissingRelative,
        string ResolvedAbsolute,
        bool Contained,
        bool N1MissingRelative);

    public sealed record LoadedPluginDescriptor(
        Guid Id,
        string Name,
        string Version,
        bool IsMcNeel);

    public sealed record CatalogueTypeMetadata(
        string DisplayName,
        string? PluginName,
        bool IsAiComponent,
        bool IsScript,
        bool IsMcNeel = true);

    public sealed record PreOpenCheckOutcome(
        bool Allowed,
        string? ErrorCode,
        string? Message,
        string? NextAction,
        string? CanonicalPath,
        string? ContentSha256,
        string CustodyMode,
        IReadOnlyList<string> VisitedFiles,
        IReadOnlyList<N1SlotDiagnostic> N1Slots,
        IReadOnlyList<string> DeclaredDependencies,
        IReadOnlyList<string> Scripts,
        IReadOnlyList<string> ThirdPartyTypes,
        IReadOnlyList<string> AiComponents,
        object? Details = null);

    /// <summary>
    /// Capability-First GH2 pre-open &amp; path guardrail evaluator:
    /// - Trusted roots are opt-in: absent file ("unconfigured") permits local paths like GH1.
    ///   If present, enforces containment via Rook.Gh2.Support.Containment (failing closed if
    ///   malformed or explicitly empty roots:[]).
    /// - Rook internal data dir (trusted-roots.json, projects-registry.json, Rook\gh2\) is always write-protected.
    /// - Built-in McNeel types, scripts, and N1 editor-saved missing-relative slots are admitted cleanly
    ///   with visibility diagnostics on the receipt.
    /// - Refuses .gh/.ghx (use GH1), missing/incompatible plugin manifests, and known placeholder-producing IDs.
    /// </summary>
    public sealed class Gh2PolicyGuard
    {
        public static readonly IReadOnlyDictionary<Guid, string> KnownPlaceholderIds =
            new Dictionary<Guid, string>
            {
                // Rhino 9.1 GH2 build baseline obsolete/placeholder GUIDs (ThicknessDisplay.ghz + legacy Loft alias)
                [new Guid("00000000-3e24-44e9-82de-919a63af803b")] = "ThicknessDisplay/Obsolete placeholder component",
                [new Guid("d8b2f818-5036-4f5f-9464-4821f6e3aa71")] = "ThicknessDisplay/Legacy Loft placeholder",
            };

        private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<Guid, string>> BuildKeyedPlaceholderIds =
            new Dictionary<string, IReadOnlyDictionary<Guid, string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["9.1.26315.13001"] = KnownPlaceholderIds,
            };

        public static IReadOnlyDictionary<Guid, string> GetKnownPlaceholderIds(string? gh2BuildVersion)
        {
            if (!string.IsNullOrWhiteSpace(gh2BuildVersion) &&
                Version.TryParse(gh2BuildVersion.Trim(), out var parsed) &&
                parsed.Build >= 0 &&
                parsed.Revision >= 0)
            {
                var exactBuild = $"{parsed.Major}.{parsed.Minor}.{parsed.Build}.{parsed.Revision}";
                if (BuildKeyedPlaceholderIds.TryGetValue(exactBuild, out var keyed))
                {
                    return keyed;
                }
            }

            return gh2BuildVersion == null
                ? KnownPlaceholderIds
                : new Dictionary<Guid, string>();
        }

        private readonly string _contractsDir;
        private readonly string? _dataDirOverride;
        private readonly ExaminedTypesTable _table;
        private readonly Limits _limits;

        public Gh2PolicyGuard(string? contractsDir = null, string? dataDirOverride = null)
        {
            _dataDirOverride = dataDirOverride;
            _contractsDir = contractsDir ?? ResolveDefaultContractsDir();

            var tableBytes = File.ReadAllBytes(Path.Combine(_contractsDir, "examined-types-table.json"));
            var limitsBytes = File.ReadAllBytes(Path.Combine(_contractsDir, "limits.json"));
            _table = ExaminedTypesTable.Parse(tableBytes);
            _limits = Limits.Parse(limitsBytes);
        }

        public string ExaminedTableRevision => _table.Revision;
        public string LimitsRevision => _limits.Revision;

        /// <summary>
        /// Rook.Gh2.Reader emits "" for the top-level document and cluster paths for nested documents.
        /// Treat "" and "/" (as well as null) as the outer top-level document, never an inner cluster document.
        /// </summary>
        public static bool IsInnerDocumentPath(string? docPath)
            => !string.IsNullOrEmpty(docPath) && docPath != "/";

        public static string ResolveDefaultContractsDir()
        {
            var baseDir = Path.GetDirectoryName(typeof(Gh2PolicyGuard).Assembly.Location) ?? AppContext.BaseDirectory;
            var candidate = Path.Combine(baseDir, "gh2-contracts");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            return Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "gh2", "contracts"));
        }

        public string ResolveDataDirectory()
        {
            if (!string.IsNullOrWhiteSpace(_dataDirOverride))
            {
                return Path.GetFullPath(_dataDirOverride);
            }

            var envDir = Environment.GetEnvironmentVariable("ROOK_GH2_DATA_DIR");
            if (!string.IsNullOrWhiteSpace(envDir))
            {
                return Path.GetFullPath(envDir);
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.GetFullPath(Path.Combine(localAppData, "Rook", "gh2"));
        }

        public TrustedRootsSnapshot LoadTrustedRoots()
        {
            var dataDir = ResolveDataDirectory();
            var rootsFile = Path.Combine(dataDir, "trusted-roots.json");
            if (Directory.Exists(rootsFile))
            {
                return new TrustedRootsSnapshot(
                    "malformed",
                    rootsFile,
                    Array.Empty<string>(),
                    Array.Empty<string>(),
                    "trusted-roots.json path points to a directory rather than a file.");
            }

            try
            {
                using var fs = new FileStream(rootsFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var doc = JsonDocument.Parse(fs);
                JsonElement arrayEl;
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    arrayEl = doc.RootElement;
                }
                else if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                         doc.RootElement.TryGetProperty("roots", out var nested) &&
                         nested.ValueKind == JsonValueKind.Array)
                {
                    arrayEl = nested;
                }
                else
                {
                    return new TrustedRootsSnapshot(
                        "malformed",
                        rootsFile,
                        Array.Empty<string>(),
                        Array.Empty<string>(),
                        "trusted-roots.json must be a JSON array of strings or an object with a 'roots' array.");
                }

                var validRoots = new List<string>();
                var unresolvable = new List<string>();
                foreach (var el in arrayEl.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.String)
                    {
                        return new TrustedRootsSnapshot(
                            "malformed",
                            rootsFile,
                            Array.Empty<string>(),
                            Array.Empty<string>(),
                            "trusted-roots.json entries must all be strings.");
                    }

                    var raw = el.GetString();
                    if (string.IsNullOrWhiteSpace(raw))
                    {
                        continue;
                    }

                    if (Directory.Exists(raw))
                    {
                        validRoots.Add(Path.GetFullPath(raw));
                    }
                    else
                    {
                        unresolvable.Add(raw);
                    }
                }

                return new TrustedRootsSnapshot("configured", rootsFile, validRoots, unresolvable, null);
            }
            catch (FileNotFoundException)
            {
                return new TrustedRootsSnapshot("unconfigured", rootsFile, Array.Empty<string>(), Array.Empty<string>(), null);
            }
            catch (DirectoryNotFoundException)
            {
                return new TrustedRootsSnapshot("unconfigured", rootsFile, Array.Empty<string>(), Array.Empty<string>(), null);
            }
            catch (Exception ex)
            {
                return new TrustedRootsSnapshot("malformed", rootsFile, Array.Empty<string>(), Array.Empty<string>(), ex.Message);
            }
        }

        public bool IsProtectedInternalWritePath(string candidatePath, out string? reason)
        {
            reason = null;
            if (string.IsNullOrWhiteSpace(candidatePath))
            {
                return false;
            }

            var dataDir = ResolveDataDirectory();
            var fullDataDir = NormalizeDir(ResolveRealPathWithExistingAncestor(dataDir, out var dataDirFailed));
            var fullCandidate = ResolveRealPathWithExistingAncestor(candidatePath, out var candFailed);
            if (dataDirFailed || candFailed)
            {
                reason = $"Could not canonically resolve write path '{candidatePath}'; refusing write to protect Rook internal GH2 store.";
                return true;
            }

            if (Directory.Exists(dataDir))
            {
                var cRes = Containment.IsContained(candidatePath, dataDir);
                if (cRes.Contained)
                {
                    reason = $"Write destination '{candidatePath}' targets Rook internal GH2 store '{cRes.ResolvedRoot ?? fullDataDir}'.";
                    return true;
                }

                if (!string.Equals(cRes.Reason, "outside", StringComparison.Ordinal))
                {
                    reason = $"Could not safely verify write path '{candidatePath}' against internal store ({cRes.Reason}).";
                    return true;
                }
            }

            var trimmedDataDir = fullDataDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fileName = Path.GetFileName(fullCandidate);
            var origName = Path.GetFileName(NormalizePathSafe(candidatePath));

            if (fullCandidate.StartsWith(fullDataDir, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fullCandidate, trimmedDataDir, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "trusted-roots.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(origName, "trusted-roots.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(fileName, "projects-registry.json", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(origName, "projects-registry.json", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"Write destination '{candidatePath}' targets Rook internal GH2 store '{fullDataDir}'.";
                return true;
            }

            return false;
        }

        public (bool Allowed, string? ErrorCode, string? Message, string CustodyMode) CheckPathAgainstPolicy(
            string path,
            bool forWrite,
            TrustedRootsSnapshot? cachedSnapshot = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return (false, "invalid_path", "File path is required.", "untrusted");
            }

            if (forWrite && IsProtectedInternalWritePath(path, out var protectedMsg))
            {
                return (false, "protected_internal_path_refused", protectedMsg, "untrusted");
            }

            var roots = cachedSnapshot ?? LoadTrustedRoots();
            if (roots.Status == "malformed")
            {
                return (false, "trusted_roots_malformed", roots.Error ?? "trusted-roots.json is malformed.", "untrusted");
            }

            if (roots.Status == "unconfigured")
            {
                return (true, null, null, "trusted_file");
            }

            if (roots.Roots.Count == 0)
            {
                return (false, "trusted_roots_empty", "trusted-roots.json is configured with an empty roots list.", "untrusted");
            }

            var (contained, reason) = CheckAnyRoot(path, roots.Roots);
            if (!contained)
            {
                return (false, "path_outside_trusted_roots", $"Path '{path}' is outside configured trusted roots ({reason}).", "untrusted");
            }

            return (true, null, null, "trusted_file");
        }

        public PreOpenCheckOutcome InspectArchiveForOpen(
            string path,
            IReadOnlyDictionary<Guid, LoadedPluginDescriptor> loadedPlugins,
            Func<Guid, CatalogueTypeMetadata?>? resolveTypeMetadata = null,
            Func<Guid, bool>? isKnownCatalogId = null,
            string? gh2BuildVersion = null)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Fail("missing_path", "Path is required to open a GH2 document.", "Provide the full path to a .ghz file.");
            }

            var ext = Path.GetExtension(path);
            if (string.Equals(ext, ".gh", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".ghx", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    "unsupported_format_use_gh1",
                    $"Legacy Grasshopper 1 file '{Path.GetFileName(path)}' cannot be opened cleanly via GH2 routes without migration modals.",
                    "Use gh_open_document / gh_document on Grasshopper 1 instead.");
            }

            if (!string.Equals(ext, ".ghz", StringComparison.OrdinalIgnoreCase))
            {
                return Fail(
                    "unsupported_file_extension",
                    $"Expected a .ghz Grasshopper 2 document, got '{ext}'.",
                    "Pass a valid .ghz file path.");
            }

            if (!File.Exists(path))
            {
                return Fail("file_not_found", $"File not found: '{path}'.", "Verify the .ghz path exists on disk.");
            }

            var roots = LoadTrustedRoots();
            var pathCheck = CheckPathAgainstPolicy(path, forWrite: false, roots);
            if (!pathCheck.Allowed)
            {
                return Fail(
                    pathCheck.ErrorCode!,
                    pathCheck.Message!,
                    roots.Status == "malformed"
                        ? $"Fix JSON syntax in '{roots.Path}' or remove it to use default local access."
                        : $"Add the folder containing '{path}' to '{roots.Path}' or remove trusted-roots.json.");
            }

            var budget = new AdmissionBudget(maxFiles: 64, maxBytes: 134_217_728L, maxWork: 100_000_000L);
            var visitedFiles = new List<string>();
            var n1Slots = new List<N1SlotDiagnostic>();
            var declaredDeps = new List<string>();
            var scripts = new List<string>();
            var thirdParty = new List<string>();
            var aiComponents = new List<string>();
            string? rootCanonicalPath = null;
            string? rootSha256 = null;

            var queue = new Queue<string>();
            queue.Enqueue(Path.GetFullPath(path));

            while (queue.Count > 0)
            {
                var currentPath = queue.Dequeue();
                var canonicalPath = ResolveRealPath(currentPath);
                if (budget.ContainsVisited(canonicalPath))
                {
                    continue;
                }

                byte[] outcomeBytes;
                long fileLength;
                try
                {
                    if (budget.Files >= budget.MaxFiles)
                    {
                        return Fail(
                            "file-limit-exceeded",
                            $"Admission budget exceeded before inspecting '{currentPath}': file-limit-exceeded (files={budget.Files}, bytes={budget.Bytes}, work={budget.Work}).",
                            "Split or simplify deeply nested Listen provider chains.");
                    }

                    var effectiveLimits = BuildRemainingLimits(budget);
                    var remainingWork = Math.Max(0L, budget.MaxWork - budget.Work);
                    using var stream = new FileStream(currentPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    fileLength = stream.Length;
                    if (fileLength > effectiveLimits.ArchiveBytes)
                    {
                        var isBudgetLimit = effectiveLimits.ArchiveBytes < _limits.ArchiveBytes;
                        return Fail(
                            isBudgetLimit ? "byte-limit-exceeded" : "archive_too_large",
                            $"Archive '{currentPath}' ({fileLength} bytes) exceeds allowed archive_bytes={effectiveLimits.ArchiveBytes}.",
                            "Split the GH2 definition into smaller modular files.");
                    }

                    var outcome = GhzReader.Inspect(stream, _table, effectiveLimits, remainingWork);
                    if (outcome.Refusal != null)
                    {
                        return Fail(
                            outcome.Refusal.Code,
                            $"R1 inspection refused '{currentPath}': {outcome.Refusal.Cause}",
                            "Repair or re-save the .ghz file in Grasshopper 2 before opening via Rook.");
                    }

                    outcomeBytes = outcome.CanonicalJson!;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    return Fail(
                        "file_read_failed",
                        $"Could not read '{currentPath}': {ex.Message}",
                        "Check file permissions and ensure the path is readable.");
                }

                using var json = JsonDocument.Parse(outcomeBytes);
                var rootEl = json.RootElement;
                var sha = rootEl.GetProperty("archive").GetProperty("sha256").GetString() ?? "";
                var totalWork = ComputeExpandedWork(rootEl);
                var expandedBytes = ComputeExpandedBytes(rootEl, fileLength);

                var decision = budget.TryAdmit(canonicalPath, expandedBytes, totalWork);
                if (!decision.Admitted)
                {
                    return Fail(
                        decision.Reason,
                        $"Admission budget exceeded while traversing '{currentPath}': {decision.Reason} (files={decision.Files}, bytes={decision.Bytes}, work={decision.Work}).",
                        "Split or simplify deeply nested Listen provider chains.");
                }

                if (rootCanonicalPath == null)
                {
                    rootCanonicalPath = canonicalPath;
                    rootSha256 = sha;
                }

                visitedFiles.Add(canonicalPath);

                // Check manifests against loaded GH2 plugins
                var manifestErr = CheckManifests(rootEl, loadedPlugins, isKnownCatalogId);
                if (manifestErr != null)
                {
                    return Fail(manifestErr.Value.Code, manifestErr.Value.Message, manifestErr.Value.NextAction);
                }

                var placeholderSet = GetKnownPlaceholderIds(gh2BuildVersion);

                // Scan objects[] ({ doc, examined, index, inner, instance_id, type_id })
                if (rootEl.TryGetProperty("objects", out var objectsEl) && objectsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var obj in objectsEl.EnumerateArray())
                    {
                        var typeIdStr = obj.TryGetProperty("type_id", out var tidEl) ? tidEl.GetString() : null;
                        if (!Guid.TryParse(typeIdStr, out var typeGuid))
                        {
                            continue;
                        }

                        if (placeholderSet.TryGetValue(typeGuid, out var phLabel))
                        {
                            return Fail(
                                "obsolete_placeholder_component",
                                $"Document '{Path.GetFileName(currentPath)}' contains disqualified obsolete/placeholder component {typeGuid} ({phLabel}).",
                                "Replace the obsolete component in Grasshopper 2 before opening via Rook.");
                        }

                        var meta = resolveTypeMetadata?.Invoke(typeGuid);
                        if (isKnownCatalogId != null && !isKnownCatalogId(typeGuid))
                        {
                            var label = meta?.DisplayName ?? typeIdStr;
                            return Fail(
                                "unknown_component_id",
                                $"Component '{label}' ({typeGuid}) is not registered in the loaded Grasshopper 2 catalogue.",
                                "Load the required GH2 plugin or verify the document opens cleanly in Rhino 9.");
                        }

                        if (meta != null)
                        {
                            if (meta.IsScript)
                            {
                                scripts.Add($"{meta.DisplayName} ({typeGuid})");
                            }

                            if (meta.IsAiComponent)
                            {
                                aiComponents.Add($"{meta.DisplayName} ({typeGuid})");
                            }

                            if (!meta.IsMcNeel && !string.IsNullOrWhiteSpace(meta.PluginName))
                            {
                                thirdParty.Add($"{meta.DisplayName} [{meta.PluginName}] ({typeGuid})");
                            }
                        }
                    }
                }

                // Scan top-level declared[] rows per rook.gh2.inspection/2
                if (rootEl.TryGetProperty("declared", out var declaredEl) && declaredEl.ValueKind == JsonValueKind.Array)
                {
                    var consumerDir = Path.GetDirectoryName(currentPath);
                    var predictionCtx = !string.IsNullOrWhiteSpace(consumerDir)
                        ? PredictionContext.File(consumerDir)
                        : PredictionContext.NoPath;

                    foreach (var row in declaredEl.EnumerateArray())
                    {
                        var docPath = row.TryGetProperty("doc", out var dpEl) ? dpEl.GetString() ?? "" : "";
                        var isInnerDoc = IsInnerDocumentPath(docPath);
                        var rowCtx = isInnerDoc ? PredictionContext.InnerDocument : predictionCtx;
                        var kind = row.TryGetProperty("kind", out var kEl) ? kEl.GetString() ?? "" : "";
                        var typeIdStr = row.TryGetProperty("type_id", out var tidEl) ? tidEl.GetString() : null;
                        var meta = Guid.TryParse(typeIdStr, out var tidGuid) ? resolveTypeMetadata?.Invoke(tidGuid) : null;

                        if (string.Equals(kind, "listen", StringComparison.OrdinalIgnoreCase))
                        {
                            InspectListenDeclaredRow(
                                row, currentPath, rowCtx, meta?.DisplayName, typeIdStr,
                                roots, out var err, queue, declaredDeps, n1Slots);
                            if (err != null)
                            {
                                return err;
                            }
                        }
                        else if (string.Equals(kind, "shout", StringComparison.OrdinalIgnoreCase))
                        {
                            var sp = row.TryGetProperty("stream_path", out var spEl) && spEl.ValueKind == JsonValueKind.String
                                ? spEl.GetString()
                                : null;
                            if (!string.IsNullOrWhiteSpace(sp))
                            {
                                declaredDeps.Add($"shout: '{sp}'");
                                var resolvedShout = ResolveSimpleCandidate(consumerDir, sp);
                                if (!string.IsNullOrWhiteSpace(resolvedShout))
                                {
                                    var writeCheck = CheckPathAgainstPolicy(resolvedShout, forWrite: true, roots);
                                    if (!writeCheck.Allowed)
                                    {
                                        return Fail(
                                            writeCheck.ErrorCode!,
                                            writeCheck.Message!,
                                            "Choose a Shout output path outside Rook's internal directory and inside trusted roots.");
                                    }
                                }
                            }
                        }
                        else if (string.Equals(kind, "data_to_file", StringComparison.OrdinalIgnoreCase))
                        {
                            var fp = row.TryGetProperty("file_path", out var fpEl) && fpEl.ValueKind == JsonValueKind.String
                                ? fpEl.GetString()
                                : null;
                            if (!string.IsNullOrWhiteSpace(fp))
                            {
                                declaredDeps.Add($"data_to_file: '{fp}'");
                                var resolvedTarget = ResolveSimpleCandidate(consumerDir, fp);
                                if (!string.IsNullOrWhiteSpace(resolvedTarget))
                                {
                                    var writeCheck = CheckPathAgainstPolicy(resolvedTarget, forWrite: true, roots);
                                    if (!writeCheck.Allowed)
                                    {
                                        return Fail(
                                            writeCheck.ErrorCode!,
                                            writeCheck.Message!,
                                            "Choose a DataToFile output path outside Rook's internal directory and inside trusted roots.");
                                    }
                                }
                            }
                        }
                        else if (string.Equals(kind, "data_from_file", StringComparison.OrdinalIgnoreCase))
                        {
                            var dffErr = ValidateDeclaredDataFromFileRow(row, consumerDir, roots, declaredDeps);
                            if (dffErr != null)
                            {
                                return dffErr;
                            }
                        }
                    }
                }
            }

            return new PreOpenCheckOutcome(
                Allowed: true,
                ErrorCode: null,
                Message: null,
                NextAction: null,
                CanonicalPath: rootCanonicalPath,
                ContentSha256: rootSha256,
                CustodyMode: pathCheck.CustodyMode,
                VisitedFiles: visitedFiles,
                N1Slots: n1Slots,
                DeclaredDependencies: declaredDeps,
                Scripts: scripts.Distinct().ToList(),
                ThirdPartyTypes: thirdParty.Distinct().ToList(),
                AiComponents: aiComponents.Distinct().ToList());
        }

        public PreOpenCheckOutcome? ValidateDeclaredDataFromFileRow(
            JsonElement row,
            string? consumerDir,
            TrustedRootsSnapshot roots,
            List<string> declaredDeps)
        {
            var dffActiveSlot = row.TryGetProperty("active_slot", out var actEl) &&
                                actEl.ValueKind == JsonValueKind.Number &&
                                actEl.TryGetInt32(out var actIdx)
                ? actIdx
                : 0;
            if (!row.TryGetProperty("slots", out var dffSlots) || dffSlots.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            foreach (var slotEl in dffSlots.EnumerateArray())
            {
                var slotIdx = slotEl.TryGetProperty("slot", out var sEl) &&
                              sEl.ValueKind == JsonValueKind.Number &&
                              sEl.TryGetInt32(out var si)
                    ? si
                    : -1;
                var slotPath = slotEl.TryGetProperty("path", out var pEl) && pEl.ValueKind == JsonValueKind.String
                    ? pEl.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(slotPath))
                {
                    continue;
                }

                var isActive = slotIdx == dffActiveSlot;
                declaredDeps.Add($"data_from_file[{slotIdx}]: '{slotPath}' active={isActive}");
                if (!isActive)
                {
                    continue;
                }

                if (Path.IsPathFullyQualified(slotPath))
                {
                    var readCheck = CheckPathAgainstPolicy(slotPath, forWrite: false, roots);
                    if (!readCheck.Allowed)
                    {
                        return Fail(
                            readCheck.ErrorCode!,
                            readCheck.Message!,
                            "Move the DataFromFile source inside configured trusted roots or update trusted-roots.json.");
                    }
                    continue;
                }

                // DataFromFile.Process passes relative paths straight to File.ReadAllBytes (Environment.CurrentDirectory);
                // check both CWD resolution and consumerDir resolution so neither can escape trusted roots.
                var cwdCandidate = Path.GetFullPath(slotPath);
                var cwdCheck = CheckPathAgainstPolicy(cwdCandidate, forWrite: false, roots);
                if (!cwdCheck.Allowed)
                {
                    return Fail(
                        cwdCheck.ErrorCode!,
                        cwdCheck.Message!,
                        "Move the DataFromFile source inside configured trusted roots or use an approved rooted path.");
                }

                var resolvedSource = ResolveSimpleCandidate(consumerDir, slotPath);
                if (!string.IsNullOrWhiteSpace(resolvedSource))
                {
                    var readCheck = CheckPathAgainstPolicy(resolvedSource, forWrite: false, roots);
                    if (!readCheck.Allowed)
                    {
                        return Fail(
                            readCheck.ErrorCode!,
                            readCheck.Message!,
                            "Move the DataFromFile source inside configured trusted roots or update trusted-roots.json.");
                    }
                }
            }

            return null;
        }

        private void InspectListenDeclaredRow(
            JsonElement row,
            string currentPath,
            PredictionContext rowCtx,
            string? displayName,
            string? typeIdStr,
            TrustedRootsSnapshot roots,
            out PreOpenCheckOutcome? errorOutcome,
            Queue<string> queue,
            List<string> declaredDeps,
            List<N1SlotDiagnostic> n1Slots)
        {
            errorOutcome = null;
            if (!row.TryGetProperty("slots", out var slotsEl) || slotsEl.ValueKind != JsonValueKind.Array)
            {
                return;
            }

            var activeSlot = row.TryGetProperty("active_slot", out var actEl) &&
                             actEl.ValueKind == JsonValueKind.Number &&
                             actEl.TryGetInt32(out var aIdx)
                ? aIdx
                : -1;

            foreach (var slotEl in slotsEl.EnumerateArray())
            {
                var slotIdx = slotEl.TryGetProperty("slot", out var idxEl) &&
                              idxEl.ValueKind == JsonValueKind.Number &&
                              idxEl.TryGetInt32(out var si)
                    ? si
                    : -1;
                var isActive = slotIdx >= 0 && slotIdx == activeSlot;
                var relStored = ParseStoredPath(slotEl, "relative");
                var absStored = ParseStoredPath(slotEl, "absolute");
                if (relStored == null && absStored == null)
                {
                    continue;
                }

                var listenSlot = new ListenSlot(absStored, relStored);
                var materialized = ProviderPrediction.Materialize(listenSlot, rowCtx);
                var relPath = materialized.Relative;
                var absPath = materialized.Absolute;

                declaredDeps.Add($"listen[{slotIdx}]: rel='{relPath ?? ""}' abs='{absPath ?? ""}' active={isActive}");

                if (!isActive)
                {
                    // Disclose inactive slots in declaredDeps without enforcing or traversing them.
                    continue;
                }

                var relExists = !string.IsNullOrWhiteSpace(relPath) && File.Exists(relPath);
                var absExists = !string.IsNullOrWhiteSpace(absPath) && File.Exists(absPath);

                // Capability-First D1: admit N1 missing-relative slots with valid Absolute target,
                // recording diagnostic info cleanly without blocking open.
                if (!string.IsNullOrWhiteSpace(relPath) && !relExists && absExists)
                {
                    var containedAbs = CheckPathAgainstPolicy(absPath!, forWrite: false, roots).Allowed;
                    n1Slots.Add(new N1SlotDiagnostic(
                        currentPath,
                        displayName,
                        typeIdStr,
                        slotIdx,
                        relPath,
                        absPath!,
                        containedAbs,
                        N1MissingRelative: true));
                }

                var prediction = ProviderPrediction.Predict(listenSlot, rowCtx, File.Exists);
                var chosen = prediction.Candidate;
                if (string.IsNullOrWhiteSpace(chosen))
                {
                    continue;
                }

                var depCheck = CheckPathAgainstPolicy(chosen, forWrite: false, roots);
                if (!depCheck.Allowed)
                {
                    errorOutcome = Fail(
                        depCheck.ErrorCode!,
                        depCheck.Message!,
                        "Move provider inside configured trusted root or update trusted-roots.json.");
                    return;
                }

                var chosenExt = Path.GetExtension(chosen);
                if (string.Equals(chosenExt, ".gh", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(chosenExt, ".ghx", StringComparison.OrdinalIgnoreCase))
                {
                    errorOutcome = Fail(
                        "unsupported_provider_format",
                        $"Listen dependency '{chosen}' uses legacy GH1 format (.gh/.ghx).",
                        "Convert the dependency to .ghz before opening in GH2.");
                    return;
                }

                if (string.Equals(chosenExt, ".ghz", StringComparison.OrdinalIgnoreCase))
                {
                    queue.Enqueue(chosen);
                }
            }
        }

        private static StoredPath? ParseStoredPath(JsonElement slotEl, string propertyName)
        {
            if (!slotEl.TryGetProperty(propertyName, out var formEl) || formEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var folders = new List<string>();
            if (formEl.TryGetProperty("folders", out var fEl) && fEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in fEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is string s)
                    {
                        folders.Add(s);
                    }
                }
            }

            var file = formEl.TryGetProperty("file", out var fileEl) && fileEl.ValueKind == JsonValueKind.String
                ? fileEl.GetString() ?? ""
                : "";
            var ext = formEl.TryGetProperty("extension", out var extEl) && extEl.ValueKind == JsonValueKind.String
                ? extEl.GetString() ?? ""
                : "";

            return new StoredPath(folders.ToArray(), file, ext);
        }

        private static long ComputeExpandedWork(JsonElement rootEl)
        {
            if (!rootEl.TryGetProperty("work", out var workEl) || workEl.ValueKind != JsonValueKind.Object)
            {
                return 0L;
            }

            if (!workEl.TryGetProperty("expanded", out var expEl) || expEl.ValueKind != JsonValueKind.Object)
            {
                return 0L;
            }

            long work = 0;
            if (expEl.TryGetProperty("nodes", out var nEl) && nEl.TryGetInt64(out var nodes)) work += nodes;
            if (expEl.TryGetProperty("elements", out var eEl) && eEl.TryGetInt64(out var elements)) work += elements;
            if (expEl.TryGetProperty("items", out var iEl) && iEl.TryGetInt64(out var items)) work += items;
            if (expEl.TryGetProperty("objects", out var oEl) && oEl.TryGetInt64(out var objects)) work += objects;
            return work;
        }

        private static long ComputeExpandedBytes(JsonElement rootEl, long fallbackFileLength)
        {
            if (rootEl.TryGetProperty("work", out var workEl) &&
                workEl.ValueKind == JsonValueKind.Object &&
                workEl.TryGetProperty("expanded", out var expEl) &&
                expEl.ValueKind == JsonValueKind.Object &&
                expEl.TryGetProperty("bytes", out var bEl) &&
                bEl.TryGetInt64(out var expBytes) &&
                expBytes >= 0)
            {
                return expBytes;
            }

            return fallbackFileLength;
        }

        public Limits BuildRemainingLimits(AdmissionBudget budget)
        {
            var remainingBytes = Math.Max(0L, budget.MaxBytes - budget.Bytes);
            var remainingWork = Math.Max(0L, budget.MaxWork - budget.Work);
            var dict = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var name in Limits.Names)
            {
                dict[name] = _limits[name];
            }

            dict["archive_bytes"] = Math.Min(_limits.ArchiveBytes, remainingBytes);
            dict["entry_uncompressed_bytes"] = Math.Min(_limits.EntryUncompressedBytes, remainingBytes);
            dict["total_uncompressed_bytes"] = Math.Min(_limits.TotalUncompressedBytes, remainingBytes);
            dict["expanded_bytes"] = Math.Min(_limits.ExpandedBytes, remainingBytes);
            dict["total_work"] = Math.Min(_limits.TotalWork, remainingWork);
            dict["expanded_objects"] = Math.Min(_limits.ExpandedObjects, remainingWork);
            return new Limits(_limits.Revision, dict);
        }

        private static Version NormalizeVersion(Version v) =>
            new(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));

        private static bool TryParseFlexibleVersion(string? raw, out Version ver)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                ver = new Version(0, 0, 0, 0);
                return false;
            }

            var trimmed = raw.Trim();
            if (int.TryParse(trimmed, out var majorOnly) && majorOnly >= 0)
            {
                ver = new Version(majorOnly, 0, 0, 0);
                return true;
            }

            return Version.TryParse(trimmed, out ver!);
        }

        public static (string Code, string Message, string NextAction)? CheckManifests(
            JsonElement rootEl,
            IReadOnlyDictionary<Guid, LoadedPluginDescriptor> loadedPlugins,
            Func<Guid, bool>? isKnownCatalogId = null)
        {
            if (!rootEl.TryGetProperty("manifests", out var mEl) || mEl.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            (string Code, string Message, string NextAction)? ValidateEntries(JsonElement entriesEl, string label)
            {
                foreach (var entry in entriesEl.EnumerateArray())
                {
                    var idStr = entry.TryGetProperty("id", out var idProp) ? idProp.GetString() : null;
                    var name = entry.TryGetProperty("name", out var nmProp) ? nmProp.GetString() : idStr;
                    var reqVer = entry.TryGetProperty("version", out var vProp) ? vProp.GetString() : null;
                    if (!Guid.TryParse(idStr, out var pid))
                    {
                        continue;
                    }

                    if (!loadedPlugins.TryGetValue(pid, out var loaded))
                    {
                        return (
                            "missing_required_plugin",
                            $"Required {label} '{name}' ({pid}) is not loaded in Rhino 9.",
                            "Install/load the required Grasshopper 2 plugin or check gh2_status.");
                    }

                    var isCore = (entry.TryGetProperty("core", out var cEl) && cEl.ValueKind == JsonValueKind.True) || loaded.IsMcNeel;
                    if (isCore)
                    {
                        // Per GH2 PluginRequirement.IsSatisfied, a loaded core plugin always satisfies requirement metadata.
                        continue;
                    }

                    if (isKnownCatalogId != null &&
                        entry.TryGetProperty("objects", out var objsEl) &&
                        objsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var objItem in objsEl.EnumerateArray())
                        {
                            var objIdStr = objItem.GetString();
                            if (Guid.TryParse(objIdStr, out var objGuid) && !isKnownCatalogId(objGuid))
                            {
                                return (
                                    "incompatible_plugin_version",
                                    $"Plugin '{name}' ({pid}) is loaded (version {loaded.Version}) but required object type {objGuid} could not be resolved.",
                                    "Update the Grasshopper 2 plugin version in Rhino 9.");
                            }
                        }

                        // Per GH2 PluginRequirement.IsSatisfied, a loaded plugin with zero unresolved object types
                        // (including an empty objects list) satisfies the requirement regardless of version.
                        continue;
                    }

                    if (isKnownCatalogId != null)
                    {
                        // Legacy manifest entries (e.g., Plugins.txt) carry no per-object GUIDs; when the plugin is loaded,
                        // GH2 resolves objects by type table with zero unresolved types rather than rejecting on version metadata.
                        continue;
                    }

                    if (TryParseFlexibleVersion(reqVer, out var minVer) &&
                        TryParseFlexibleVersion(loaded.Version, out var actualVer) &&
                        NormalizeVersion(actualVer) < NormalizeVersion(minVer))
                    {
                        return (
                            "incompatible_plugin_version",
                            $"Plugin '{name}' requires version >= {reqVer}, but loaded version is {loaded.Version}.",
                            "Update the Grasshopper 2 plugin version in Rhino 9.");
                    }
                }
                return null;
            }

            if (mEl.TryGetProperty("requirements", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
            {
                var err = ValidateEntries(reqEl, "GH2 plugin");
                if (err != null) return err;
            }

            if (mEl.TryGetProperty("plugins_txt", out var pEl) && pEl.ValueKind == JsonValueKind.Array)
            {
                var err = ValidateEntries(pEl, "legacy Plugins.txt entry");
                if (err != null) return err;
            }

            return null;
        }

        private static (bool Contained, string Reason) CheckAnyRoot(string path, IReadOnlyList<string> roots)
        {
            var lastReason = "outside";
            foreach (var root in roots)
            {
                var res = Containment.IsContained(path, root);
                if (res.Contained)
                {
                    return (true, res.Reason);
                }
                lastReason = res.Reason;
            }
            return (false, lastReason);
        }

        private static string? ResolveSimpleCandidate(string? consumerDir, string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return null;
            }

            if (Path.IsPathRooted(raw))
            {
                return Path.GetFullPath(raw);
            }

            return !string.IsNullOrWhiteSpace(consumerDir) ? Path.GetFullPath(Path.Combine(consumerDir, raw)) : null;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(
            SafeFileHandle hFile,
            char[] lpszFilePath,
            uint cchFilePath,
            uint dwFlags);

        private static string? TryResolveFinalWindowsPath(string existingPath, out bool notFound, out bool failed)
        {
            notFound = false;
            failed = false;
            if (!OperatingSystem.IsWindows())
            {
                return null;
            }

            const uint fileShareAll = 0x00000001 | 0x00000002 | 0x00000004;
            const uint openExisting = 3;
            const uint fileFlagBackupSemantics = 0x02000000;
            const uint fileFlagOpenReparsePoint = 0x00200000;
            const int errorFileNotFound = 2;
            const int errorPathNotFound = 3;

            using var handle = CreateFileW(
                existingPath,
                0,
                fileShareAll,
                IntPtr.Zero,
                openExisting,
                fileFlagBackupSemantics,
                IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var winErr = Marshal.GetLastWin32Error();
                using var reparseHandle = CreateFileW(
                    existingPath,
                    0,
                    fileShareAll,
                    IntPtr.Zero,
                    openExisting,
                    fileFlagBackupSemantics | fileFlagOpenReparsePoint,
                    IntPtr.Zero);
                if (!reparseHandle.IsInvalid)
                {
                    // Reparse point itself exists, but its target could not be opened (unresolvable link).
                    failed = true;
                    return null;
                }

                if (winErr == errorFileNotFound || winErr == errorPathNotFound)
                {
                    notFound = true;
                }
                else
                {
                    failed = true;
                }
                return null;
            }

            var buf = new char[1024];
            var len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, 0);
            if (len == 0)
            {
                failed = true;
                return null;
            }
            if (len >= buf.Length)
            {
                buf = new char[len + 1];
                len = GetFinalPathNameByHandleW(handle, buf, (uint)buf.Length, 0);
                if (len == 0 || len >= buf.Length)
                {
                    failed = true;
                    return null;
                }
            }

            var finalPath = new string(buf, 0, (int)len);
            if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            {
                finalPath = @"\\" + finalPath.Substring(@"\\?\UNC\".Length);
            }
            else if (finalPath.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
            {
                finalPath = finalPath.Substring(@"\\?\".Length);
            }
            return finalPath;
        }

        private static string ResolveRealPath(string path)
            => ResolveRealPathWithExistingAncestor(path, out _);

        public static string ResolveRealPathWithExistingAncestor(string path)
            => ResolveRealPathWithExistingAncestor(path, out _);

        public static string ResolveRealPathWithExistingAncestor(string path, out bool resolutionFailed)
        {
            resolutionFailed = false;
            var normalized = NormalizePathSafe(path);
            try
            {
                if (!OperatingSystem.IsWindows())
                {
                    var remainingUnix = new Stack<string>();
                    var cursorUnix = normalized;
                    while (!string.IsNullOrEmpty(cursorUnix) && !File.Exists(cursorUnix) && !Directory.Exists(cursorUnix))
                    {
                        var parentUnix = Path.GetDirectoryName(cursorUnix);
                        if (string.IsNullOrEmpty(parentUnix) || string.Equals(parentUnix, cursorUnix, StringComparison.Ordinal))
                        {
                            resolutionFailed = true;
                            return normalized;
                        }
                        remainingUnix.Push(Path.GetFileName(cursorUnix));
                        cursorUnix = parentUnix;
                    }
                    var baseUnix = File.Exists(cursorUnix)
                        ? new FileInfo(cursorUnix).ResolveLinkTarget(true)?.FullName ?? cursorUnix
                        : new DirectoryInfo(cursorUnix).ResolveLinkTarget(true)?.FullName ?? cursorUnix;
                    while (remainingUnix.Count > 0) baseUnix = Path.Combine(baseUnix, remainingUnix.Pop());
                    return Path.GetFullPath(baseUnix);
                }

                var remaining = new Stack<string>();
                var cursor = normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (cursor.Length == 2 && cursor[1] == ':')
                {
                    cursor += Path.DirectorySeparatorChar;
                }

                string? resolvedBase = null;
                while (!string.IsNullOrEmpty(cursor))
                {
                    var winFinal = TryResolveFinalWindowsPath(cursor, out var notFound, out var winFailed);
                    if (winFinal != null)
                    {
                        resolvedBase = winFinal;
                        break;
                    }

                    if (winFailed || !notFound)
                    {
                        resolutionFailed = true;
                        return normalized;
                    }

                    var parent = Path.GetDirectoryName(cursor);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, cursor, StringComparison.OrdinalIgnoreCase))
                    {
                        resolutionFailed = true;
                        return normalized;
                    }
                    remaining.Push(Path.GetFileName(cursor));
                    cursor = parent;
                }

                if (resolvedBase == null)
                {
                    resolutionFailed = true;
                    return normalized;
                }

                var result = resolvedBase;
                while (remaining.Count > 0)
                {
                    result = Path.Combine(result, remaining.Pop());
                }

                return Path.GetFullPath(result);
            }
            catch
            {
                resolutionFailed = true;
                return normalized;
            }
        }

        private static string NormalizeDir(string dir)
        {
            var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return full + Path.DirectorySeparatorChar;
        }

        private static string NormalizePathSafe(string path)
        {
            try
            {
                return Path.GetFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        private static PreOpenCheckOutcome Fail(string code, string msg, string nextAction) =>
            new(
                Allowed: false,
                ErrorCode: code,
                Message: msg,
                NextAction: nextAction,
                CanonicalPath: null,
                ContentSha256: null,
                CustodyMode: "untrusted",
                VisitedFiles: Array.Empty<string>(),
                N1Slots: Array.Empty<N1SlotDiagnostic>(),
                DeclaredDependencies: Array.Empty<string>(),
                Scripts: Array.Empty<string>(),
                ThirdPartyTypes: Array.Empty<string>(),
                AiComponents: Array.Empty<string>());
    }
}
