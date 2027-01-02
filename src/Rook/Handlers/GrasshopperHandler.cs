using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Rook.InternalBridge;

namespace Rook.Handlers
{
    internal readonly struct GhOpenDocumentPreflightResult
    {
        public bool Success { get; init; }
        public string? Path { get; init; }
        public string? ErrorCode { get; init; }
    }

    /// <summary>
    /// Handler for direct Grasshopper canvas manipulation via reflection.
    /// Provides MCP tools for creating and managing GH components without external dependencies.
    /// </summary>
    public partial class GrasshopperHandler
    {
        private readonly IGrasshopperCore _bridgeCore;
        private readonly Func<bool> _runningAsRhinoInside;
        private readonly Func<(uint Serial, string Units)?> _activeRhinoDocument;
        private readonly Func<object?> _namedRhinoDocument;
        private readonly Func<EditObjectKind, Assembly, object?> _editObjectFactory;
        private Assembly? _ghAssembly;
        private readonly object _lock = new();
        private readonly ShortIdRegistry _idRegistry = new();
        private static readonly Regex GhEditTempIdRegex = new(
            @"\AT[A-Za-z0-9_]{1,63}\z",
            RegexOptions.CultureInvariant);
        private static readonly Regex GhEditComponentIdRegex = new(
            @"\AC[1-9][0-9]*\z",
            RegexOptions.CultureInvariant);

        public GrasshopperHandler()
            : this(null, () => Rhino.Runtime.HostUtils.RunningAsRhinoInside, null, null, null)
        {
        }

        internal GrasshopperHandler(
            IGrasshopperCore? bridgeCore = null,
            Func<bool>? runningAsRhinoInside = null,
            GhSolveReceiptRegistry? solveReceiptRegistry = null,
            GhSolutionLifecycleAdapter? solutionLifecycleAdapter = null,
            GhCanvasDocumentLifecycleAdapter? canvasDocumentLifecycleAdapter = null,
            Func<(uint Serial, string Units)?>? activeRhinoDocument = null,
            Func<object?>? namedRhinoDocument = null,
            Func<EditObjectKind, Assembly, object?>? editObjectFactory = null)
        {
            _bridgeCore = bridgeCore ?? new GrasshopperCore();
            _runningAsRhinoInside = runningAsRhinoInside ?? (() => Rhino.Runtime.HostUtils.RunningAsRhinoInside);
            _solveReceiptRegistry = solveReceiptRegistry ?? new GhSolveReceiptRegistry();
            _solutionLifecycleAdapter = solutionLifecycleAdapter ?? new GhSolutionLifecycleAdapter();
            _canvasDocumentLifecycleAdapter = canvasDocumentLifecycleAdapter ?? new GhCanvasDocumentLifecycleAdapter();
            _activeRhinoDocument = activeRhinoDocument ?? ReadActiveRhinoDocument;
            _namedRhinoDocument = namedRhinoDocument ?? DocumentContext.GetDocument;
            _editObjectFactory = editObjectFactory ?? MakeEditObject;
        }

        #region Core API

        private static ApiResponse ToApiResponse<T>(BridgeResult<T> result)
        {
            return new ApiResponse
            {
                Success = result.Success,
                Data = result.Success ? result.Data : result.Error
            };
        }

        private ApiResponse? EnsureGrasshopperReadyForEdit(string operation)
        {
            var statusResult = _bridgeCore.GetStatus();
            var status = statusResult.Data;
            if (statusResult.Success && status?.ReadyForEdit == true)
                return null;

            return GrasshopperNotReadyResponse(operation, status, statusResult.Error);
        }

        private static ApiResponse GrasshopperNotReadyResponse(
            string operation,
            GrasshopperStatusDto? status,
            string? fallbackReason = null)
        {
            var reason = BuildGrasshopperNotReadyReason(status, fallbackReason);
            return new ApiResponse
            {
                Success = false,
                Data = new
                {
                    error = "grasshopper_not_ready",
                    errors = new[] { reason },
                    message = reason,
                    operation,
                    ready_for_edit = false,
                    verification_note = "Call gh_status to inspect readiness. Use an explicit lifecycle tool only if Grasshopper is the intended substrate.",
                    verified = false,
                    status,
                }
            };
        }

        private static string BuildGrasshopperNotReadyReason(
            GrasshopperStatusDto? status,
            string? fallbackReason = null)
        {
            if (status == null)
                return fallbackReason ?? "Grasshopper readiness could not be inspected.";
            if (!status.Available)
                return "Grasshopper is not available. Open Grasshopper before using GH canvas tools.";
            if (!status.HasActiveCanvas)
                return "No active Grasshopper canvas. Open the Grasshopper editor before using GH canvas tools.";
            if (!status.HasActiveDocument)
                return "No active Grasshopper document. Open or create a Grasshopper document before using GH canvas tools.";
            if (status.CanvasVisible == false)
                return "Grasshopper canvas is not visible. Show the Grasshopper editor before using GH canvas tools.";
            return fallbackReason ?? "Grasshopper is not ready for GH canvas tools.";
        }

        /// <summary>
        /// Resolve any object identifier (short ID like "C1" or raw GUID string)
        /// to a System.Guid. Returns null if the identifier cannot be resolved.
        /// Short IDs are only valid after a gh_snapshot has populated the registry.
        /// </summary>
        private Guid? ResolveObjectId(string id)
        {
            // Try short-ID registry first (works for C1, G2, etc. AND full GUID strings
            // that happen to be registered — unconditional, no pattern gate)
            var resolved = _idRegistry.Resolve(id);
            if (resolved.HasValue)
                return resolved.Value;

            // Fall back to raw GUID parse
            if (Guid.TryParse(id, out var parsed))
                return parsed;

            return null;
        }

        /// <summary>
        /// Find a document object by any identifier (short ID or GUID string).
        /// Replaces FindObjectByGuid — all callers should use this.
        /// </summary>
        private object? FindObjectById(object document, string id)
        {
            var targetGuid = ResolveObjectId(id);
            if (!targetGuid.HasValue)
                return null;

            var guidString = targetGuid.Value.ToString();
            var objectsProp = document.GetType().GetProperty("Objects");
            var objects = objectsProp?.GetValue(document) as System.Collections.IEnumerable;

            if (objects != null)
            {
                foreach (var obj in objects)
                {
                    var guidProp = obj.GetType().GetProperty("InstanceGuid");
                    var objGuid = guidProp?.GetValue(obj)?.ToString();
                    if (objGuid == guidString)
                        return obj;
                }
            }

            return null;
        }

        /// <summary>
        /// Record an undo event via GH_Document.UndoUtil for a batch of objects.
        /// Uses RecordAddObjectEvent for creates and RecordRemoveObjectEvent for deletes.
        /// Best-effort: callers should catch exceptions.
        /// </summary>
        private void RecordUndoEvent(object undoUtil, string name, List<object> objects, bool isAdd)
        {
            if (objects.Count == 0) return;

            // UndoUtil.RecordAddObjectEvent(string, IEnumerable<IGH_DocumentObject>)
            // UndoUtil.RecordRemoveObjectEvent(string, IEnumerable<IGH_DocumentObject>)
            var methodName = isAdd ? "RecordAddObjectEvent" : "RecordRemoveObjectEvent";

            // Find the method that takes (string, IEnumerable<IGH_DocumentObject>)
            var methods = undoUtil.GetType().GetMethods()
                .Where(m => m.Name == methodName && m.GetParameters().Length == 2)
                .ToList();

            var method = methods.FirstOrDefault(m =>
            {
                var p = m.GetParameters();
                return p[0].ParameterType == typeof(string) &&
                       p[1].ParameterType.IsGenericType;
            }) ?? methods.FirstOrDefault();

            if (method == null) return;

            // Build a List<IGH_DocumentObject> from our objects via reflection.
            // The parameter type is IEnumerable<IGH_DocumentObject>.
            var paramType = method.GetParameters()[1].ParameterType;

            // Get the IGH_DocumentObject element type from the generic parameter
            Type? elementType = null;
            if (paramType.IsGenericType)
            {
                elementType = paramType.GetGenericArguments().FirstOrDefault();
            }

            if (elementType != null)
            {
                // Create List<IGH_DocumentObject>
                var listType = typeof(List<>).MakeGenericType(elementType);
                var list = Activator.CreateInstance(listType) as System.Collections.IList;
                if (list != null)
                {
                    foreach (var obj in objects)
                    {
                        if (elementType.IsAssignableFrom(obj.GetType()))
                            list.Add(obj);
                    }
                    if (list.Count > 0)
                        method.Invoke(undoUtil, new object[] { name, list });
                }
            }
        }

        /// <summary>
        /// Record a wire undo event via GH_Document.UndoUtil for a batch of params.
        /// Uses RecordWireEvent(string, IEnumerable&lt;IGH_Param&gt;) to snapshot
        /// current wire state. Must be called BEFORE wires are changed.
        /// Best-effort: callers should catch exceptions.
        /// </summary>
        private void RecordWireUndoEvent(object undoUtil, string name, List<object> parameters)
        {
            if (parameters.Count == 0) return;

            // UndoUtil.RecordWireEvent(string, IEnumerable<IGH_Param>)
            var methods = undoUtil.GetType().GetMethods()
                .Where(m => m.Name == "RecordWireEvent" && m.GetParameters().Length == 2)
                .ToList();

            var method = methods.FirstOrDefault(m =>
            {
                var p = m.GetParameters();
                return p[0].ParameterType == typeof(string) &&
                       p[1].ParameterType.IsGenericType;
            }) ?? methods.FirstOrDefault();

            if (method == null) return;

            var paramType = method.GetParameters()[1].ParameterType;
            Type? elementType = null;
            if (paramType.IsGenericType)
                elementType = paramType.GetGenericArguments().FirstOrDefault();

            if (elementType != null)
            {
                var listType = typeof(List<>).MakeGenericType(elementType);
                var list = Activator.CreateInstance(listType) as System.Collections.IList;
                if (list != null)
                {
                    foreach (var param in parameters)
                    {
                        if (elementType.IsAssignableFrom(param.GetType()))
                            list.Add(param);
                    }
                    if (list.Count > 0)
                        method.Invoke(undoUtil, new object[] { name, list });
                }
            }
        }

        /// <summary>
        /// Record a generic object-changed undo event via GH_Document.UndoUtil.
        /// Uses RecordGenericObjectEvent(string, IGH_DocumentObject) to snapshot
        /// the full object state. Must be called BEFORE the object is changed.
        /// Best-effort: callers should catch exceptions.
        /// </summary>
        private void RecordGenericObjectUndoEvent(object undoUtil, string name, object documentObject)
        {
            // UndoUtil.RecordGenericObjectEvent(string, IGH_DocumentObject)
            var methods = undoUtil.GetType().GetMethods()
                .Where(m => m.Name == "RecordGenericObjectEvent" && m.GetParameters().Length == 2)
                .ToList();

            var method = methods.FirstOrDefault(m =>
            {
                var p = m.GetParameters();
                return p[0].ParameterType == typeof(string);
            }) ?? methods.FirstOrDefault();

            method?.Invoke(undoUtil, new object[] { name, documentObject });
        }

        /// <summary>
        /// Record a layout undo event via GH_Document.UndoUtil.
        /// Uses RecordLayoutEvent(string, IGH_DocumentObject) to snapshot
        /// current bounds/layout. Must be called BEFORE bounds are changed.
        /// Best-effort: callers should catch exceptions.
        /// </summary>
        private void RecordLayoutUndoEvent(object undoUtil, string name, object documentObject)
        {
            // UndoUtil.RecordLayoutEvent(string, IGH_DocumentObject)
            // Must select the single-object overload, NOT the IEnumerable<IGH_DocumentObject> batch overload.
            var methods = undoUtil.GetType().GetMethods()
                .Where(m => m.Name == "RecordLayoutEvent" && m.GetParameters().Length == 2)
                .ToList();

            var method = methods.FirstOrDefault(m =>
            {
                var p = m.GetParameters();
                return p[0].ParameterType == typeof(string) && !p[1].ParameterType.IsGenericType;
            }) ?? methods.FirstOrDefault(m =>
            {
                var p = m.GetParameters();
                return p[0].ParameterType == typeof(string);
            });

            method?.Invoke(undoUtil, new object[] { name, documentObject });
        }

        /// <summary>
        /// Record a pivot undo event via GH_Document.UndoUtil for a batch of objects.
        /// Uses RecordPivotEvent(string, IEnumerable&lt;IGH_DocumentObject&gt;) to snapshot
        /// current pivot positions. Must be called BEFORE pivots are changed.
        /// Best-effort: callers should catch exceptions.
        /// </summary>
        private void RecordPivotUndoEvent(object undoUtil, string name, List<object> objects)
        {
            if (objects.Count == 0) return;

            // UndoUtil.RecordPivotEvent(string, IEnumerable<IGH_DocumentObject>)
            var methods = undoUtil.GetType().GetMethods()
                .Where(m => m.Name == "RecordPivotEvent" && m.GetParameters().Length == 2)
                .ToList();

            var method = methods.FirstOrDefault(m =>
            {
                var p = m.GetParameters();
                return p[0].ParameterType == typeof(string) &&
                       p[1].ParameterType.IsGenericType;
            }) ?? methods.FirstOrDefault();

            if (method == null) return;

            // Build a List<IGH_DocumentObject> from our objects via reflection.
            var paramType = method.GetParameters()[1].ParameterType;

            Type? elementType = null;
            if (paramType.IsGenericType)
            {
                elementType = paramType.GetGenericArguments().FirstOrDefault();
            }

            if (elementType != null)
            {
                var listType = typeof(List<>).MakeGenericType(elementType);
                var list = Activator.CreateInstance(listType) as System.Collections.IList;
                if (list != null)
                {
                    foreach (var obj in objects)
                    {
                        if (elementType.IsAssignableFrom(obj.GetType()))
                            list.Add(obj);
                    }
                    if (list.Count > 0)
                        method.Invoke(undoUtil, new object[] { name, list });
                }
            }
        }

        #endregion

        #region Helper Methods

        private class GrasshopperContext
        {
            public bool Success { get; }
            public string? Error { get; }
            public Assembly? Assembly { get; }
            public object? Canvas { get; }
            public object? Document { get; }

            public GrasshopperContext(bool success, string? error, Assembly? assembly, object? canvas, object? document)
            {
                Success = success;
                Error = error;
                Assembly = assembly;
                Canvas = canvas;
                Document = document;
            }
        }

        private GrasshopperContext GetGrasshopper(bool requireDocument = true)
        {
            var dispatch = GrasshopperDispatchContext.Current;
            if (dispatch is not null)
            {
                return new GrasshopperContext(
                    true,
                    null,
                    dispatch.Assembly,
                    dispatch.Canvas,
                    dispatch.Document);
            }

            lock (_lock)
            {
                _ghAssembly ??= AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "Grasshopper");
            }

            if (_ghAssembly == null)
                return new GrasshopperContext(false, "Grasshopper assembly not found. Is Grasshopper open?", null, null, null);

            var instancesType = _ghAssembly.GetType("Grasshopper.Instances");
            if (instancesType == null)
                return new GrasshopperContext(false, "Grasshopper.Instances type not found", _ghAssembly, null, null);

            var activeCanvasProp = instancesType.GetProperty("ActiveCanvas", BindingFlags.Public | BindingFlags.Static);
            var canvas = activeCanvasProp?.GetValue(null);
            if (canvas == null)
                return new GrasshopperContext(false, "No active Grasshopper canvas", _ghAssembly, null, null);

            var documentProp = canvas.GetType().GetProperty("Document");
            var document = documentProp?.GetValue(canvas);

            if (document == null && requireDocument)
                return new GrasshopperContext(false, "No active Grasshopper document", _ghAssembly, canvas, null);

            return new GrasshopperContext(true, null, _ghAssembly, canvas, document);
        }

        private (bool Success, string? Error, object? Server) GetGrasshopperComponentServerNoCanvas()
        {
            Assembly? ghAssembly;
            lock (_lock)
            {
                _ghAssembly ??= AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => a.GetName().Name == "Grasshopper");
                ghAssembly = _ghAssembly;
            }

            if (ghAssembly == null)
                return (false, "Grasshopper assembly not found. Is Grasshopper open?", null);

            var instancesType = ghAssembly.GetType("Grasshopper.Instances");
            if (instancesType == null)
                return (false, "Grasshopper.Instances type not found", null);

            var serverProp = instancesType.GetProperty("ComponentServer", BindingFlags.Public | BindingFlags.Static);
            var server = serverProp?.GetValue(null);
            if (server == null)
                return (false, "ComponentServer not available", null);

            return (true, null, server);
        }

        private string? AddObjectToDocument(object document, object component)
        {
            var methods = document.GetType().GetMethods()
                .Where(m => m.Name == "AddObject")
                .ToList();

            // Find (IGH_DocumentObject, bool, int) overload
            var addMethod = methods.FirstOrDefault(m =>
            {
                var parms = m.GetParameters();
                return parms.Length == 3 &&
                       parms[0].ParameterType.IsAssignableFrom(component.GetType()) &&
                       parms[1].ParameterType == typeof(bool) &&
                       parms[2].ParameterType == typeof(int);
            });

            // Fallback to (IGH_DocumentObject, bool)
            addMethod ??= methods.FirstOrDefault(m =>
            {
                var parms = m.GetParameters();
                return parms.Length == 2 &&
                       parms[0].ParameterType.IsAssignableFrom(component.GetType()) &&
                       parms[1].ParameterType == typeof(bool);
            });

            if (addMethod == null)
                throw new InvalidOperationException("AddObject method not found on GH_Document");

            var paramCount = addMethod.GetParameters().Length;
            var addResult = paramCount == 3
                ? addMethod.Invoke(document, new object[] { component, true, -1 })
                : addMethod.Invoke(document, new object[] { component, true });
            if (addResult is not bool added)
                throw new InvalidOperationException("GH_Document.AddObject returned a non-Boolean result");
            if (!added)
                return null;

            // Return the GUID
            var guidProp = component.GetType().GetProperty("InstanceGuid");
            return guidProp?.GetValue(component)?.ToString();
        }

        private void RefreshCanvas(object canvas, bool scheduleSolution = true, int delayMs = 50)
        {
            if (scheduleSolution)
            {
                // Some callers only need a repaint after they have already queued a
                // document solve. Let them opt out so we do not stack an extra canvas
                // solve onto the same UI-thread callback.
                var scheduleMethod = canvas.GetType().GetMethod("ScheduleSolution", new[] { typeof(int) });
                scheduleMethod?.Invoke(canvas, new object[] { delayMs });
            }

            // Force visual redraw of the canvas
            var refreshMethod = canvas.GetType().GetMethod("Refresh");
            refreshMethod?.Invoke(canvas, null);
        }

        /// <summary>
        /// Get input and output params info for a component
        /// </summary>
        private object? GetComponentParams(object component)
        {
            try
            {
                // Check if it's a component with Params property
                var paramsProp = component.GetType().GetProperty("Params");
                if (paramsProp == null)
                {
                    // It might be a simple param object (like slider, panel)
                    // Check if it implements IGH_Param directly
                    var nicknameProp = component.GetType().GetProperty("NickName");
                    if (nicknameProp != null)
                    {
                        return new
                        {
                            IsSimpleParam = true,
                            NickName = nicknameProp.GetValue(component)?.ToString()
                        };
                    }
                    return null;
                }

                var paramsServer = paramsProp.GetValue(component);
                if (paramsServer == null) return null;

                var inputProp = paramsServer.GetType().GetProperty("Input");
                var outputProp = paramsServer.GetType().GetProperty("Output");

                var inputs = inputProp?.GetValue(paramsServer) as System.Collections.IEnumerable;
                var outputs = outputProp?.GetValue(paramsServer) as System.Collections.IEnumerable;

                var inputList = new List<object>();
                var outputList = new List<object>();

                if (inputs != null)
                {
                    int idx = 0;
                    foreach (var input in inputs)
                    {
                        inputList.Add(new
                        {
                            Index = idx++,
                            Name = input.GetType().GetProperty("Name")?.GetValue(input)?.ToString(),
                            NickName = input.GetType().GetProperty("NickName")?.GetValue(input)?.ToString(),
                            TypeName = input.GetType().GetProperty("TypeName")?.GetValue(input)?.ToString(),
                            Access = GetParamAccessString(input),
                            Optional = GetParamOptionalFlag(input),
                            Description = input.GetType().GetProperty("Description")?.GetValue(input)?.ToString(),
                            Hidden = input.GetType().GetProperty("Hidden")?.GetValue(input) is bool hidden && hidden,
                            SourceCount = (input.GetType().GetProperty("SourceCount")?.GetValue(input) as int?) ?? 0
                        });
                    }
                }

                if (outputs != null)
                {
                    int idx = 0;
                    foreach (var output in outputs)
                    {
                        outputList.Add(new
                        {
                            Index = idx++,
                            Name = output.GetType().GetProperty("Name")?.GetValue(output)?.ToString(),
                            NickName = output.GetType().GetProperty("NickName")?.GetValue(output)?.ToString(),
                            TypeName = output.GetType().GetProperty("TypeName")?.GetValue(output)?.ToString(),
                            Access = GetParamAccessString(output),
                            Optional = GetParamOptionalFlag(output),
                            Description = output.GetType().GetProperty("Description")?.GetValue(output)?.ToString(),
                            Hidden = output.GetType().GetProperty("Hidden")?.GetValue(output) is bool hidden && hidden,
                            RecipientCount = (output.GetType().GetProperty("Recipients")?.GetValue(output) as System.Collections.IEnumerable)?.Cast<object>().Count() ?? 0
                        });
                    }
                }

                return new
                {
                    Inputs = inputList,
                    Outputs = outputList
                };
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Get runtime messages (warnings, errors) from a component
        /// </summary>
        private object? GetRuntimeMessages(object component, bool debug = false)
        {
            var debugInfo = new List<string>();
            try
            {
                // Try to find RuntimeMessages method - check all methods with that name
                var allMethods = component.GetType().GetMethods()
                    .Where(m => m.Name.Contains("Runtime") || m.Name.Contains("Message"))
                    .Select(m => $"{m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})")
                    .ToList();

                if (debug)
                    debugInfo.Add($"Methods found: {string.Join("; ", allMethods)}");

                var messagesMethod = component.GetType().GetMethod("RuntimeMessages");
                if (messagesMethod == null)
                {
                    if (debug)
                        debugInfo.Add("RuntimeMessages method not found");

                    // Return debug info if requested
                    if (debug && debugInfo.Count > 0)
                        return new { Debug = debugInfo, Warnings = new List<string>(), Errors = new List<string>() };
                    return null;
                }

                // Get the enum type from the method's parameter
                var paramInfo = messagesMethod.GetParameters();
                if (paramInfo.Length == 0)
                {
                    if (debug)
                        debugInfo.Add("RuntimeMessages has no parameters");
                    return null;
                }
                var enumType = paramInfo[0].ParameterType;
                if (debug)
                    debugInfo.Add($"Enum type: {enumType.FullName}");

                var warnings = new List<string>();
                var errors = new List<string>();

                // Check RuntimeMessageLevel property to see component state
                if (debug)
                {
                    var levelProp = component.GetType().GetProperty("RuntimeMessageLevel");
                    if (levelProp != null)
                    {
                        var level = levelProp.GetValue(component);
                        debugInfo.Add($"RuntimeMessageLevel property: {level} (int: {Convert.ToInt32(level)})");
                    }
                }

                // GH_RuntimeMessageLevel enum: Blank=0, Remark=1, Warning=10, Error=20
                // Try to get Warning level (10 = orange)
                try
                {
                    var warningLevel = Enum.ToObject(enumType, 10);
                    var warningResult = messagesMethod.Invoke(component, new object[] { warningLevel });
                    if (debug)
                        debugInfo.Add($"Warning result type: {warningResult?.GetType().FullName ?? "null"}");

                    var warningMessages = warningResult as System.Collections.IEnumerable;
                    if (warningMessages != null)
                    {
                        foreach (var msg in warningMessages)
                            warnings.Add(msg?.ToString() ?? "");
                    }
                    if (debug)
                        debugInfo.Add($"Warnings retrieved: {warnings.Count}");
                }
                catch (Exception ex)
                {
                    if (debug)
                        debugInfo.Add($"Warning retrieval error: {ex.Message}");
                }

                // Try to get Error level (20 = red)
                try
                {
                    var errorLevel = Enum.ToObject(enumType, 20);
                    var errorResult = messagesMethod.Invoke(component, new object[] { errorLevel });
                    if (debug)
                        debugInfo.Add($"Error result type: {errorResult?.GetType().FullName ?? "null"}");

                    var errorMessages = errorResult as System.Collections.IEnumerable;
                    if (errorMessages != null)
                    {
                        foreach (var msg in errorMessages)
                            errors.Add(msg?.ToString() ?? "");
                    }
                    if (debug)
                        debugInfo.Add($"Errors retrieved: {errors.Count}");
                }
                catch (Exception ex)
                {
                    if (debug)
                        debugInfo.Add($"Error retrieval error: {ex.Message}");
                }

                if (warnings.Count == 0 && errors.Count == 0 && !debug)
                    return null;

                if (debug)
                {
                    return new
                    {
                        Debug = debugInfo,
                        Warnings = warnings,
                        Errors = errors
                    };
                }

                return new
                {
                    Warnings = warnings,
                    Errors = errors
                };
            }
            catch (Exception ex)
            {
                if (debug)
                    return new { Debug = new List<string> { $"Exception: {ex.Message}" }, Warnings = new List<string>(), Errors = new List<string>() };
                return null;
            }
        }

        /// <summary>
        /// Get a param from a component by index or name.
        /// isInput=true for input params, false for output params.
        /// </summary>
        private object? GetParam(object component, bool isInput, int? index, string? name)
        {
            try
            {
                // Check if component is itself a param (like GH_NumberSlider)
                var paramsProp = component.GetType().GetProperty("Params");

                if (paramsProp == null)
                {
                    // Component might BE a param (slider, panel, etc.)
                    // For output (isInput=false), return the component itself if it's a param
                    // For input, check if it has Sources property
                    if (!isInput)
                    {
                        // Check if it implements IGH_Param by looking for Recipients property
                        if (component.GetType().GetProperty("Recipients") != null)
                            return component;
                    }
                    else
                    {
                        // For input, check if it has Sources property
                        if (component.GetType().GetProperty("Sources") != null)
                            return component;
                    }
                    return null;
                }

                var paramsServer = paramsProp.GetValue(component);
                if (paramsServer == null) return null;

                var listProp = isInput
                    ? paramsServer.GetType().GetProperty("Input")
                    : paramsServer.GetType().GetProperty("Output");

                var list = listProp?.GetValue(paramsServer) as System.Collections.IEnumerable;
                if (list == null) return null;

                var paramList = list.Cast<object>().ToList();

                if (index.HasValue && index.Value >= 0 && index.Value < paramList.Count)
                {
                    return paramList[index.Value];
                }

                if (!string.IsNullOrEmpty(name))
                {
                    var nameLower = name.ToLowerInvariant();
                    foreach (var p in paramList)
                    {
                        var pName = p.GetType().GetProperty("Name")?.GetValue(p)?.ToString()?.ToLowerInvariant();
                        var pNickname = p.GetType().GetProperty("NickName")?.GetValue(p)?.ToString()?.ToLowerInvariant();
                        if (pName == nameLower || pNickname == nameLower)
                            return p;
                    }
                }

                // If no specific param requested, return first one
                if (!index.HasValue && string.IsNullOrEmpty(name) && paramList.Count > 0)
                    return paramList[0];

                return null;
            }
            catch
            {
                return null;
            }
        }

        #endregion

    }
}
