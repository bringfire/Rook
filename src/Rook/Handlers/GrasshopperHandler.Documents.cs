using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Rook.InternalBridge;

namespace Rook.Handlers
{
    public partial class GrasshopperHandler
    {
        #region Documents & Lifecycle

        /// <summary>
        /// GET /gh/status - Check if Grasshopper is available and get canvas info
        /// </summary>
        public ApiResponse GetStatus()
        {
            var status = _bridgeCore.GetStatus();
            if (status.Success && status.Data != null)
            {
                status.Data.RirRepairAttempted = false;
                status.Data.RirRepairHeld = false;
                status.Data.RirRepairReason = null;
                status.Data.RirRepairSource = null;
            }

            return ToApiResponse(status);
        }

        /// <summary>
        /// GET /gh/document - Get information about the active GH document
        /// </summary>
        public ApiResponse GetDocumentInfo()
        {
            var statusResult = _bridgeCore.GetStatus();
            var status = statusResult.Data;
            if (!statusResult.Success || status?.HasActiveDocument != true || status.HasActiveCanvas != true || status.CanvasVisible == false)
                return GrasshopperNotReadyResponse("gh_document", status, statusResult.Error);

            return ToApiResponse(_bridgeCore.GetDocumentInfo());
        }

        /// <summary>
        /// GET /gh/query - Query the current Grasshopper document state
        /// </summary>
        internal ApiResponse QueryDocument()
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_query");
            if (notReady != null)
                return notReady;

            return ToApiResponse(_bridgeCore.QueryDocument());
        }

        /// <summary>
        /// POST /gh/clear - Clear all objects from the canvas
        /// </summary>
        public ApiResponse ClearCanvas()
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_clear");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_clear", null, gh.Error);

            try
            {
                var objectsProp = gh.Document!.GetType().GetProperty("Objects");
                var objects = objectsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;

                var allObjects = objects?.Cast<object>().ToList() ?? new List<object>();
                var count = allObjects.Count;

                // RemoveObject expects IGH_Attributes, not the document object
                // Find overload: RemoveObject(IGH_Attributes, bool)
                var removeMethod = gh.Document.GetType().GetMethods()
                    .Where(m => m.Name == "RemoveObject")
                    .FirstOrDefault(m =>
                    {
                        var parms = m.GetParameters();
                        return parms.Length == 2 && parms[1].ParameterType == typeof(bool);
                    });

                foreach (var obj in allObjects)
                {
                    // Get the Attributes property from the document object
                    var attrProp = obj.GetType().GetProperty("Attributes");
                    var attributes = attrProp?.GetValue(obj);
                    if (attributes != null)
                    {
                        removeMethod?.Invoke(gh.Document, new object[] { attributes, false });
                    }
                }

                RefreshCanvas(gh.Canvas!);

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        Cleared = true,
                        ObjectsRemoved = count
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"ClearCanvas failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/undo - Undo the last operation on the GH canvas.
        /// Calls GH_Document.Undo() which reverses the most recent undo event.
        /// Each gh_edit batch and individual GH operation records undo events.
        /// </summary>
        public ApiResponse UndoCanvas()
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_undo");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_undo", null, gh.Error);

            try
            {
                var undoMethod = gh.Document!.GetType().GetMethod("Undo",
                    BindingFlags.Public | BindingFlags.Instance,
                    null, Type.EmptyTypes, null);

                if (undoMethod == null)
                    return new ApiResponse { Success = false, Data = "GH_Document.Undo() method not found" };

                var result = undoMethod.Invoke(gh.Document, null);
                var success = result is bool b && b;

                RefreshCanvas(gh.Canvas!);

                // TakeSnapshot rebuilds ShortIdRegistry (incrementing epoch),
                // so the caller gets correct IDs for the post-undo canvas state.
                var snapshot = success ? TakeSnapshot(null) : null;

                return new ApiResponse
                {
                    Success = success,
                    Data = success
                        ? new { message = "Undo successful", epoch = _idRegistry.Epoch, snapshot = snapshot?.Data }
                        : (object)"Nothing to undo"
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"Undo failed: {ex.Message}"
                };
            }
        }

        /// <summary>
        /// POST /gh/document/open - Open a GH or GHX file
        /// Body: { path: string }
        /// </summary>
        internal static GhOpenDocumentPreflightResult PreflightOpenDocument(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
            {
                return new GhOpenDocumentPreflightResult
                {
                    Success = false,
                    ErrorCode = "gh_open_request_body_required",
                };
            }

            try
            {
                var json = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                if (json == null || !json.TryGetValue("path", out var pathElement))
                {
                    return new GhOpenDocumentPreflightResult
                    {
                        Success = false,
                        ErrorCode = "gh_open_path_missing",
                    };
                }

                if (pathElement.ValueKind != JsonValueKind.String)
                {
                    return new GhOpenDocumentPreflightResult
                    {
                        Success = false,
                        ErrorCode = "gh_open_path_invalid",
                    };
                }

                var path = pathElement.GetString();
                if (string.IsNullOrWhiteSpace(path))
                {
                    return new GhOpenDocumentPreflightResult
                    {
                        Success = false,
                        ErrorCode = "gh_open_path_empty",
                    };
                }

                if (!File.Exists(path))
                {
                    return new GhOpenDocumentPreflightResult
                    {
                        Success = false,
                        ErrorCode = "gh_open_file_not_found",
                    };
                }

                return new GhOpenDocumentPreflightResult
                {
                    Success = true,
                    Path = path,
                };
            }
            catch
            {
                return new GhOpenDocumentPreflightResult
                {
                    Success = false,
                    ErrorCode = "gh_open_request_invalid",
                };
            }
        }

        public ApiResponse OpenDocument(string? body)
        {
            var preflight = PreflightOpenDocument(body);
            if (!preflight.Success)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = preflight.ErrorCode,
                };
            }

            var gh = GetGrasshopper(requireDocument: false);
            if (!gh.Success)
                return new ApiResponse { Success = false, Data = gh.Error };

            var lifecycle = new GhDocumentLifecycle();
            var lifecycleResult = lifecycle.Open(preflight.Path!);
            if (!lifecycleResult.Committed)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = new
                    {
                        error = GhDocumentLifecycleWire.Code(lifecycleResult.Code),
                        document_registered = lifecycleResult.DocumentRegistered,
                        document_active = lifecycleResult.DocumentActive,
                        rollback_attempted = lifecycleResult.RollbackAttempted,
                        rollback_incomplete = lifecycleResult.RollbackIncomplete,
                    },
                };
            }

            var newDocument = lifecycleResult.Document!;
            var capturedCanvas = lifecycleResult.CapturedCanvas!;
            try
            {
                EnsureReadinessSession(newDocument, capturedCanvas);
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.ReadinessAttachmentFailed);
            }

            try
            {
                _idRegistry.Clear();
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.IdRegistryResetFailed);
            }

            try
            {
                RefreshCanvas(capturedCanvas, scheduleSolution: false);
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.CanvasRefreshFailed);
            }

            int? ObjectCount = null;
            try
            {
                var objectsProp = newDocument.GetType().GetProperty("Objects");
                if (objectsProp == null)
                {
                    lifecycleResult.AddWarning(GhDocumentLifecycleWarning.ObjectCountFailed);
                }
                else if (objectsProp.GetValue(newDocument) is System.Collections.IEnumerable objects)
                {
                    ObjectCount = objects.Cast<object>().Count();
                }
                else
                {
                    lifecycleResult.AddWarning(GhDocumentLifecycleWarning.ObjectCountFailed);
                }
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.ObjectCountFailed);
            }

            string[] lifecycleWarnings;
            try
            {
                lifecycleWarnings = lifecycleResult.Warnings
                    .Select(GhDocumentLifecycleWire.Warning)
                    .ToArray();
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.TelemetryProjectionFailed);
                lifecycleWarnings = new[] { "telemetry_projection_failed" };
            }

            return new ApiResponse
            {
                Success = true,
                Data = new
                {
                    Opened = true,
                    Path = preflight.Path,
                    FileName = System.IO.Path.GetFileName(preflight.Path),
                    ObjectCount,
                    DocumentRegistered = lifecycleResult.DocumentRegistered,
                    DocumentActive = lifecycleResult.DocumentActive,
                    RegistrationIndex = lifecycleResult.RegistrationIndex,
                    existingDocumentReused = lifecycleResult.PathAlreadyRegistered,
                    Warnings = lifecycleWarnings,
                },
            };
        }

        /// <summary>
        /// POST /gh/document/new - Create a new empty GH document
        /// </summary>
        public ApiResponse NewDocument()
        {
            var gh = GetGrasshopper(requireDocument: false);
            if (!gh.Success)
                return new ApiResponse { Success = false, Data = gh.Error };

            var lifecycle = new GhDocumentLifecycle();
            var lifecycleResult = lifecycle.CreateNew();
            if (!lifecycleResult.Committed)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = new
                    {
                        error = GhDocumentLifecycleWire.Code(lifecycleResult.Code),
                        document_registered = lifecycleResult.DocumentRegistered,
                        document_active = lifecycleResult.DocumentActive,
                        rollback_attempted = lifecycleResult.RollbackAttempted,
                        rollback_incomplete = lifecycleResult.RollbackIncomplete,
                    },
                };
            }

            var newDocument = lifecycleResult.Document!;
            var capturedCanvas = lifecycleResult.CapturedCanvas!;
            try
            {
                EnsureReadinessSession(newDocument, capturedCanvas);
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.ReadinessAttachmentFailed);
            }

            try
            {
                _idRegistry.Clear();
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.IdRegistryResetFailed);
            }

            try
            {
                RefreshCanvas(capturedCanvas, scheduleSolution: false);
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.CanvasRefreshFailed);
            }

            int? ObjectCount = null;
            try
            {
                var objectsProp = newDocument.GetType().GetProperty("Objects");
                if (objectsProp == null)
                {
                    lifecycleResult.AddWarning(GhDocumentLifecycleWarning.ObjectCountFailed);
                }
                else if (objectsProp.GetValue(newDocument) is System.Collections.IEnumerable objects)
                {
                    ObjectCount = objects.Cast<object>().Count();
                }
                else
                {
                    lifecycleResult.AddWarning(GhDocumentLifecycleWarning.ObjectCountFailed);
                }
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.ObjectCountFailed);
            }

            string[] lifecycleWarnings;
            try
            {
                lifecycleWarnings = lifecycleResult.Warnings
                    .Select(GhDocumentLifecycleWire.Warning)
                    .ToArray();
            }
            catch
            {
                lifecycleResult.AddWarning(GhDocumentLifecycleWarning.TelemetryProjectionFailed);
                lifecycleWarnings = new[] { "telemetry_projection_failed" };
            }

            return new ApiResponse
            {
                Success = true,
                Data = new
                {
                    Created = true,
                    Message = "New empty document created",
                    ObjectCount,
                    DocumentRegistered = lifecycleResult.DocumentRegistered,
                    DocumentActive = lifecycleResult.DocumentActive,
                    RegistrationIndex = lifecycleResult.RegistrationIndex,
                    Warnings = lifecycleWarnings,
                },
            };
        }

        #endregion

        #region Solution Control

        /// <summary>
        /// POST /gh/solve - Force recalculation of the solution
        /// Body: { delay?: number }
        /// </summary>
        internal ApiResponse TriggerSolve(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_solve");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_solve", null, gh.Error);

            int delay = 50;
            if (!string.IsNullOrEmpty(body))
            {
                try
                {
                    var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                    if (args?.TryGetValue("delay", out var d) == true)
                        delay = d.GetInt32();
                }
                catch { }
            }

            try
            {
                // Expire the document
                var expireMethod = gh.Document!.GetType().GetMethod("ExpireSolution");
                expireMethod?.Invoke(gh.Document, null);

                // Schedule solution
                var scheduleMethod = gh.Document.GetType().GetMethod("ScheduleSolution", new[] { typeof(int) });
                scheduleMethod?.Invoke(gh.Document, new object[] { delay });

                return new ApiResponse
                {
                    Success = true,
                    Data = new { Scheduled = true, Delay = delay }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = $"TriggerSolve failed: {ex.Message}"
                };
            }
        }

        #endregion
    }
}
