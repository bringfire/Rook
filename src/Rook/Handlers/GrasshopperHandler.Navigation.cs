using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Rook.InternalBridge;

namespace Rook.Handlers
{
    public partial class GrasshopperHandler
    {
        /// <summary>
        /// POST /gh/explore-selection - Investigate selection mechanisms
        /// Body: { guids: string[] }
        /// </summary>
        public ApiResponse ExploreSelection(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_explore_selection");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_explore_selection", null, gh.Error);

            List<string> guids = new List<string>();
            if (!string.IsNullOrEmpty(body))
            {
                try
                {
                    var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                    var guidsEl = args?["guids"];
                    guids = guidsEl?.EnumerateArray().Select(g => g.GetString()!).ToList() ?? new List<string>();
                }
                catch { }
            }

            var exploration = new Dictionary<string, object>();

            try
            {
                // ===== CANVAS EXPLORATION =====
                var canvasType = gh.Canvas!.GetType();

                // Get hit-testing and find methods on canvas
                var canvasFindMethods = canvasType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic)
                    .Where(m => m.Name.Contains("Find") || m.Name.Contains("Hit") || m.Name.Contains("At") || m.Name.Contains("Query"))
                    .Select(m => $"{(m.IsPublic ? "public" : "nonpublic")} {m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})")
                    .Distinct()
                    .ToList();
                exploration["canvasFindMethods"] = canvasFindMethods;

                // Get all selection-related properties on canvas
                var canvasSelectionProps = canvasType.GetProperties(BindingFlags.Public | BindingFlags.Instance)
                    .Where(p => p.Name.Contains("Select") || p.Name.Contains("select"))
                    .Select(p => $"{p.Name}:{p.PropertyType.Name}")
                    .ToList();
                exploration["canvasSelectionProps"] = canvasSelectionProps;

                // Get all selection-related methods on canvas
                var canvasSelectionMethods = canvasType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Where(m => m.Name.Contains("Select") || m.Name.Contains("select"))
                    .Select(m => $"{m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})")
                    .Distinct()
                    .ToList();
                exploration["canvasSelectionMethods"] = canvasSelectionMethods;

                // ===== DOCUMENT EXPLORATION =====
                var docType = gh.Document!.GetType();

                // Get all selection-related methods on document (full detail)
                var docSelectionMethods = docType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .Where(m => m.Name.Contains("Select") || m.Name.Contains("select"))
                    .Select(m => $"{m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})")
                    .Distinct()
                    .ToList();
                exploration["documentSelectionMethods"] = docSelectionMethods;

                // ===== GH_RelevantObjectData EXPLORATION =====
                var relevantDataType = gh.Assembly!.GetType("Grasshopper.Kernel.GH_RelevantObjectData");
                if (relevantDataType != null)
                {
                    // Constructors (include non-public)
                    var ctors = relevantDataType.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                        .Select(c => $"{(c.IsPublic ? "public" : "nonpublic")} ctor({string.Join(", ", c.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})")
                        .ToList();
                    exploration["GH_RelevantObjectData_Constructors"] = ctors;

                    // All methods with RETURN TYPES
                    var methods = relevantDataType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                        .Select(m => $"{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})")
                        .ToList();
                    exploration["GH_RelevantObjectData_Methods"] = methods;

                    // Non-public methods too
                    var nonPublicMethods = relevantDataType.GetMethods(BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                        .Select(m => $"{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})")
                        .ToList();
                    exploration["GH_RelevantObjectData_NonPublicMethods"] = nonPublicMethods;

                    // All properties
                    var props = relevantDataType.GetProperties()
                        .Select(p => $"{p.Name}:{p.PropertyType.Name}(get:{p.CanRead},set:{p.CanWrite})")
                        .ToList();
                    exploration["GH_RelevantObjectData_Properties"] = props;

                    // Static methods (maybe there's a factory?)
                    var staticMethods = relevantDataType.GetMethods(BindingFlags.Public | BindingFlags.Static)
                        .Select(m => $"{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => p.ParameterType.Name))})")
                        .ToList();
                    exploration["GH_RelevantObjectData_StaticMethods"] = staticMethods;

                    // Fields (writable)
                    var fields = relevantDataType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                        .Select(f => $"{(f.IsPublic ? "public" : "nonpublic")} {f.FieldType.Name} {f.Name}")
                        .ToList();
                    exploration["GH_RelevantObjectData_Fields"] = fields;
                }

                // ===== TRY ACTUAL SELECTION =====
                if (guids.Count > 0)
                {
                    var obj = FindObjectById(gh.Document, guids[0]);
                    if (obj != null)
                    {
                        exploration["testObjectType"] = obj.GetType().Name;

                        // Get attributes
                        var attrProp = obj.GetType().GetProperty("Attributes");
                        var attr = attrProp?.GetValue(obj);

                        if (attr != null)
                        {
                            // Check Selected property
                            var selectedProp = attr.GetType().GetProperty("Selected");
                            var beforeSelected = selectedProp?.GetValue(attr);
                            exploration["beforeSelected"] = beforeSelected;

                            // Get pivot
                            var pivotProp = attr.GetType().GetProperty("Pivot");
                            var pivot = pivotProp?.GetValue(attr);
                            exploration["pivot"] = pivot?.ToString();

                            // Get Bounds
                            var boundsProp = attr.GetType().GetProperty("Bounds");
                            var bounds = boundsProp?.GetValue(attr);
                            exploration["bounds"] = bounds?.ToString();

                            // Try setting Selected = true
                            selectedProp?.SetValue(attr, true);
                            var afterSelectedAttr = selectedProp?.GetValue(attr);
                            exploration["afterSelectedOnAttr"] = afterSelectedAttr;

                            // Check document selection
                            var selectedObjsProp = gh.Document.GetType().GetProperty("SelectedObjects");
                            var selectedObjs = selectedObjsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;
                            var docSelCount = selectedObjs?.Cast<object>().Count() ?? 0;
                            exploration["docSelectedCountAfterAttrSet"] = docSelCount;

                            // Try using GH_RelevantObjectData with PointF
                            if (relevantDataType != null && pivot is PointF pf)
                            {
                                try
                                {
                                    // First deselect to test fresh
                                    selectedProp?.SetValue(attr, false);
                                    var deselectAllMethod = gh.Document.GetType().GetMethod("DeselectAll");
                                    deselectAllMethod?.Invoke(gh.Document, null);

                                    // APPROACH 1: Create GH_RelevantObjectData with point and set internal field
                                    var relevantData = Activator.CreateInstance(relevantDataType, new object[] { pf });
                                    exploration["approach1_relevantDataCreated"] = relevantData != null;

                                    // Try setting m_obj field directly
                                    var objField = relevantDataType.GetField("m_obj", BindingFlags.NonPublic | BindingFlags.Instance);
                                    if (objField != null && relevantData != null)
                                    {
                                        objField.SetValue(relevantData, obj);
                                        exploration["approach1_fieldSet"] = true;

                                        // Check if it stuck
                                        var rdObjProp = relevantDataType.GetProperty("Object");
                                        var rdObj = rdObjProp?.GetValue(relevantData);
                                        exploration["approach1_objectAfterSet"] = rdObj != null ? rdObj.GetType().Name : "null";
                                        exploration["approach1_objectMatches"] = rdObj == obj;

                                        // Now try Select
                                        var selectMethod = gh.Document.GetType().GetMethod("Select", new[] { relevantDataType });
                                        selectMethod?.Invoke(gh.Document, new object[] { relevantData });

                                        selectedObjs = selectedObjsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;
                                        docSelCount = selectedObjs?.Cast<object>().Count() ?? 0;
                                        exploration["approach1_docSelectedCount"] = docSelCount;
                                    }
                                    else
                                    {
                                        exploration["approach1_fieldNotFound"] = true;
                                    }

                                    // APPROACH 2: Try CreateObjectData instance method
                                    var createObjDataMethod = relevantDataType.GetMethod("CreateObjectData",
                                        BindingFlags.Public | BindingFlags.Instance);
                                    if (createObjDataMethod != null)
                                    {
                                        exploration["approach2_methodFound"] = true;
                                        exploration["approach2_returnType"] = createObjDataMethod.ReturnType.Name;

                                        // Call CreateObjectData on a fresh instance
                                        var tempInstance = Activator.CreateInstance(relevantDataType, new object[] { new PointF(0, 0) });
                                        var createdData = createObjDataMethod.Invoke(tempInstance, new object[] { obj });
                                        exploration["approach2_createdDataType"] = createdData?.GetType().Name ?? "null";

                                        if (createdData != null)
                                        {
                                            // Check what's inside it
                                            var rdObjProp = relevantDataType.GetProperty("Object");
                                            var rdObj = rdObjProp?.GetValue(createdData);
                                            exploration["approach2_objectInside"] = rdObj != null ? rdObj.GetType().Name : "null";

                                            // Deselect and try with this
                                            deselectAllMethod?.Invoke(gh.Document, null);
                                            var selectMethod = gh.Document.GetType().GetMethod("Select", new[] { relevantDataType });
                                            selectMethod?.Invoke(gh.Document, new object[] { createdData });

                                            selectedObjs = selectedObjsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;
                                            docSelCount = selectedObjs?.Cast<object>().Count() ?? 0;
                                            exploration["approach2_docSelectedCount"] = docSelCount;
                                        }
                                    }

                                    // APPROACH 3: Try SelectAll()
                                    deselectAllMethod?.Invoke(gh.Document, null);
                                    var selectAllMethod = gh.Document.GetType().GetMethod("SelectAll");
                                    selectAllMethod?.Invoke(gh.Document, null);

                                    selectedObjs = selectedObjsProp?.GetValue(gh.Document) as System.Collections.IEnumerable;
                                    docSelCount = selectedObjs?.Cast<object>().Count() ?? 0;
                                    exploration["approach3_selectAllCount"] = docSelCount;

                                    // Check if object's attribute shows selected
                                    var objAttrAfterSelectAll = selectedProp?.GetValue(attr);
                                    exploration["approach3_attrSelectedAfterSelectAll"] = objAttrAfterSelectAll;
                                }
                                catch (Exception ex)
                                {
                                    exploration["relevantDataError"] = ex.InnerException?.Message ?? ex.Message;
                                    exploration["relevantDataErrorStack"] = ex.InnerException?.StackTrace?.Split('\n').Take(3).ToArray();
                                }
                            }
                        }
                    }
                }

                return new ApiResponse
                {
                    Success = true,
                    Data = exploration
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = new { Error = ex.Message, Exploration = exploration }
                };
            }
        }

        /// <summary>
        /// POST /gh/explore-cluster - Investigate GH_Cluster class for alternative creation methods
        /// </summary>
        public ApiResponse ExploreCluster(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_explore_cluster");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_explore_cluster", null, gh.Error);

            var exploration = new Dictionary<string, object>();

            try
            {
                var clusterType = gh.Assembly!.GetType("Grasshopper.Kernel.Special.GH_Cluster");
                if (clusterType == null)
                    return new ApiResponse { Success = false, Data = "GH_Cluster type not found" };

                // All public methods
                var publicMethods = clusterType.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Select(m => $"{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})")
                    .OrderBy(s => s)
                    .ToList();
                exploration["publicMethods"] = publicMethods;

                // Static methods
                var staticMethods = clusterType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Select(m => $"{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})")
                    .ToList();
                exploration["staticMethods"] = staticMethods;

                // Properties
                var properties = clusterType.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Select(p => $"{p.PropertyType.Name} {p.Name}(get:{p.CanRead},set:{p.CanWrite})")
                    .ToList();
                exploration["properties"] = properties;

                // Methods related to "Create" or "Add" or "Document"
                var createMethods = clusterType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static)
                    .Where(m => m.Name.Contains("Create") || m.Name.Contains("Add") || m.Name.Contains("Document") || m.Name.Contains("Object"))
                    .Select(m => $"{(m.IsPublic ? "public" : "nonpublic")} {(m.IsStatic ? "static " : "")}{m.ReturnType.Name} {m.Name}({string.Join(", ", m.GetParameters().Select(p => $"{p.ParameterType.Name} {p.Name}"))})")
                    .Distinct()
                    .ToList();
                exploration["createAddDocumentMethods"] = createMethods;

                // Fields
                var fields = clusterType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Select(f => $"{(f.IsPublic ? "public" : "nonpublic")} {f.FieldType.Name} {f.Name}")
                    .ToList();
                exploration["fields"] = fields;

                // Check for ClusterDocument property or similar
                var docRelated = clusterType.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                    .Where(m => m.Name.ToLower().Contains("doc"))
                    .Select(m => $"{m.MemberType}: {m.Name}")
                    .ToList();
                exploration["docRelatedMembers"] = docRelated;

                // Check inheritance
                var baseType = clusterType.BaseType;
                var inheritance = new List<string>();
                while (baseType != null && baseType != typeof(object))
                {
                    inheritance.Add(baseType.Name);
                    baseType = baseType.BaseType;
                }
                exploration["inheritance"] = inheritance;

                // Interfaces
                var interfaces = clusterType.GetInterfaces()
                    .Select(i => i.Name)
                    .ToList();
                exploration["interfaces"] = interfaces;

                return new ApiResponse
                {
                    Success = true,
                    Data = exploration
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse
                {
                    Success = false,
                    Data = new { Error = ex.Message, Exploration = exploration }
                };
            }
        }

        #region Canvas Navigation

        /// <summary>
        /// POST /gh/canvas/focus - Zoom canvas to fit all objects or specific component IDs.
        /// Body: { ids?: string[], padding?: number }
        /// </summary>
        internal ApiResponse FocusCanvas(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_canvas_focus");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_canvas_focus", null, gh.Error);

            try
            {
                List<string>? ids = null;
                float padding = 20f;

                if (!string.IsNullOrEmpty(body))
                {
                    try
                    {
                        var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                        if (args != null)
                        {
                            if (args.TryGetValue("ids", out var idsEl) && idsEl.ValueKind == JsonValueKind.Array)
                                ids = idsEl.EnumerateArray().Select(e => e.GetString()!).ToList();
                            if (args.TryGetValue("padding", out var padEl))
                                padding = padEl.GetSingle();
                        }
                    }
                    catch { }
                }

                var viewportProp = gh.Canvas!.GetType().GetProperty("Viewport");
                var viewport = viewportProp?.GetValue(gh.Canvas);
                if (viewport == null)
                    return new ApiResponse { Success = false, Data = "Cannot access canvas viewport" };

                // Collect all document objects
                var objectsProp = gh.Document!.GetType().GetProperty("Objects");
                var allObjects = (objectsProp?.GetValue(gh.Document) as System.Collections.IEnumerable)?
                    .Cast<object>().ToList() ?? new List<object>();

                List<object> targetObjects;
                if (ids != null && ids.Count > 0)
                {
                    var targetGuids = new HashSet<string>();
                    foreach (var id in ids)
                    {
                        var resolved = _idRegistry.Resolve(id);
                        if (resolved.HasValue)
                            targetGuids.Add(resolved.Value.ToString());
                        else
                            targetGuids.Add(id);
                    }

                    targetObjects = allObjects.Where(obj =>
                    {
                        var guidProp = obj.GetType().GetProperty("InstanceGuid");
                        var objGuid = guidProp?.GetValue(obj)?.ToString();
                        return objGuid != null && targetGuids.Contains(objGuid);
                    }).ToList();
                }
                else
                {
                    targetObjects = allObjects;
                }

                if (targetObjects.Count == 0)
                    return new ApiResponse { Success = false, Data = "No objects found to focus on" };

                // Compute bounding envelope from Pivot points (document space)
                // Pivot is the only reliable document-space coordinate on IGH_Attributes.
                // Bounds is in screen space (transformed by current viewport) — not usable here.
                float minX = float.MaxValue, minY = float.MaxValue;
                float maxX = float.MinValue, maxY = float.MinValue;
                int collected = 0;
                foreach (var obj in targetObjects)
                {
                    var attrProp = obj.GetType().GetProperty("Attributes");
                    var attr = attrProp?.GetValue(obj);
                    if (attr == null) continue;

                    var pivotProp = attr.GetType().GetProperty("Pivot");
                    if (pivotProp == null) continue;
                    var pivot = pivotProp.GetValue(attr);
                    if (pivot is PointF pf)
                    {
                        if (pf.X < minX) minX = pf.X;
                        if (pf.Y < minY) minY = pf.Y;
                        if (pf.X > maxX) maxX = pf.X;
                        if (pf.Y > maxY) maxY = pf.Y;
                        collected++;
                    }
                }

                if (collected == 0)
                    return new ApiResponse { Success = false, Data = "No attributes with pivot found for target objects" };

                // Add padding for component sizes (pivots are top-left corners, components extend ~120x40)
                float compPadding = 80f + padding;
                minX -= compPadding;
                minY -= compPadding;
                maxX += compPadding;
                maxY += compPadding;

                float docWidth = maxX - minX;
                float docHeight = maxY - minY;

                // Step 1: Set zoom FIRST (zoom changes may reset MidPoint)
                var canvasSizeProp = gh.Canvas!.GetType().GetProperty("ClientSize");
                var clientSize = canvasSizeProp?.GetValue(gh.Canvas);
                var zoomProp = viewport.GetType().GetProperties()
                    .FirstOrDefault(p => p.Name == "Zoom" && p.GetIndexParameters().Length == 0);
                if (clientSize is Size cs && cs.Width > 0 && cs.Height > 0 && zoomProp != null && zoomProp.CanWrite)
                {
                    float zoomX = cs.Width / docWidth;
                    float zoomY = cs.Height / docHeight;
                    float fitZoom = Math.Min(zoomX, zoomY);
                    zoomProp.SetValue(viewport, fitZoom);
                }

                // Step 2: Force projection recomputation after zoom change
                var computeProjection = viewport.GetType().GetMethod("ComputeProjection");
                computeProjection?.Invoke(viewport, null);

                // Step 3: Set center AFTER zoom (MidPoint is in document space)
                var center = new PointF(minX + docWidth / 2f, minY + docHeight / 2f);
                var midPointProp = viewport.GetType().GetProperty("MidPoint");
                midPointProp?.SetValue(viewport, center);

                // Step 4: Recompute projection again and repaint
                computeProjection?.Invoke(viewport, null);
                RefreshCanvas(gh.Canvas);

                return new ApiResponse
                {
                    Success = true,
                    Data = new { focused = collected, total = targetObjects.Count }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"FocusCanvas failed: {ex.Message}" };
            }
        }

        /// <summary>
        /// POST /gh/canvas/zoom - Set zoom level and/or center point.
        /// Body: { zoom?: number, centerX?: number, centerY?: number }
        /// </summary>
        internal ApiResponse ZoomCanvas(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_canvas_zoom");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_canvas_zoom", null, gh.Error);

            if (string.IsNullOrEmpty(body))
                return new ApiResponse { Success = false, Data = "Missing body parameters" };

            try
            {
                double? zoom = null;
                float? centerX = null;
                float? centerY = null;

                var args = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(body);
                if (args != null)
                {
                    if (args.TryGetValue("zoom", out var zoomEl))
                        zoom = zoomEl.GetDouble();
                    if (args.TryGetValue("centerX", out var cxEl))
                        centerX = cxEl.GetSingle();
                    if (args.TryGetValue("centerY", out var cyEl))
                        centerY = cyEl.GetSingle();
                }

                if (zoom == null && centerX == null && centerY == null)
                    return new ApiResponse { Success = false, Data = "Provide at least one of: zoom, centerX, centerY" };

                var viewportProp = gh.Canvas!.GetType().GetProperty("Viewport");
                var viewport = viewportProp?.GetValue(gh.Canvas);
                if (viewport == null)
                    return new ApiResponse { Success = false, Data = "Cannot access canvas viewport" };

                // Set Zoom — use parameterless property (not the indexed Zoom[Boolean])
                bool zoomApplied = false;
                if (zoom.HasValue)
                {
                    var zoomProps = viewport.GetType().GetProperties()
                        .Where(p => p.Name == "Zoom" && p.GetIndexParameters().Length == 0)
                        .ToList();
                    var zoomProp = zoomProps.FirstOrDefault();
                    if (zoomProp != null && zoomProp.CanWrite)
                    {
                        zoomProp.SetValue(viewport, (float)zoom.Value);
                        zoomApplied = true;
                    }
                }

                // Set MidPoint
                bool centerApplied = false;
                if (centerX.HasValue || centerY.HasValue)
                {
                    var midPointProp = viewport.GetType().GetProperty("MidPoint");
                    if (midPointProp != null)
                    {
                        var current = midPointProp.GetValue(viewport);
                        float cx = centerX ?? (current is PointF cp ? cp.X : 0);
                        float cy = centerY ?? (current is PointF cp2 ? cp2.Y : 0);
                        midPointProp.SetValue(viewport, new PointF(cx, cy));
                        centerApplied = true;
                    }
                }

                RefreshCanvas(gh.Canvas);

                // Read back final state
                var finalZoomProp = viewport.GetType().GetProperties()
                    .FirstOrDefault(p => p.Name == "Zoom" && p.GetIndexParameters().Length == 0);
                var finalMidProp = viewport.GetType().GetProperty("MidPoint");
                var finalZoom = finalZoomProp?.GetValue(viewport);
                var finalMid = finalMidProp?.GetValue(viewport);

                var warnings = new List<string>();
                if (zoom.HasValue && !zoomApplied) warnings.Add("Zoom property not found or not writable");
                if ((centerX.HasValue || centerY.HasValue) && !centerApplied) warnings.Add("MidPoint property not found");

                return new ApiResponse
                {
                    Success = true,
                    Data = new
                    {
                        zoom = finalZoom,
                        midPoint = finalMid is PointF mp ? new { x = mp.X, y = mp.Y } : null,
                        warnings = warnings.Count > 0 ? warnings : null
                    }
                };
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"ZoomCanvas failed: {ex.Message}" };
            }
        }

        /// <summary>
        /// GET /gh/canvas/image - Capture the canvas as a PNG image.
        /// Always saves to file, returns file path.
        /// </summary>
        internal ApiResponse CaptureCanvasImage(string? body)
        {
            var notReady = EnsureGrasshopperReadyForEdit("gh_canvas_image");
            if (notReady != null)
                return notReady;

            var gh = GetGrasshopper();
            if (!gh.Success)
                return GrasshopperNotReadyResponse("gh_canvas_image", null, gh.Error);

            try
            {
                // Get GH_CanvasMode.Export via reflection
                var canvasModeType = gh.Assembly!.GetType("Grasshopper.GUI.Canvas.GH_CanvasMode");
                if (canvasModeType == null)
                    return new ApiResponse { Success = false, Data = "GH_CanvasMode type not found" };

                object exportMode;
                try { exportMode = Enum.Parse(canvasModeType, "Export"); }
                catch (ArgumentException)
                {
                    return new ApiResponse { Success = false, Data = "GH_CanvasMode.Export not found — GH version may differ" };
                }

                // Call canvas.GetCanvasScreenBuffer(GH_CanvasMode.Export)
                var bufferMethod = gh.Canvas!.GetType().GetMethod("GetCanvasScreenBuffer",
                    new[] { canvasModeType });
                if (bufferMethod == null)
                    return new ApiResponse { Success = false, Data = "GetCanvasScreenBuffer method not found" };

                var bitmap = bufferMethod.Invoke(gh.Canvas, new[] { exportMode }) as Bitmap;
                if (bitmap == null)
                    return new ApiResponse { Success = false, Data = "Canvas capture returned null" };

                try
                {
                    var tempFolder = Path.Combine(Path.GetTempPath(), "rook", "gh");
                    Directory.CreateDirectory(tempFolder);
                    var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
                    var filePath = Path.Combine(tempFolder, $"canvas_{timestamp}.png");
                    bitmap.Save(filePath, ImageFormat.Png);

                    int width = bitmap.Width;
                    int height = bitmap.Height;

                    // Get visible region from viewport
                    object? visibleRegion = null;
                    var viewportProp = gh.Canvas.GetType().GetProperty("Viewport");
                    var viewport = viewportProp?.GetValue(gh.Canvas);
                    if (viewport != null)
                    {
                        var visRegionProp = viewport.GetType().GetProperty("VisibleRegion");
                        var vr = visRegionProp?.GetValue(viewport);
                        if (vr is Rectangle r)
                            visibleRegion = new { x = r.X, y = r.Y, width = r.Width, height = r.Height };
                        else if (vr is RectangleF rf)
                            visibleRegion = new { x = rf.X, y = rf.Y, width = rf.Width, height = rf.Height };
                    }

                    return new ApiResponse
                    {
                        Success = true,
                        Data = new Dictionary<string, object?>
                        {
                            ["filePath"] = filePath,
                            ["width"] = width,
                            ["height"] = height,
                            ["format"] = "png",
                            ["visibleRegion"] = visibleRegion,
                            ["message"] = "Canvas image saved. Use the Read tool to view the image."
                        }
                    };
                }
                finally
                {
                    bitmap.Dispose();
                }
            }
            catch (Exception ex)
            {
                return new ApiResponse { Success = false, Data = $"CaptureCanvasImage failed: {ex.Message}" };
            }
        }

        #endregion
    }
}
