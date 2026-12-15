using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Rhino;
using Rook.Artifacts;
using Rook.Services;
using Rook.Services.Reconstruction;
using Rook.Services.Reconstruction.Fal;

namespace Rook.Handlers
{
    public sealed class ReconstructionOpHandler
    {
        public const string OpModels = "models";
        public const string OpSubmit = "submit_job";
        public const string OpListJobs = "list_jobs";
        public const string OpStatus = "job_status";
        public const string OpCancel = "cancel_job";
        public const string OpResult = "job_result";
        public const string OpPrepareImport = "prepare_import";
        public const string OpRecordImport = "record_import";
        public const string OpCleanupPreparedImport = "cleanup_prepared_import";
        public const string OpImportPackage = "import_package";
        public const string OpRemoveBackground = "remove_background";
        public const string OpAssembleViewSet = "assemble_view_set";
        public const string OpPostprocess = "postprocess_job";
        public const string OpProviderBalance = "provider_balance";

        public const int DefaultListJobsLimit = 50;

        private readonly ReconstructionModelCatalog _catalog;
        private readonly ReconstructionJobManager _manager;
        private readonly ArtifactStore _store;
        private readonly IReconstructionViewSetAssembler _viewSetAssembler;
        private readonly IReconstructionImportClient? _importClient;
        private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _recordImportLocks = new();

        public ReconstructionOpHandler(
            ReconstructionModelCatalog catalog,
            ReconstructionJobManager manager,
            ArtifactStore store,
            IReconstructionViewSetAssembler viewSetAssembler,
            IReconstructionImportClient? importClient = null)
        {
            _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
            _manager = manager ?? throw new ArgumentNullException(nameof(manager));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _viewSetAssembler = viewSetAssembler ?? throw new ArgumentNullException(nameof(viewSetAssembler));
            _importClient = importClient;
        }

        // Exposed only so RookSubsystemRoot can dispose the background-execution manager during
        // subsystem teardown (mirrors the image/video subsystems). Not part of the op surface.
        internal ReconstructionJobManager Manager => _manager;

        public async Task<ApiResponse> DispatchAsync(
            string? body,
            CancellationToken cancellationToken = default,
            ReconstructionExecutionContext? executionContext = null)
        {
            Dictionary<string, JsonElement> args;
            try { args = ParseObjectBody(body); }
            catch (ArgumentException ex)
            {
                return Fail(Failure("invalid_request", ex.Message, "body"), 400);
            }

            var op = GetStringArg(args, "op");
            if (string.IsNullOrEmpty(op))
                return Fail(Failure("invalid_request", "Reconstruction request missing required 'op' discriminator.", "op"), 400);

            try
            {
                return op switch
                {
                    OpSubmit => await SubmitAsync(body, cancellationToken, executionContext).ConfigureAwait(false),
                    OpRemoveBackground => await RemoveBackgroundAsync(body, cancellationToken, executionContext).ConfigureAwait(false),
                    OpPostprocess => await PostprocessAsync(body, cancellationToken, executionContext).ConfigureAwait(false),
                    OpProviderBalance => await ProviderBalanceAsync(args, cancellationToken).ConfigureAwait(false),
                    OpStatus => await StatusAsync(args, cancellationToken).ConfigureAwait(false),
                    OpCancel => await CancelAsync(args, cancellationToken).ConfigureAwait(false),
                    OpImportPackage => await ImportAsync(args, cancellationToken).ConfigureAwait(false),
                    OpModels or OpListJobs or OpResult or OpPrepareImport or OpRecordImport or OpCleanupPreparedImport =>
                        DispatchOffUi(body),
                    _ => Fail(Failure("invalid_request", $"Unknown reconstruction op '{op}'.", "op"), 400),
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine(
                    $"Rook Reconstruction: unhandled error in async op '{op}': {ex.GetType().Name}: {ex.Message}");
                return Fail(
                    Failure("execution_failed", $"Reconstruction op '{op}' failed unexpectedly.", null, retryable: true),
                    500);
            }
        }

        public ApiResponse DispatchOffUi(string? body)
        {
            Dictionary<string, JsonElement> args;
            try { args = ParseObjectBody(body); }
            catch (ArgumentException ex)
            {
                return Fail(Failure("invalid_request", ex.Message, "body"), 400);
            }

            var op = GetStringArg(args, "op");
            if (string.IsNullOrEmpty(op))
                return Fail(Failure("invalid_request", "Reconstruction request missing required 'op' discriminator.", "op"), 400);

            try
            {
                return op switch
                {
                    OpModels => Models(args),
                    OpListJobs => ListJobs(args),
                    OpResult => Result(args),
                    OpPrepareImport => PrepareImport(args),
                    OpRecordImport => RecordImport(args),
                    OpCleanupPreparedImport => CleanupPreparedImport(args),
                    OpAssembleViewSet => AssembleViewSet(args, body),
                    OpSubmit or OpStatus or OpCancel or OpImportPackage or OpRemoveBackground
                        or OpPostprocess or OpProviderBalance => Fail(
                        Failure("invalid_request", $"op '{op}' must be routed through the async dispatcher, not the off-UI dispatcher.", "op"),
                        400),
                    _ => Fail(Failure("invalid_request", $"Unknown reconstruction op '{op}'.", "op"), 400),
                };
            }
            catch (Exception ex)
            {
                RhinoApp.WriteLine(
                    $"Rook Reconstruction: unhandled error in off-UI op '{op}': {ex.GetType().Name}: {ex.Message}");
                return Fail(
                    Failure("execution_failed", $"Reconstruction op '{op}' failed unexpectedly.", null, retryable: true),
                    500);
            }
        }

        private static bool ProducesImportable3D(ReconstructionModelEntry m)
            => !string.Equals(m.Task, "remove_background", StringComparison.Ordinal)
                && !string.Equals(m.Task, "postprocess_3d", StringComparison.Ordinal)
                && m.OutputRoles.Any(r => ReconstructionPackageMaterializer.ImportableAssetRoles.Contains(r));

        private static bool IsPostprocessModel(ReconstructionModelEntry m)
            => string.Equals(m.Task, "postprocess_3d", StringComparison.Ordinal);

        private ApiResponse Models(Dictionary<string, JsonElement> args)
        {
            var includeExperimental = GetBoolArg(args, "include_experimental") ?? false;
            var includeHidden = GetBoolArg(args, "include_hidden") ?? false;
            var allListed = _catalog.List(includeExperimental, includeHidden);
            return Ok(new Dictionary<string, object?>
            {
                ["models"] = allListed
                    .Where(ProducesImportable3D)
                    .Select(ModelToObj)
                    .ToArray(),
                ["postprocess_models"] = allListed
                    .Where(IsPostprocessModel)
                    .Select(ModelToObj)
                    .ToArray(),
                ["include_experimental"] = includeExperimental,
                ["include_hidden"] = includeHidden,
                ["warnings"] = _catalog.Warnings.ToArray(),
                ["catalog_warnings"] = _catalog.Warnings.ToArray(),
            });
        }

        private async Task<ApiResponse> SubmitAsync(
            string? body,
            CancellationToken ct,
            ReconstructionExecutionContext? executionContext = null)
        {
            var parsed = ReconstructionSubmitRequestParser.Parse(body);
            if (!parsed.Success)
                return Fail(parsed.Failure!, StatusFor(parsed.Failure!));

            var result = await _manager.SubmitAsync(parsed.Request!, ct, executionContext)
                .ConfigureAwait(false);
            if (!result.Success)
                return Fail(result.Failure!, StatusFor(result.Failure!));

            return Ok(JobToObj(result.Job!));
        }

        // Explicit background-removal op. Parses the minimal bg-removal request
        // ({source_artifact_id (required), source_role? (default "image"), model_id?}) into a submit
        // request with empty options + empty preprocessing chain, then drives the manager's dedicated
        // remove_background entry. Returns the same job envelope as SubmitAsync on success.
        private async Task<ApiResponse> RemoveBackgroundAsync(
            string? body,
            CancellationToken ct,
            ReconstructionExecutionContext? executionContext = null)
        {
            Dictionary<string, JsonElement> args;
            try { args = ParseObjectBody(body); }
            catch (ArgumentException ex)
            {
                return Fail(Failure("invalid_request", ex.Message, "body"), 400);
            }

            if (!TryParseGuid(args, "source_artifact_id", out var sourceArtifactId, out var failure))
                return Fail(failure!, 400);

            var sourceRole = GetStringArg(args, "source_role");
            sourceRole = string.IsNullOrWhiteSpace(sourceRole) ? "image" : sourceRole;
            var modelId = GetStringArg(args, "model_id") ?? string.Empty;

            var request = new ReconstructionSubmitRequest(
                sourceArtifactId,
                sourceRole!,
                modelId,
                Array.Empty<ReconstructionPreprocessingStageRequest>(),
                new JsonObject(),
                EstimateRequested: false);

            var result = await _manager.SubmitRemoveBackgroundAsync(request, ct, executionContext).ConfigureAwait(false);
            if (!result.Success)
                return Fail(result.Failure!, StatusFor(result.Failure!));

            return Ok(JobToObj(result.Job!));
        }

        private async Task<ApiResponse> PostprocessAsync(
            string? body,
            CancellationToken ct,
            ReconstructionExecutionContext? executionContext = null)
        {
            JsonObject root;
            try
            {
                root = JsonNode.Parse(body!) as JsonObject
                    ?? throw new JsonException("Expected a JSON object.");
            }
            catch (Exception ex) when (ex is JsonException or ArgumentNullException)
            {
                return Fail(Failure("invalid_json", "Request body must be a JSON object.", "body"), 400);
            }

            var pkgStr = ReadString(root, "source_package_id");
            if (!Guid.TryParse(pkgStr, out var sourcePackageId) || sourcePackageId == Guid.Empty)
                return Fail(Failure("invalid_request", "source_package_id must be a valid non-empty GUID.", "source_package_id"), 400);

            var operation = ReadString(root, "operation")?.Trim();
            if (string.IsNullOrWhiteSpace(operation))
                return Fail(Failure("invalid_request", "operation is required.", "operation"), 400);

            var modelId = ReadString(root, "model_id");
            var options = new JsonObject();
            if (root.TryGetPropertyValue("options", out var optionsNode) && optionsNode is not null)
            {
                if (optionsNode is not JsonObject optObj)
                    return Fail(Failure("invalid_request", "options must be a JSON object.", "options"), 400);
                options = (JsonObject)optObj.DeepClone();
            }
            var allowExperimental = false;
            if (root.TryGetPropertyValue("allow_experimental_model", out var allowNode) && allowNode is not null)
            {
                if (allowNode is JsonValue allowVal && allowVal.TryGetValue<bool>(out var flag))
                    allowExperimental = flag;
                else
                    return Fail(Failure("invalid_request", "allow_experimental_model must be a boolean.", "allow_experimental_model"), 400);
            }

            var result = await _manager.PostprocessAsync(
                new ReconstructionPostprocessRequest(
                    sourcePackageId,
                    operation!,
                    modelId,
                    options,
                    allowExperimental),
                ct,
                executionContext).ConfigureAwait(false);
            if (!result.Success)
                return Fail(result.Failure!, StatusFor(result.Failure!));

            return Ok(JobToObj(result.Job!));
        }

        private async Task<ApiResponse> ProviderBalanceAsync(
            Dictionary<string, JsonElement> args,
            CancellationToken ct)
        {
            var provider = GetStringArg(args, "provider");
            var providerId = string.IsNullOrWhiteSpace(provider) ? "tripo" : provider!.Trim().ToLowerInvariant();
            var balance = await _manager.GetBalanceAsync(providerId, ct).ConfigureAwait(false);
            return Ok(new Dictionary<string, object?>
            {
                ["provider"] = balance.Provider,
                ["configured"] = balance.Configured,
                ["available"] = balance.Available,
                ["balance"] = balance.Balance,
                ["frozen"] = balance.Frozen,
                ["unit"] = balance.Unit,
                ["fetched_at"] = balance.FetchedAt.ToString("O", CultureInfo.InvariantCulture),
                ["error"] = balance.Error,
            });
        }

        // Thin adapter to the native importer (loopback client). The native route stays
        // authoritative; this op forwards the typed import request and relays the unwrapped result.
        private async Task<ApiResponse> ImportAsync(
            Dictionary<string, JsonElement> args,
            CancellationToken ct)
        {
            if (!TryParseGuid(args, "package_id", out var packageId, out var failure))
                return Fail(failure!, 400);
            if (_importClient is null)
                return Fail(Failure("native_unavailable", "Reconstruction import client is not configured.", null, retryable: true), 503);

            var targetSize = TryGetOptionalPositiveDouble(args, "target_size", out var sizeFailure);
            if (sizeFailure is not null) return Fail(sizeFailure, 400);

            Guid? importId = null;
            var rawImportId = GetStringArg(args, "import_id");
            if (!string.IsNullOrWhiteSpace(rawImportId))
            {
                if (!Guid.TryParse(rawImportId, out var parsedImportId) || parsedImportId == Guid.Empty)
                    return Fail(Failure("invalid_request", "import_id must be a valid non-empty GUID.", "import_id"), 400);
                importId = parsedImportId;
            }

            IReadOnlyList<string>? repairImportedIds = null;
            if (args.TryGetValue("repair_imported_ids", out var repairEl) && repairEl.ValueKind != JsonValueKind.Null)
            {
                if (repairEl.ValueKind != JsonValueKind.Array)
                    return Fail(Failure("invalid_request", "repair_imported_ids must be a non-empty array of UUID strings.", "repair_imported_ids"), 400);
                var list = new List<string>();
                foreach (var item in repairEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String
                        || !Guid.TryParse(item.GetString(), out var objGuid)
                        || objGuid == Guid.Empty)
                    {
                        return Fail(Failure("invalid_request", "repair_imported_ids entries must be non-empty UUID strings.", "repair_imported_ids"), 400);
                    }
                    list.Add(objGuid.ToString("D"));
                }
                if (list.Count == 0)
                    return Fail(Failure("invalid_request", "repair_imported_ids cannot be empty.", "repair_imported_ids"), 400);
                if (!importId.HasValue)
                    return Fail(Failure("invalid_request", "import_id is required when repair_imported_ids is supplied.", "import_id"), 400);
                repairImportedIds = list;
            }

            TryGetOptionalJsonNode(args, "applied_transform", out var appliedTransformNode);
            TryGetOptionalJsonNode(args, "warnings", out var warningsNode);

            var req = new ReconstructionImportRequest(
                PackageId: packageId,
                TargetLayer: GetStringArg(args, "targetLayer"),
                AssetRole: GetStringArg(args, "assetRole") ?? GetStringArg(args, "asset_role"),
                ImportMode: GetStringArg(args, "import_mode"),
                TargetSize: targetSize,
                SizeAxis: GetStringArg(args, "size_axis"),
                UpAxisFix: GetStringArg(args, "up_axis_fix"),
                Grounding: GetStringArg(args, "grounding"),
                ImportId: importId,
                RepairImportedIds: repairImportedIds,
                ImportModeApplied: GetStringArg(args, "import_mode_applied"),
                JobId: GetStringArg(args, "job_id"),
                Path: GetStringArg(args, "path"),
                SourcePath: GetStringArg(args, "source_path"),
                AppliedTransform: appliedTransformNode,
                Warnings: warningsNode);

            var outcome = await _importClient.ImportAsync(req, ct).ConfigureAwait(false);
            if (!outcome.Success)
                return Fail(outcome.Failure!, StatusFor(outcome.Failure!));
            return Ok(outcome.Data!);
        }

        private ApiResponse ListJobs(Dictionary<string, JsonElement> args)
        {
            var limit = TryGetOptionalPositiveInt(args, "limit", out var limitFailure);
            if (limitFailure is not null) return Fail(limitFailure, 400);

            var result = _manager.List(limit ?? DefaultListJobsLimit);
            return Ok(new Dictionary<string, object?>
            {
                ["jobs"] = result.Jobs.Select(j => JobToObj(j, _store)).ToArray(),
                ["warnings"] = result.Warnings.Select(WarningToObj).ToArray(),
                ["applied_limit"] = result.AppliedLimit,
            });
        }

        private async Task<ApiResponse> StatusAsync(
            Dictionary<string, JsonElement> args,
            CancellationToken ct)
        {
            if (!TryParseJobId(args, out var jobId, out var failure))
                return Fail(failure!, 400);

            var result = await _manager.StatusAsync(jobId, ct).ConfigureAwait(false);
            if (!result.Success)
                return Fail(result.Failure!, StatusFor(result.Failure!));

            var job = JobToObj(result.Job!, _store);
            job["result_available"] = result.ResultAvailable;
            return Ok(new Dictionary<string, object?>
            {
                ["job"] = job,
                ["result_available"] = result.ResultAvailable,
                ["warnings"] = Array.Empty<object>(),
            });
        }

        private async Task<ApiResponse> CancelAsync(
            Dictionary<string, JsonElement> args,
            CancellationToken ct)
        {
            if (!TryParseJobId(args, out var jobId, out var failure))
                return Fail(failure!, 400);

            var result = await _manager.CancelAsync(jobId, ct).ConfigureAwait(false);
            if (result.Failure is not null)
                return Fail(result.Failure, StatusFor(result.Failure));

            return Ok(new Dictionary<string, object?>
            {
                ["job_id"] = jobId.ToString("D"),
                ["state"] = StateToString(result.State),
                ["local_stop_only"] = result.LocalStopOnly,
            });
        }

        private ApiResponse Result(Dictionary<string, JsonElement> args)
        {
            if (!TryParseJobId(args, out var jobId, out var failure))
                return Fail(failure!, 400);

            var result = _manager.Result(jobId);
            if (!result.Success)
                return Fail(result.Failure!, StatusFor(result.Failure!));

            // Pure serializer over the manager-owned result kind — never re-infer from artifacts.
            var data = new Dictionary<string, object?>
            {
                ["job_id"] = result.JobId.ToString("D"),
                ["result_artifact_id"] = result.ResultArtifactId?.ToString("D"),
                ["result_available"] = result.ResultAvailable,
                ["result_kind"] = result.ResultKind,
                ["warnings"] = result.Warnings.Select(WarningToObj).ToArray(),
            };
            if (string.Equals(result.ResultKind, ReconstructionArtifactKinds.PreprocessedImage, StringComparison.Ordinal))
            {
                // Non-3D result: image-role metadata, never a 3D package summary.
                data["asset_roles"] = (result.AssetRoles ?? Array.Empty<string>()).ToArray();
                data["package"] = null;
            }
            else
            {
                // 3D package: PackageSummary is built ONLY here (the envelope says it's a package).
                data["package"] = result.ResultArtifactId.HasValue && result.ResultAvailable
                    ? PackageSummary(result.ResultArtifactId.Value)
                    : null;
            }
            return Ok(data);
        }

        private ApiResponse PrepareImport(Dictionary<string, JsonElement> args)
        {
            if (!TryParseGuid(args, "package_id", out var packageId, out var failure))
                return Fail(failure!, 400);

            if (!ValidateSmartImportOptions(args, out failure))
                return Fail(failure!, 400);

            var package = _store.Get(packageId);
            if (package is null)
                return Fail(Failure("not_found", "Reconstruction package was not found.", "package_id"), 404);
            if (!string.Equals(package.Kind, ReconstructionArtifactKinds.Package, StringComparison.Ordinal))
                return Fail(Failure("invalid_request", "Artifact is not a reconstruction package.", "package_id"), 400);

            var manifest = ReadImportManifest(packageId, out failure);
            if (failure is not null) return Fail(failure, StatusFor(failure));

            var requestedRole = GetStringArg(args, "assetRole")
                ?? GetStringArg(args, "asset_role");
            var assetRole = ResolveAssetRole(package, manifest!, requestedRole, out failure);
            if (failure is not null) return Fail(failure, StatusFor(failure));
            var providerFileNames = ProviderFileNamesByRole(packageId, package);
            var assetPath = _store.GetBlobAbsolutePath(packageId, assetRole!);
            var importId = ImportIdForPrepare(args);
            var primaryFileName = FileNameForRole(providerFileNames, assetRole!, assetPath);
            var companionFiles = CompanionFiles(package, manifest!, assetRole!, providerFileNames).ToArray();
            var packageDir = Path.GetDirectoryName(assetPath);
            if (string.IsNullOrWhiteSpace(packageDir))
                return Fail(Failure("invalid_package", "Reconstruction package directory could not be resolved.", "package_id"), 400);

            if (HasRecordedImportId(manifest!, importId))
                return Fail(Failure("import_id_conflict", $"Import ID '{importId:D}' has already been used for this package.", "import_id"), 409);

            var finalBundleDir = Path.Combine(packageDir, $"import_bundle_{importId:N}");
            if (Directory.Exists(finalBundleDir))
                return Fail(Failure("import_id_conflict", $"Import bundle for '{importId:D}' already exists.", "import_id"), 409);

            var attemptTempDir = Path.Combine(packageDir, ".tmp-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            var needsGeometryBundle = string.Equals(assetRole, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal)
                || string.Equals(assetRole, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal);
            var stagedGlbFileName = string.Equals(assetRole, ReconstructionFileRoles.ModelGlb, StringComparison.Ordinal)
                ? $"rook_{packageId.ToString("N").Substring(0, 8)}_{importId.ToString("N").Substring(0, 8)}_model_glb.glb"
                : null;

            var importPath = assetPath;
            string? sourcePath = null;
            var bundleCommitted = false;
            var prepareWarnings = new List<object?>();
            try
            {
                Directory.CreateDirectory(attemptTempDir);

                if (stagedGlbFileName is not null)
                {
                    if (!ReconstructionAssetConfinement.ValidateGlbFile(assetPath, out var glbError))
                        return Fail(Failure("invalid_package", glbError!, "package_id"), 400);
                    File.Copy(assetPath, Path.Combine(attemptTempDir, stagedGlbFileName), overwrite: false);
                    sourcePath = assetPath;
                }
                else if (needsGeometryBundle)
                {
                    var staged = StageAndValidateImportBundle(
                        assetRole!,
                        assetPath,
                        primaryFileName,
                        attemptTempDir,
                        companionFiles,
                        out failure);
                    if (failure is not null)
                        return Fail(failure, StatusFor(failure));
                    importPath = staged!;
                    sourcePath = assetPath;
                }

                var materialRepair = StageMaterialRepair(
                    package,
                    assetRole!,
                    importPath,
                    importId,
                    attemptTempDir,
                    providerFileNames,
                    prepareWarnings,
                    out _,
                    out failure);
                if (failure is not null)
                    return Fail(failure, StatusFor(failure));

                try
                {
                    Directory.Move(attemptTempDir, finalBundleDir);
                    bundleCommitted = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (Directory.Exists(finalBundleDir))
                        return Fail(Failure("import_id_conflict", $"Import bundle for '{importId:D}' already exists.", "import_id"), 409);
                    return Fail(Failure("import_failed", "Reconstruction import bundle could not be committed.", null, retryable: true), 500);
                }

                if (needsGeometryBundle)
                    importPath = Path.Combine(finalBundleDir, primaryFileName);
                else if (stagedGlbFileName is not null)
                    importPath = Path.Combine(finalBundleDir, stagedGlbFileName);

                if (materialRepair is not null
                    && materialRepair.TryGetValue("maps", out var mapsObj)
                    && mapsObj is List<object?> mapsList)
                {
                    foreach (var item in mapsList)
                    {
                        if (item is Dictionary<string, object?> mapEntry
                            && mapEntry.TryGetValue("path", out var stagedMapPathObj)
                            && stagedMapPathObj is string stagedMapPath
                            && stagedMapPath.StartsWith(attemptTempDir, StringComparison.OrdinalIgnoreCase))
                        {
                            mapEntry["path"] = Path.Combine(finalBundleDir, "textures", Path.GetFileName(stagedMapPath));
                        }
                    }
                }

                var providerId = ReadString(package.Metadata, "provider");
                var defaultUpAxisFix = string.Equals(providerId, "tripo", StringComparison.OrdinalIgnoreCase)
                    && (string.Equals(assetRole, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal)
                        || string.Equals(assetRole, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal))
                        ? "y_to_z"
                        : "none";

                var data = new Dictionary<string, object?>
                {
                    ["package_id"] = packageId.ToString("D"),
                    ["job_id"] = ReadString(package.Metadata, "job_id"),
                    ["import_id"] = importId.ToString("D"),
                    ["asset_role"] = assetRole,
                    ["path"] = importPath,
                    ["file_name"] = primaryFileName,
                    ["targetLayer"] = GetStringArg(args, "targetLayer"),
                    ["companion_files"] = companionFiles,
                    ["default_up_axis_fix"] = defaultUpAxisFix,
                };
                if (materialRepair is not null)
                    data["material_repair"] = materialRepair;
                if (bundleCommitted)
                    data["bundle_path"] = finalBundleDir;
                if (!string.IsNullOrWhiteSpace(sourcePath))
                    data["source_path"] = sourcePath;
                if (prepareWarnings.Count > 0)
                    data["warnings"] = prepareWarnings;
                return Ok(data);
            }
            finally
            {
                if (!bundleCommitted)
                    TryDeleteDirectory(attemptTempDir);
            }
        }

        private static bool HasRecordedImportId(JsonObject manifest, Guid importId)
        {
            if (manifest["imports"] is not JsonArray imports)
                return false;
            var needle = importId.ToString("D");
            foreach (var item in imports)
            {
                if (item is JsonObject obj && string.Equals(ReadString(obj, "import_id"), needle, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private ApiResponse RecordImport(Dictionary<string, JsonElement> args)
        {
            if (!TryParseGuid(args, "package_id", out var packageId, out var failure))
                return Fail(failure!, 400);

            var package = _store.Get(packageId);
            if (package is null)
                return Fail(Failure("not_found", "Reconstruction package was not found.", "package_id"), 404);
            if (!string.Equals(package.Kind, ReconstructionArtifactKinds.Package, StringComparison.Ordinal))
                return Fail(Failure("invalid_request", "Artifact is not a reconstruction package.", "package_id"), 400);
            if (GetBoolArg(args, "validate_only") == true)
            {
                return Ok(new Dictionary<string, object?>
                {
                    ["package_id"] = packageId.ToString("D"),
                    ["valid"] = true,
                });
            }

            var importId = GetStringArg(args, "import_id");
            if (!Guid.TryParse(importId, out var parsedImportId) || parsedImportId == Guid.Empty)
                parsedImportId = Guid.NewGuid();

            var packageGate = _recordImportLocks.GetOrAdd(packageId, _ => new SemaphoreSlim(1, 1));
            var lockDir = Path.Combine(_store.StagingRoot, "locks");
            Directory.CreateDirectory(lockDir);
            var lockBasePath = Path.Combine(lockDir, $"{packageId:D}-import-manifest");

            packageGate.Wait();
            try
            {
                using var crossProcessLock = JobLedgerWriter.AcquireCrossProcessLock(lockBasePath, CancellationToken.None);

                var manifest = ReadImportManifest(packageId, out failure);
                if (failure is not null) return Fail(failure, StatusFor(failure));

                var imports = manifest!["imports"] as JsonArray;
                if (imports is null)
                {
                    imports = new JsonArray();
                    manifest["imports"] = imports;
                }

                JsonObject? existingEntry = null;
                var existingIndex = -1;
                for (var i = 0; i < imports.Count; i++)
                {
                    if (imports[i] is JsonObject existing
                        && string.Equals(ReadString(existing, "import_id"), parsedImportId.ToString("D"), StringComparison.Ordinal))
                    {
                        existingEntry = existing;
                        existingIndex = i;
                        break;
                    }
                }

                var incomingJobId = GetStringArg(args, "job_id");
                var incomingAssetRole = GetStringArg(args, "asset_role") ?? GetStringArg(args, "assetRole");
                var incomingPath = GetStringArg(args, "path");
                var incomingSourcePath = GetStringArg(args, "source_path");
                var existingAssetRole = existingEntry is not null ? ReadString(existingEntry, "asset_role") : null;
                var resolvedAssetRole = !string.IsNullOrWhiteSpace(incomingAssetRole)
                    && !(string.Equals(incomingAssetRole, "model", StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(existingAssetRole))
                        ? incomingAssetRole
                        : existingAssetRole ?? incomingAssetRole;

                var importEntry = new JsonObject
                {
                    ["import_id"] = parsedImportId.ToString("D"),
                    ["job_id"] = !string.IsNullOrWhiteSpace(incomingJobId) ? incomingJobId : (existingEntry is not null ? ReadString(existingEntry, "job_id") : null),
                    ["asset_role"] = resolvedAssetRole,
                    ["path"] = !string.IsNullOrWhiteSpace(incomingPath) ? incomingPath : (existingEntry is not null ? ReadString(existingEntry, "path") : null),
                    ["source_path"] = !string.IsNullOrWhiteSpace(incomingSourcePath) ? incomingSourcePath : (existingEntry is not null ? ReadString(existingEntry, "source_path") : null),
                    ["imported_ids"] = ReadStringArray(args, "imported_ids"),
                    ["associated"] = GetBoolArg(args, "associated") ?? false,
                    ["association_error"] = GetStringArg(args, "association_error"),
                    ["recorded_at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                };

                var importModeApplied = GetStringArg(args, "import_mode_applied");
                if (!string.IsNullOrWhiteSpace(importModeApplied))
                    importEntry["import_mode_applied"] = importModeApplied;
                else if (existingEntry?["import_mode_applied"] is JsonNode existingModeNode)
                    importEntry["import_mode_applied"] = existingModeNode.DeepClone();

                if (TryGetOptionalJsonNode(args, "applied_transform", out var transformNode) && transformNode is not null)
                    importEntry["applied_transform"] = transformNode;
                else if (existingEntry?["applied_transform"] is JsonNode existingTransformNode)
                    importEntry["applied_transform"] = existingTransformNode.DeepClone();

                if (TryGetOptionalJsonNode(args, "warnings", out var warningsNode) && warningsNode is not null)
                    importEntry["warnings"] = warningsNode;
                else if (existingEntry?["warnings"] is JsonNode existingWarningsNode)
                    importEntry["warnings"] = existingWarningsNode.DeepClone();

                var replacedExisting = existingIndex >= 0;
                if (replacedExisting)
                    imports[existingIndex] = importEntry;
                else
                    imports.Add(importEntry);

                var replaced = _store.ReplaceJsonBlob(
                    packageId,
                    ReconstructionFileRoles.ImportManifest,
                    manifest);
                if (!replaced.Success)
                {
                    return Fail(
                        Failure(
                            "import_history_failed",
                            replaced.Message ?? "Import history could not be recorded.",
                            null,
                            retryable: true),
                        500);
                }

                return Ok(new Dictionary<string, object?>
                {
                    ["package_id"] = packageId.ToString("D"),
                    ["import_id"] = parsedImportId.ToString("D"),
                    ["recorded"] = true,
                    ["idempotent_replay"] = replacedExisting,
                });
            }
            finally
            {
                packageGate.Release();
            }
        }

        private ApiResponse CleanupPreparedImport(Dictionary<string, JsonElement> args)
        {
            if (!TryParseGuid(args, "package_id", out var packageId, out var failure))
                return Fail(failure!, 400);
            if (!TryParseGuid(args, "import_id", out var importId, out failure))
                return Fail(failure!, 400);

            var candidatePath = GetStringArg(args, "bundle_path") ?? GetStringArg(args, "path");
            if (string.IsNullOrWhiteSpace(candidatePath))
                return Fail(Failure("invalid_request", "path is required.", "path"), 400);

            var package = _store.Get(packageId);
            if (package is null)
                return Fail(Failure("not_found", "Reconstruction package was not found.", "package_id"), 404);
            if (!string.Equals(package.Kind, ReconstructionArtifactKinds.Package, StringComparison.Ordinal))
                return Fail(Failure("invalid_request", "Artifact is not a reconstruction package.", "package_id"), 400);
            if (package.Files.Count == 0)
                return Fail(Failure("invalid_package", "Reconstruction package has no files.", "package_id"), 400);

            var artifactDir = Path.GetDirectoryName(_store.GetBlobAbsolutePath(packageId, package.Files[0].Role));
            if (string.IsNullOrWhiteSpace(artifactDir))
                return Fail(Failure("invalid_package", "Reconstruction package directory could not be resolved.", "package_id"), 400);

            var expectedBundleDir = Path.GetFullPath(Path.Combine(artifactDir, $"import_bundle_{importId:N}"));
            var expectedPrefix = expectedBundleDir.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? expectedBundleDir
                : expectedBundleDir + Path.DirectorySeparatorChar;
            var requestedFullPath = Path.GetFullPath(candidatePath!);
            var insideExpectedBundle = string.Equals(requestedFullPath, expectedBundleDir, StringComparison.OrdinalIgnoreCase)
                || requestedFullPath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase);
            if (!insideExpectedBundle)
            {
                return Fail(
                    Failure("invalid_request", "path is not the prepared import bundle for import_id.", "path"),
                    400);
            }

            if (!Directory.Exists(expectedBundleDir))
            {
                return Ok(new Dictionary<string, object?>
                {
                    ["package_id"] = packageId.ToString("D"),
                    ["import_id"] = importId.ToString("D"),
                    ["bundle_path"] = expectedBundleDir,
                    ["removed"] = false,
                });
            }

            try
            {
                Directory.Delete(expectedBundleDir, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Fail(
                    Failure(
                        "cleanup_failed",
                        "Prepared reconstruction import bundle could not be removed.",
                        null,
                        retryable: true),
                    500);
            }

            return Ok(new Dictionary<string, object?>
            {
                ["package_id"] = packageId.ToString("D"),
                ["import_id"] = importId.ToString("D"),
                ["bundle_path"] = expectedBundleDir,
                ["removed"] = true,
            });
        }

        private ApiResponse AssembleViewSet(Dictionary<string, JsonElement> args, string? body)
        {
            var request = ReconstructionViewSetRequest.TryParse(body, out var parseFailure);
            if (request is null)
                return Fail(parseFailure!, StatusFor(parseFailure!));

            var outcome = _viewSetAssembler.Assemble(request);
            if (!outcome.Success)
                return Fail(outcome.Failure!, StatusFor(outcome.Failure!));

            var artifact = outcome.Artifact!;
            return Ok(new Dictionary<string, object?>
            {
                ["view_set_artifact_id"] = artifact.Id.ToString("D"),
                ["kind"] = artifact.Kind,
                ["slots_expected"] = outcome.SlotsExpected,
                ["slots_present"] = outcome.SlotsPresent,
                ["complete"] = outcome.Complete,
                ["parent_ids"] = artifact.ParentIds.Select(p => p.ToString("D")).ToArray(),
                ["views"] = outcome.Views,   // assembler-built rows; same source as artifact metadata (no drift)
                ["warnings"] = Array.Empty<object>(),
            });
        }

        private JsonObject? ReadImportManifest(
            Guid packageId,
            out ReconstructionFailure? failure)
        {
            failure = null;
            try
            {
                return JsonNode.Parse(File.ReadAllText(
                    _store.GetBlobAbsolutePath(
                        packageId,
                        ReconstructionFileRoles.ImportManifest))) as JsonObject
                    ?? throw new JsonException("import_manifest must be a JSON object.");
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidOperationException)
            {
                failure = Failure(
                    "invalid_package",
                    "Reconstruction package import_manifest could not be read.",
                    "package_id",
                    retryable: false);
                return null;
            }
        }

        private static string? ResolveAssetRole(
            Artifact package,
            JsonObject manifest,
            string? requestedRole,
            out ReconstructionFailure? failure)
        {
            failure = null;
            if (!string.IsNullOrWhiteSpace(requestedRole))
            {
                if (!ReconstructionPackageMaterializer.ImportableAssetRoles.Contains(requestedRole!))
                {
                    failure = Failure("invalid_request", "Requested assetRole is not an importable model role.", "assetRole");
                    return null;
                }
                if (HasRole(package, requestedRole!))
                    return requestedRole;
                failure = Failure("invalid_request", "Requested assetRole does not exist in the package.", "assetRole");
                return null;
            }

            var preferred = ReadString(manifest, "preferred_asset");
            if (!string.IsNullOrWhiteSpace(preferred)
                && ReconstructionPackageMaterializer.ImportableAssetRoles.Contains(preferred!)
                && HasRole(package, preferred!))
                return preferred;

            if (manifest["fallback_order"] is JsonArray fallbackOrder)
            {
                foreach (var roleNode in fallbackOrder)
                {
                    if (roleNode is JsonValue value
                        && value.TryGetValue<string>(out var role)
                        && ReconstructionPackageMaterializer.ImportableAssetRoles.Contains(role)
                        && HasRole(package, role))
                    {
                        return role;
                    }
                }
            }

            failure = Failure("invalid_package", "No importable model asset exists in the package.", "package_id");
            return null;
        }

        private IEnumerable<Dictionary<string, object?>> CompanionFiles(
            Artifact package,
            JsonObject manifest,
            string assetRole,
            IReadOnlyDictionary<string, string> providerFileNames)
        {
            var emitted = new HashSet<string>(StringComparer.Ordinal);

            if (manifest["asset_bindings"]?[assetRole]?["companion_roles"] is JsonArray companions)
            {
                foreach (var roleNode in companions)
                {
                    if (roleNode is JsonValue value &&
                        value.TryGetValue<string>(out var role) &&
                        HasRole(package, role) &&
                        emitted.Add(role))
                    {
                        yield return CompanionEntry(package, role, providerFileNames);
                    }
                }
            }

            // The static manifest binds only the generic `texture` companion, but PBR packages carry
            // detailed texture roles (texture_base_color, texture_normal, …) the result mapper emits per
            // map. Stage every texture* role present in the package so an OBJ/MTL bundle imports with all
            // of its images even when no generic `texture` blob exists.
            if (string.Equals(assetRole, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal))
            {
                foreach (var file in package.Files)
                {
                    if (file.Role.StartsWith("texture", StringComparison.Ordinal) && emitted.Add(file.Role))
                        yield return CompanionEntry(package, file.Role, providerFileNames);
                }
            }
        }

        private Dictionary<string, object?> CompanionEntry(
            Artifact package,
            string role,
            IReadOnlyDictionary<string, string> providerFileNames)
        {
            var path = _store.GetBlobAbsolutePath(package.Id, role);
            return new Dictionary<string, object?>
            {
                ["role"] = role,
                ["path"] = path,
                ["file_name"] = FileNameForRole(providerFileNames, role, path),
            };
        }

        private static bool ValidateSmartImportOptions(
            Dictionary<string, JsonElement> args,
            out ReconstructionFailure? failure)
        {
            failure = null;

            if (TryGetValidatedOptionString(args, "import_mode", out var importMode, out failure))
            {
                if (importMode is not null && importMode is not ("mesh" or "subd"))
                {
                    failure = Failure("invalid_request", "import_mode must be 'mesh' or 'subd'.", "import_mode");
                    return false;
                }
            }
            else if (failure is not null)
            {
                return false;
            }

            if (TryGetOptionalPositiveDouble(args, "target_size", out failure) is null && failure is not null)
                return false;

            if (TryGetValidatedOptionString(args, "size_axis", out var sizeAxis, out failure))
            {
                if (sizeAxis is not null && sizeAxis is not ("height" or "max_dimension"))
                {
                    failure = Failure("invalid_request", "size_axis must be 'height' or 'max_dimension'.", "size_axis");
                    return false;
                }
            }
            else if (failure is not null)
            {
                return false;
            }

            if (TryGetValidatedOptionString(args, "up_axis_fix", out var upAxisFix, out failure))
            {
                if (upAxisFix is not null && upAxisFix is not ("none" or "y_to_z"))
                {
                    failure = Failure("invalid_request", "up_axis_fix must be 'none' or 'y_to_z'.", "up_axis_fix");
                    return false;
                }
            }
            else if (failure is not null)
            {
                return false;
            }

            if (TryGetValidatedOptionString(args, "grounding", out var grounding, out failure))
            {
                if (grounding is not null && grounding is not ("none" or "world_z0" or "cplane"))
                {
                    failure = Failure("invalid_request", "grounding must be 'none', 'world_z0', or 'cplane'.", "grounding");
                    return false;
                }
            }
            else if (failure is not null)
            {
                return false;
            }

            return true;
        }

        private static bool TryGetValidatedOptionString(
            Dictionary<string, JsonElement> args,
            string field,
            out string? value,
            out ReconstructionFailure? failure)
        {
            value = null;
            failure = null;
            if (!args.TryGetValue(field, out var el) || el.ValueKind == JsonValueKind.Null)
                return false;
            if (el.ValueKind != JsonValueKind.String)
            {
                failure = Failure("invalid_request", $"{field} must be a string.", field);
                return false;
            }
            value = el.GetString();
            if (string.IsNullOrWhiteSpace(value))
            {
                failure = Failure("invalid_request", $"{field} cannot be empty.", field);
                return false;
            }
            return true;
        }

        private Dictionary<string, object?>? StageMaterialRepair(
            Artifact package,
            string assetRole,
            string importPath,
            Guid importId,
            string? bundleDir,
            IReadOnlyDictionary<string, string> providerFileNames,
            List<object?> prepareWarnings,
            out bool bundleCreated,
            out ReconstructionFailure? failure)
        {
            bundleCreated = false;
            failure = null;

            if (string.Equals(assetRole, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal)
                && ReconstructionAssetConfinement.CountBinaryFbxMaterials(importPath, out var fbxMaterialCount)
                && fbxMaterialCount > 1)
            {
                prepareWarnings.Add(new Dictionary<string, object?>
                {
                    ["code"] = "multi_material_repair_skipped",
                    ["message"] = $"Skipped single-material PBR repair because FBX defines {fbxMaterialCount} materials.",
                });
                return null;
            }

            if (string.Equals(assetRole, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal)
                && HasRole(package, ReconstructionFileRoles.MaterialMtl))
            {
                var mtlPath = _store.GetBlobAbsolutePath(package.Id, ReconstructionFileRoles.MaterialMtl);
                var mtlMaterialCount = ReconstructionAssetConfinement.CountMtlMaterials(mtlPath);
                if (mtlMaterialCount > 1)
                {
                    prepareWarnings.Add(new Dictionary<string, object?>
                    {
                        ["code"] = "multi_material_repair_skipped",
                        ["message"] = $"Skipped single-material PBR repair because MTL defines {mtlMaterialCount} materials.",
                    });
                    return null;
                }
            }

            var materialName = "Rook Reconstruction " + importId.ToString("N").Substring(0, 8);
            var texPrefix = $"rook_{package.Id:N}".Substring(0, 13) + $"_{importId:N}".Substring(0, 9);

            var baseColorRole = BaseColorTextureRole(package);
            if (baseColorRole is not null)
            {
                var roleChannels = new List<(string Channel, string Role)>
                {
                    ("base_color", baseColorRole),
                };
                if (HasRole(package, "texture_normal"))
                    roleChannels.Add(("normal", "texture_normal"));
                if (HasRole(package, "texture_roughness"))
                    roleChannels.Add(("roughness", "texture_roughness"));
                if (HasRole(package, "texture_metallic"))
                    roleChannels.Add(("metallic", "texture_metallic"));

                var texturesDir = string.IsNullOrWhiteSpace(bundleDir) ? null : Path.Combine(bundleDir!, "textures");
                if (texturesDir is not null)
                {
                    try
                    {
                        bundleCreated = !Directory.Exists(bundleDir!);
                        Directory.CreateDirectory(texturesDir);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        failure = Failure("import_failed", "Material repair texture staging directory could not be created.", null, retryable: true);
                        return null;
                    }
                }

                var maps = new List<object?>();
                foreach (var (channel, role) in roleChannels)
                {
                    var srcPath = _store.GetBlobAbsolutePath(package.Id, role);
                    var stagedPath = srcPath;
                    if (texturesDir is not null && File.Exists(srcPath))
                    {
                        var ext = Path.GetExtension(srcPath);
                        if (string.IsNullOrWhiteSpace(ext)) ext = ".png";
                        var uniqueDest = Path.Combine(texturesDir, $"{texPrefix}_{role}{ext}");
                        try
                        {
                            File.Copy(srcPath, uniqueDest, overwrite: true);
                            stagedPath = uniqueDest;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            failure = Failure("import_failed", "Material repair texture could not be staged.", null, retryable: true);
                            return null;
                        }
                    }

                    maps.Add(new Dictionary<string, object?>
                    {
                        ["channel"] = channel,
                        ["role"] = role,
                        ["path"] = stagedPath,
                        ["file_name"] = FileNameForRole(providerFileNames, role, srcPath),
                    });
                }

                return new Dictionary<string, object?>
                {
                    ["material_name"] = materialName,
                    ["maps"] = maps,
                };
            }

            if (string.Equals(assetRole, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(bundleDir))
            {
                var texturesDir = Path.Combine(bundleDir!, "textures");
                try
                {
                    var existedBefore = Directory.Exists(bundleDir!);
                    if (!ReconstructionAssetConfinement.ExtractBinaryFbxEmbeddedPbrTextures(
                            importPath,
                            texturesDir,
                            texPrefix,
                            out var fbxTextures,
                            out var fbxErr))
                    {
                        failure = Failure("invalid_package", fbxErr ?? "Embedded FBX textures could not be extracted.", "package_id");
                        return null;
                    }

                    if (fbxTextures.Count == 0)
                        return null;

                    if (!existedBefore)
                        bundleCreated = true;

                    var fbxMaps = new List<object?>();
                    foreach (var channel in new[] { "base_color", "normal", "roughness", "metallic" })
                    {
                        if (!fbxTextures.TryGetValue(channel, out var tex))
                            continue;
                        fbxMaps.Add(new Dictionary<string, object?>
                        {
                            ["channel"] = channel,
                            ["role"] = "fbx_embedded_" + channel,
                            ["path"] = tex.Path,
                            ["file_name"] = tex.FileName,
                        });
                    }

                    if (fbxMaps.Count > 0)
                    {
                        return new Dictionary<string, object?>
                        {
                            ["material_name"] = materialName,
                            ["maps"] = fbxMaps,
                        };
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failure = Failure("import_failed", "Embedded FBX textures could not be staged.", null, retryable: true);
                    return null;
                }
            }

            return null;
        }

        private static string? BaseColorTextureRole(Artifact package)
        {
            if (HasRole(package, "texture_base_color"))
                return "texture_base_color";
            if (HasRole(package, ReconstructionFileRoles.Texture))
                return ReconstructionFileRoles.Texture;

            return package.Files
                .Select(f => f.Role)
                .FirstOrDefault(r =>
                    r.StartsWith("texture", StringComparison.Ordinal)
                    && (r.IndexOf("albedo", StringComparison.OrdinalIgnoreCase) >= 0
                        || r.IndexOf("diffuse", StringComparison.OrdinalIgnoreCase) >= 0
                        || r.IndexOf("color", StringComparison.OrdinalIgnoreCase) >= 0));
        }

        private string? StageAndValidateImportBundle(
            string assetRole,
            string sourcePath,
            string primaryFileName,
            string bundleDir,
            IReadOnlyList<Dictionary<string, object?>> companionFiles,
            out ReconstructionFailure? failure)
        {
            failure = null;
            if (string.IsNullOrWhiteSpace(bundleDir) || !File.Exists(sourcePath))
            {
                failure = Failure(
                    "invalid_package",
                    $"Reconstruction {assetRole} source file was not found.",
                    "package_id");
                return null;
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!ReserveImportFileName(names, primaryFileName, out failure))
                return null;

            foreach (var companion in companionFiles)
            {
                var companionPath = companion.TryGetValue("path", out var pathObj)
                    ? pathObj as string
                    : null;
                var companionName = companion.TryGetValue("file_name", out var nameObj)
                    ? nameObj as string
                    : null;
                if (string.IsNullOrWhiteSpace(companionPath) || !File.Exists(companionPath))
                {
                    failure = Failure(
                        "invalid_package",
                        $"Reconstruction {assetRole} companion file was not found.",
                        "package_id");
                    return null;
                }
                if (!ReserveImportFileName(names, companionName ?? Path.GetFileName(companionPath), out failure))
                    return null;
            }

            try
            {
                Directory.CreateDirectory(bundleDir);
                var stagedPrimary = Path.Combine(bundleDir, primaryFileName);
                File.Copy(sourcePath, stagedPrimary, overwrite: false);
                var mtlPaths = new List<string>();
                var declaredMtlNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var declaredTextureNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var declaredCompanionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var companion in companionFiles)
                {
                    var companionPath = (string)companion["path"]!;
                    var companionName = (string)companion["file_name"]!;
                    var companionRole = companion.TryGetValue("role", out var r) ? r as string : null;
                    var dest = Path.Combine(bundleDir, companionName);
                    File.Copy(companionPath, dest, overwrite: false);
                    declaredCompanionNames.Add(companionName);
                    if (string.Equals(companionRole, ReconstructionFileRoles.MaterialMtl, StringComparison.Ordinal))
                    {
                        declaredMtlNames.Add(companionName);
                        mtlPaths.Add(dest);
                    }
                    else if (!string.IsNullOrWhiteSpace(companionRole)
                        && companionRole!.StartsWith("texture", StringComparison.Ordinal))
                    {
                        declaredTextureNames.Add(companionName);
                    }
                }

                if (string.Equals(assetRole, ReconstructionFileRoles.ModelObj, StringComparison.Ordinal))
                {
                    if (!ReconstructionAssetConfinement.ValidateObjAndMtlBundle(
                            stagedPrimary, mtlPaths, declaredMtlNames, declaredTextureNames, out var objErr))
                    {
                        failure = Failure("invalid_package", objErr!, "package_id");
                        return null;
                    }
                }
                else if (string.Equals(assetRole, ReconstructionFileRoles.ModelFbx, StringComparison.Ordinal))
                {
                    if (!ReconstructionAssetConfinement.ValidateBinaryFbxFile(
                            stagedPrimary, declaredCompanionNames, out var fbxErr))
                    {
                        failure = Failure("invalid_package", fbxErr!, "package_id");
                        return null;
                    }
                }

                return stagedPrimary;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failure = Failure(
                    "import_failed",
                    $"Reconstruction {assetRole} import bundle could not be staged.",
                    null,
                    retryable: true);
                return null;
            }
        }

        private static bool ReserveImportFileName(
            HashSet<string> names,
            string? fileName,
            out ReconstructionFailure? failure)
        {
            failure = null;
            var safeName = SafeProviderFileName(fileName);
            if (string.IsNullOrWhiteSpace(safeName))
            {
                failure = Failure(
                    "invalid_package",
                    "Reconstruction OBJ import bundle contains an invalid filename.",
                    "package_id");
                return false;
            }

            if (names.Add(safeName!))
                return true;

            failure = Failure(
                "filename_collision",
                $"Reconstruction OBJ import bundle contains duplicate provider filename '{safeName}'.",
                "package_id");
            return false;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private Dictionary<string, string> ProviderFileNamesByRole(Guid packageId, Artifact package)
            => ReconstructionProviderFileNames.ResolveForPackage(_store, package);

        private static string FileNameForRole(
            IReadOnlyDictionary<string, string> providerFileNames,
            string role,
            string path)
            => providerFileNames.TryGetValue(role, out var fileName) && !string.IsNullOrWhiteSpace(fileName)
                ? fileName
                : Path.GetFileName(path);

        private static string? SafeProviderFileName(string? fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return null;
            var safe = Path.GetFileName(fileName);
            return string.IsNullOrWhiteSpace(safe) || safe == "." || safe == ".."
                ? null
                : safe;
        }

        private Dictionary<string, object?>? PackageSummary(Guid packageId)
        {
            var package = _store.Get(packageId);
            if (package is null)
                return null;

            var preferred = (string?)null;
            var resolvedImportRole = (string?)null;
            var manifest = ReadImportManifest(packageId, out _);
            if (manifest is not null)
            {
                preferred = ReadString(manifest, "preferred_asset");
                // Same resolver the native import path uses (via prepare_import); passive — returns null on
                // an unresolvable package and never throws. Its failure detail is intentionally discarded
                // (out _): null is the whole signal the UI needs, and no failure leaks into job_result.
                resolvedImportRole = ResolveAssetRole(package, manifest, requestedRole: null, out _);
            }

            var providerFileNames = ReconstructionProviderFileNames.ResolveForPackage(_store, package);
            var assetRoles = package.Files
                .Select(f => f.Role)
                .Where(IsAssetRole)
                .ToArray();
            var assetSizes = ResolveAssetSizes(package, assetRoles);

            var parentPackageIdStr = ReadString(package.Metadata, "parent_package_id");
            var rootPackageIdStr = ReadString(package.Metadata, "root_package_id");
            Guid? parsedParentId = Guid.TryParse(parentPackageIdStr, out var tmpParentId) ? tmpParentId : null;

            return new Dictionary<string, object?>
            {
                ["artifact_id"] = package.Id.ToString("D"),
                ["kind"] = package.Kind,
                ["asset_roles"] = assetRoles,
                ["preferred_asset_role"] = preferred,
                ["resolved_import_role"] = resolvedImportRole,
                ["provider_file_names"] = providerFileNames,
                ["asset_sizes"] = assetSizes,
                ["provider"] = ReadString(package.Metadata, "provider"),
                ["parent_package_id"] = parentPackageIdStr,
                ["root_package_id"] = rootPackageIdStr,
                ["thumbnail_artifact_id"] = ResolveThumbnailArtifactId(_store, package.Id, parsedParentId, rootPackageIdStr),
                ["operation"] = ReadString(package.Metadata, "operation"),
                ["topology"] = ReadString(package.Metadata, "topology"),
                ["mesh_stats"] = package.Metadata.TryGetValue("mesh_stats", out var ms) && ms is JsonObject msObj
                    ? msObj.DeepClone()
                    : null,
            };
        }

        private Dictionary<string, long> ResolveAssetSizes(Artifact package, IReadOnlyList<string> assetRoles)
        {
            var sizes = new Dictionary<string, long>(StringComparer.Ordinal);
            if (package.Metadata.TryGetValue("asset_sizes", out var sizeNode)
                && sizeNode is JsonObject sizeObj)
            {
                foreach (var kvp in sizeObj)
                {
                    if (kvp.Value is JsonValue jv && jv.TryGetValue<long>(out var bytes) && bytes >= 0)
                        sizes[kvp.Key] = bytes;
                }
            }

            foreach (var role in assetRoles)
            {
                if (sizes.ContainsKey(role)) continue;
                try
                {
                    var abs = _store.GetBlobAbsolutePath(package.Id, role);
                    if (File.Exists(abs))
                        sizes[role] = new FileInfo(abs).Length;
                }
                catch (Exception ex) when (ex is IOException or KeyNotFoundException or UnauthorizedAccessException)
                {
                }
            }

            return sizes;
        }

        private static Dictionary<string, object?> ModelToObj(ReconstructionModelEntry model)
            => new()
            {
                ["model_id"] = model.ModelId,
                ["display_name"] = model.DisplayName ?? model.ModelId,
                ["provider"] = model.Provider,
                ["provider_model_id"] = model.EffectiveProviderModelId,
                ["task"] = model.Task,
                ["operation_kind"] = model.EffectiveOperationKind,
                ["output_topology"] = model.OutputTopology,
                ["advisory_cost"] = model.AdvisoryCost,
                ["status"] = model.Status,
                ["enabled"] = model.Enabled,
                ["pipeline_roles"] = model.PipelineRoles,
                ["input_types"] = model.InputTypes,
                ["output_roles"] = model.OutputRoles,
                ["preferred_asset_role"] = model.PreferredAssetRole,
                ["fallback_order"] = model.FallbackOrder,
                ["supports_pbr"] = model.SupportsPbr,
                ["preprocessing"] = new Dictionary<string, object?>
                {
                    ["recommended"] = model.Preprocessing?.Recommended ?? false,
                    ["required"] = model.Preprocessing?.Required ?? false,
                },
                ["input"] = InputToObj(model.Input),
                ["prompt"] = PromptToObj(model.Prompt),
                ["options"] = model.Options is null ? null : model.Options.Select(OptionToObj).ToArray(),
                ["supports_single_image"] = !string.IsNullOrWhiteSpace(model.Input?.SourceField),
                ["supports_multi_view"] = (model.Input?.ViewSlots?.Length ?? 0) > 1,
                ["docs_url"] = model.DocsUrl,
            };

        private static Dictionary<string, object?> OptionToObj(ReconstructionOptionDescriptor option)
            => new()
            {
                ["key"] = option.Key,
                ["label"] = option.Label,
                ["kind"] = option.Kind,
                ["default"] = option.Default,
                ["allowed_values"] = option.AllowedValues,
                ["min"] = option.Min,
                ["max"] = option.Max,
                ["step"] = option.Step,
                ["ignored_when"] = option.IgnoredWhen is null
                    ? null
                    : new Dictionary<string, object?>
                    {
                        ["key"] = option.IgnoredWhen.Key,
                        ["equals"] = option.IgnoredWhen.EqualsValue,
                    },
            };

        private static Dictionary<string, object?>? InputToObj(ReconstructionInputMetadata? input)
        {
            if (input is null)
                return null;
            var obj = new Dictionary<string, object?>
            {
                ["mode"] = input.Mode,
                ["source_field"] = input.SourceField,
                ["min_views"] = input.MinViews,
            };
            if (input.ViewSlots is not null)
            {
                obj["view_slots"] = input.ViewSlots
                    .Select(slot => new Dictionary<string, object?>
                    {
                        ["role"] = slot.Role,
                        ["field"] = slot.Field,
                        ["required"] = slot.Required,
                    })
                    .ToArray();
            }
            if (input.Array is not null)
            {
                obj["array"] = new Dictionary<string, object?>
                {
                    ["field"] = input.Array.Field,
                    ["min"] = input.Array.Min,
                    ["max"] = input.Array.Max,
                };
            }
            return obj;
        }

        private static Dictionary<string, object?>? PromptToObj(ReconstructionPromptMetadata? prompt)
            => prompt is null
                ? null
                : new Dictionary<string, object?>
                {
                    ["supported"] = prompt.Supported,
                    ["required"] = prompt.Required,
                    ["kind"] = prompt.Kind,
                };

        private static Dictionary<string, object?> JobToObj(ReconstructionJobLedgerRecord job)
            => JobToObj(job, store: null);

        private static readonly (string Role, string Format)[] PrimaryFormatOrder =
        {
            (ReconstructionFileRoles.ModelGlb, "GLB"),
            (ReconstructionFileRoles.ModelFbx, "FBX"),
            (ReconstructionFileRoles.ModelObj, "OBJ"),
            (ReconstructionFileRoles.ModelStl, "STL"),
            (ReconstructionFileRoles.ModelUsdz, "USDZ"),
        };

        private static Artifact? TryGetPackageSafe(ArtifactStore? store, Guid id)
        {
            if (store is null || id == Guid.Empty)
                return null;
            try
            {
                return store.Get(id);
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException)
            {
                return null;
            }
        }

        private static string? ResolveThumbnailArtifactId(
            ArtifactStore? store,
            Guid? packageId,
            Guid? parentPackageId,
            string? rootPackageId)
        {
            if (store is null)
                return null;

            var candidates = new List<Guid>(3);
            if (packageId is { } p && p != Guid.Empty)
                candidates.Add(p);
            if (parentPackageId is { } parent && parent != Guid.Empty && !candidates.Contains(parent))
                candidates.Add(parent);
            if (!string.IsNullOrWhiteSpace(rootPackageId)
                && Guid.TryParse(rootPackageId, out var rootId)
                && rootId != Guid.Empty
                && !candidates.Contains(rootId))
            {
                candidates.Add(rootId);
            }

            foreach (var candidateId in candidates)
            {
                var pkg = TryGetPackageSafe(store, candidateId);
                if (pkg is null) continue;
                if (pkg.Files.Any(f => string.Equals(f.Role, ReconstructionFileRoles.Thumbnail, StringComparison.Ordinal)))
                    return pkg.Id.ToString("D");
            }
            return null;
        }

        private static (string? ResultKind, string? PrimaryFormat, string? Topology, long? PrimaryAssetBytes, string? ThumbnailArtifactId)
            TryReadPackageJobMeta(ArtifactStore? store, ReconstructionJobLedgerRecord job, string? rootPackageId)
        {
            var resPkg = job.ResultArtifactId is { } resId
                ? TryGetPackageSafe(store, resId)
                : null;
            string? resultKind = resPkg?.Kind;
            string? primaryRole = null;
            string? primaryFormat = null;
            string? topology = null;
            long? primaryAssetBytes = null;

            if (resPkg is not null)
            {
                foreach (var (role, fmt) in PrimaryFormatOrder)
                {
                    if (resPkg.Files.Any(f => string.Equals(f.Role, role, StringComparison.Ordinal)))
                    {
                        primaryRole = role;
                        primaryFormat = fmt;
                        break;
                    }
                }
                topology = ReadString(resPkg.Metadata, "topology");
                if (primaryRole is not null)
                {
                    if (resPkg.Metadata.TryGetValue("asset_sizes", out var sizeNode)
                        && sizeNode is JsonObject sizeObj
                        && sizeObj.TryGetPropertyValue(primaryRole, out var sizeVal)
                        && sizeVal is JsonValue jv
                        && jv.TryGetValue<long>(out var bytes)
                        && bytes >= 0)
                    {
                        primaryAssetBytes = bytes;
                    }
                    else if (store is not null)
                    {
                        try
                        {
                            var abs = store.GetBlobAbsolutePath(resPkg.Id, primaryRole);
                            if (File.Exists(abs))
                                primaryAssetBytes = new FileInfo(abs).Length;
                        }
                        catch (Exception ex) when (ex is IOException or KeyNotFoundException or UnauthorizedAccessException)
                        {
                        }
                    }
                }
            }

            var thumbId = ResolveThumbnailArtifactId(store, job.ResultArtifactId, job.ParentPackageId, rootPackageId);
            return (resultKind, primaryFormat, topology, primaryAssetBytes, thumbId);
        }

        private static Dictionary<string, object?> JobToObj(
            ReconstructionJobLedgerRecord job,
            ArtifactStore? store)
        {
            var rootPackageId = ResolveJobRootPackageId(job, store);
            var (resultKind, primaryFormat, topology, primaryAssetBytes, thumbId) =
                TryReadPackageJobMeta(store, job, rootPackageId);

            return new()
            {
                ["job_id"] = job.JobId.ToString("D"),
                ["state"] = StateToString(job.State),
                ["stage"] = StageToString(job.Stage),
                ["provider"] = job.Provider,
                ["model_id"] = job.ModelId,
                ["provider_job_id"] = job.ProviderJobId,
                ["source_artifact_id"] = job.SourceArtifactId == Guid.Empty
                    ? null
                    : job.SourceArtifactId.ToString("D"),
                ["source_role"] = job.SourceRole,
                ["parent_package_id"] = job.ParentPackageId?.ToString("D"),
                ["root_package_id"] = rootPackageId,
                ["operation"] = job.Operation,
                ["result_kind"] = resultKind,
                ["primary_format"] = primaryFormat,
                ["topology"] = topology,
                ["primary_asset_bytes"] = primaryAssetBytes,
                ["thumbnail_artifact_id"] = thumbId,
                ["created_at"] = job.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
                ["updated_at"] = job.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                ["result_artifact_id"] = job.ResultArtifactId?.ToString("D"),
                ["result_available"] = job.ResultAvailable,
                ["error"] = job.Error is null ? null : FailureToObj(job.Error),
            };
        }

        private static string? ResolveJobRootPackageId(ReconstructionJobLedgerRecord job, ArtifactStore? store)
        {
            if (store is not null && job.ResultArtifactId is { } resId && resId != Guid.Empty)
            {
                try
                {
                    var resPkg = store.Get(resId);
                    if (resPkg is not null)
                        return ReadString(resPkg.Metadata, "root_package_id") ?? resId.ToString("D");
                }
                catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException)
                {
                    return job.ParentPackageId?.ToString("D") ?? resId.ToString("D");
                }
            }
            if (store is not null && job.ParentPackageId is { } parentId && parentId != Guid.Empty)
            {
                try
                {
                    var parentPkg = store.Get(parentId);
                    if (parentPkg is not null)
                        return ReadString(parentPkg.Metadata, "root_package_id") ?? parentId.ToString("D");
                }
                catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException)
                {
                    return parentId.ToString("D");
                }
                return parentId.ToString("D");
            }
            return job.ParentPackageId?.ToString("D") ?? job.ResultArtifactId?.ToString("D");
        }

        private static Dictionary<string, object?> WarningToObj(ReconstructionWarning warning)
            => new()
            {
                ["code"] = warning.Code,
                ["message"] = warning.Message,
                ["details"] = warning.Details,
            };

        private static Dictionary<string, object?> FailureToObj(ReconstructionFailure failure)
            => new()
            {
                ["code"] = failure.Code,
                ["message"] = failure.Message,
                ["retryable"] = failure.Retryable,
                ["field"] = failure.Field,
                ["details"] = failure.Details,
            };

        private static ApiResponse Ok(object? data)
            => new() { Success = true, Data = data, HttpStatus = 200 };

        private static ApiResponse Fail(ReconstructionFailure failure, int status)
            => new() { Success = false, Data = FailureToObj(failure), HttpStatus = status };

        internal static int StatusFor(ReconstructionFailure failure)
            => failure.Code switch
            {
                "not_found" => 404,
                "import_id_conflict" => 409,
                "invalid_json" or "invalid_request" or "filename_collision" or "invalid_package"
                    or "postprocess_source_ineligible"
                    or "invalid_source_role"
                    or "invalid_source_artifact" or "invalid_source_file"
                    or "invalid_source_dimensions"
                    or "invalid_view_set" or "invalid_provenance" => 400,
                // Required configuration absent — the request cannot be fulfilled. Not retryable and
                // not a provider outage (provider_unavailable -> 503 covers that); the body carries the
                // remediation text.
                "missing_credential" => 400,
                "quota_exceeded" => 429,
                "provider_unavailable" or "native_unavailable" or "import_indeterminate" => 503,
                "content_policy" => 422,
                _ => 500,
            };

        private static ReconstructionFailure Failure(
            string code,
            string message,
            string? field,
            bool retryable = false)
            => new(code, message, retryable, field, new Dictionary<string, object?>());

        private static Dictionary<string, JsonElement> ParseObjectBody(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
                throw new ArgumentException("Request body is required.");

            Dictionary<string, JsonElement>? args;
            try
            {
                args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body!);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException(ex.Message, ex);
            }

            return args ?? throw new ArgumentException("Request body must be a JSON object.");
        }

        private static string? GetStringArg(
            Dictionary<string, JsonElement> args,
            string name)
            => args.TryGetValue(name, out var el) && el.ValueKind == JsonValueKind.String
                ? el.GetString()
                : null;

        private static bool? GetBoolArg(Dictionary<string, JsonElement> args, string name)
            => args.TryGetValue(name, out var el) && el.ValueKind == JsonValueKind.True
                ? true
                : args.TryGetValue(name, out el) && el.ValueKind == JsonValueKind.False
                    ? false
                    : null;

        private static int? TryGetOptionalPositiveInt(
            Dictionary<string, JsonElement> args,
            string name,
            out ReconstructionFailure? failure)
        {
            failure = null;
            if (!args.TryGetValue(name, out var el))
                return null;

            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var value) && value > 0)
                return value;

            failure = Failure("invalid_request", $"{name} must be a positive integer.", name);
            return null;
        }

        private static double? TryGetOptionalPositiveDouble(
            Dictionary<string, JsonElement> args,
            string name,
            out ReconstructionFailure? failure)
        {
            failure = null;
            if (!args.TryGetValue(name, out var el) || el.ValueKind == JsonValueKind.Null)
                return null;

            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out var value)
                && !double.IsNaN(value) && !double.IsInfinity(value) && value > 0)
                return value;

            failure = Failure("invalid_request", $"{name} must be a positive finite number.", name);
            return null;
        }

        private static bool TryGetOptionalJsonNode(
            Dictionary<string, JsonElement> args,
            string name,
            out JsonNode? node)
        {
            node = null;
            if (!args.TryGetValue(name, out var el) || el.ValueKind == JsonValueKind.Null)
                return false;
            node = JsonNode.Parse(el.GetRawText());
            return true;
        }

        private static bool TryParseJobId(
            Dictionary<string, JsonElement> args,
            out Guid jobId,
            out ReconstructionFailure? failure)
            => TryParseGuid(args, "job_id", out jobId, out failure);

        private static Guid ImportIdForPrepare(Dictionary<string, JsonElement> args)
        {
            var raw = GetStringArg(args, "import_id");
            return Guid.TryParse(raw, out var importId) && importId != Guid.Empty
                ? importId
                : Guid.NewGuid();
        }

        private static bool TryParseGuid(
            Dictionary<string, JsonElement> args,
            string field,
            out Guid value,
            out ReconstructionFailure? failure)
        {
            value = Guid.Empty;
            var raw = GetStringArg(args, field);
            if (string.IsNullOrWhiteSpace(raw))
            {
                failure = Failure("invalid_request", $"{field} is required.", field);
                return false;
            }

            if (!Guid.TryParse(raw, out value) || value == Guid.Empty)
            {
                failure = Failure("invalid_request", $"{field} must be a non-empty GUID.", field);
                return false;
            }

            failure = null;
            return true;
        }

        private static JsonArray ReadStringArray(Dictionary<string, JsonElement> args, string name)
        {
            var array = new JsonArray();
            if (!args.TryGetValue(name, out var el) || el.ValueKind != JsonValueKind.Array)
                return array;

            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                    array.Add(item.GetString());
            }

            return array;
        }

        private static bool HasRole(Artifact artifact, string role)
            => artifact.Files.Any(f => string.Equals(f.Role, role, StringComparison.Ordinal));

        private static bool IsAssetRole(string role)
            => role.StartsWith("model_", StringComparison.Ordinal)
                || string.Equals(role, ReconstructionFileRoles.MaterialMtl, StringComparison.Ordinal)
                || role.StartsWith("texture", StringComparison.Ordinal)
                || string.Equals(role, ReconstructionFileRoles.Thumbnail, StringComparison.Ordinal);

        private static string? ReadString(JsonObject obj, string name)
            => obj.TryGetPropertyValue(name, out var node)
                && node is JsonValue value
                && value.TryGetValue<string>(out var text)
                    ? text
                    : null;

        private static string? ReadString(
            IReadOnlyDictionary<string, JsonNode?> values,
            string name)
            => values.TryGetValue(name, out var node)
                && node is JsonValue value
                && value.TryGetValue<string>(out var text)
                    ? text
                    : null;

        private static string StateToString(ReconstructionJobState state)
            => state switch
            {
                ReconstructionJobState.CancellationRequested => "cancellation_requested",
                _ => state.ToString().ToLowerInvariant(),
            };

        private static string StageToString(ReconstructionJobStage stage)
            => stage.ToString().ToLowerInvariant();
    }
}
