# -*- coding: utf-8 -*-
"""IronPython 2.7 client + in-process Rhino.Inside / ExternalEvent helpers for RookBIM."""

import glob
import json
import os
import tempfile
import threading

import clr
clr.AddReference("System")
import System
from System import Activator, AppDomain, BitConverter, Guid
from System.Collections.Generic import List
from System.IO import File, Path as NetPath, StreamReader
from System.Net import HttpWebRequest, WebException
from System.Security.Cryptography import SHA256
from System.Text import Encoding
from System.Threading import Thread, ThreadStart


CLIENT_HEADER_NAME = "X-Rook-Client"
CLIENT_HEADER_VALUE = "rook-mcp"

_ACTIVE_EVENT_LOCK = threading.Lock()
_ACTIVE_EXTERNAL_EVENTS = []


def _discovery_dirs():
    dirs = []
    local_app = os.environ.get("LOCALAPPDATA")
    if local_app:
        dirs.append(os.path.join(local_app, "Rook", "discovery"))
    dirs.append(os.path.join(tempfile.gettempdir(), "rook"))
    return dirs


def _is_loopback(host):
    if not host:
        return True
    return host.strip().lower() in ("127.0.0.1", "localhost")


def _http_get_json_no_redirect(url, timeout_ms=1500):
    req = HttpWebRequest.Create(url)
    req.Method = "GET"
    req.Timeout = timeout_ms
    req.ReadWriteTimeout = timeout_ms
    req.AllowAutoRedirect = False
    req.Headers.Add(CLIENT_HEADER_NAME, CLIENT_HEADER_VALUE)
    req.Accept = "application/json"
    resp = req.GetResponse()
    try:
        if int(resp.StatusCode) != 200:
            return None
        reader = StreamReader(resp.GetResponseStream(), Encoding.UTF8)
        try:
            text = reader.ReadToEnd()
        finally:
            reader.Close()
        return json.loads(text) if text else None
    finally:
        resp.Close()


def _verify_live_capabilities(port, expected_pid, expected_gen_id):
    """Verify RookNative /capabilities without touching Revit's UI thread."""
    try:
        url = "http://127.0.0.1:{0}/capabilities".format(int(port))
        cap = _http_get_json_no_redirect(url, timeout_ms=1500)
        if not isinstance(cap, dict):
            return False
        if cap.get("source") != "RookNative":
            return False
        if cap.get("pluginType") != "native":
            return False
        if cap.get("rhinoInside") is not True:
            return False
        if cap.get("processId") != expected_pid:
            return False
        if not expected_gen_id or cap.get("hostGenerationId") != expected_gen_id:
            return False
        return True
    except Exception:
        return False


def discover_rhino_target():
    """Return (port, host_generation_id) for the verified RookNative listener in this Revit PID."""
    current_pid = os.getpid()
    verified_targets = []
    seen_ports = set()

    for folder in _discovery_dirs():
        if not os.path.isdir(folder):
            continue
        for path in glob.glob(os.path.join(folder, "*.json")):
            try:
                with open(path, "r") as handle:
                    data = json.load(handle)
                if not isinstance(data, dict):
                    continue
                if data.get("pluginType") != "native":
                    continue
                if data.get("rhinoInside") is not True:
                    continue
                if data.get("processId") != current_pid:
                    continue
                if not _is_loopback(data.get("host")):
                    continue
                port = int(data.get("port") or 0)
                gen_id = data.get("hostGenerationId") or ""
                if port <= 0 or not gen_id or port in seen_ports:
                    continue
                if _verify_live_capabilities(port, current_pid, gen_id):
                    seen_ports.add(port)
                    verified_targets.append((port, gen_id))
            except Exception:
                continue

    if len(verified_targets) == 1:
        return verified_targets[0]
    return (None, None)


def discover_rhino_port():
    """Return the verified RookNative port for the current Revit PID + Rhino.Inside."""
    return discover_rhino_target()[0]


def http_json(method, path, payload=None, port=None, timeout_ms=120000):
    """Send an HTTP JSON request to the verified RookNative listener."""
    target_port = port or discover_rhino_port()
    if not target_port:
        return {
            "success": False,
            "errorCode": "no_rhino_instance",
            "message": "No verified RookNative / Rhino.Inside listener was found for this Revit process.",
        }

    url = "http://127.0.0.1:{0}{1}".format(int(target_port), path)
    req = HttpWebRequest.Create(url)
    req.Method = method.upper()
    req.Timeout = timeout_ms
    req.ReadWriteTimeout = timeout_ms
    req.AllowAutoRedirect = False
    req.Headers.Add(CLIENT_HEADER_NAME, CLIENT_HEADER_VALUE)
    req.Accept = "application/json"

    if payload is not None:
        raw_bytes = Encoding.UTF8.GetBytes(json.dumps(payload))
        req.ContentType = "application/json; charset=utf-8"
        req.ContentLength = raw_bytes.Length
        stream = req.GetRequestStream()
        try:
            stream.Write(raw_bytes, 0, raw_bytes.Length)
        finally:
            stream.Close()
    elif req.Method == "POST":
        req.ContentLength = 0

    try:
        resp = req.GetResponse()
        try:
            reader = StreamReader(resp.GetResponseStream(), Encoding.UTF8)
            try:
                text = reader.ReadToEnd()
            finally:
                reader.Close()
        finally:
            resp.Close()
        return json.loads(text) if text else {"success": True}
    except WebException as ex:
        body = ""
        if ex.Response is not None:
            try:
                reader = StreamReader(ex.Response.GetResponseStream(), Encoding.UTF8)
                try:
                    body = reader.ReadToEnd()
                finally:
                    reader.Close()
            except Exception:
                body = ""
        if body:
            try:
                return json.loads(body)
            except Exception:
                pass
        return {
            "success": False,
            "errorCode": "http_error",
            "message": str(ex),
        }


def unwrap_data(response):
    if isinstance(response, dict) and "data" in response:
        return response["data"]
    return response


def is_success(response):
    return isinstance(response, dict) and response.get("success") is not False


def _find_loaded_assembly(name):
    for asm in AppDomain.CurrentDomain.GetAssemblies():
        try:
            if asm.GetName().Name == name:
                return asm
        except Exception:
            continue
    return None


def get_active_rhino_doc():
    """Return Rhino.RhinoDoc.ActiveDoc from the in-process RhinoCommon assembly, or None."""
    asm = _find_loaded_assembly("RhinoCommon")
    if asm is None:
        return None
    try:
        rhino_doc_type = asm.GetType("Rhino.RhinoDoc")
        if rhino_doc_type is None:
            return None
        prop = rhino_doc_type.GetProperty("ActiveDoc")
        if prop is None:
            return None
        return prop.GetValue(None, None)
    except Exception:
        return None


def _compute_document_key_hash(domain, creation_guid_str, path_str):
    if not path_str or not creation_guid_str:
        return None
    try:
        normalized = path_str.replace("/", "\\")
        if (
            normalized.startswith("\\\\?\\")
            or normalized.startswith("\\\\.\\")
            or normalized.startswith("\\??\\")
        ):
            return None
        full_path = NetPath.GetFullPath(normalized).replace("/", "\\")
        root = NetPath.GetPathRoot(full_path)
        if not root:
            return None
        if full_path.startswith("\\\\"):
            canonical = full_path.rstrip("\\")
        elif len(full_path) >= 3 and full_path[1] == ":" and full_path[2] == "\\":
            drive_root = full_path[0].upper() + ":\\"
            canonical = drive_root if full_path.lower() == drive_root.lower() else full_path.rstrip("\\")
        else:
            return None
        canonical = canonical.upper()
        payload = domain + "\0" + creation_guid_str.lower() + "\0" + canonical
        raw = Encoding.UTF8.GetBytes(payload)
        sha = SHA256.Create()
        try:
            digest = BitConverter.ToString(sha.ComputeHash(raw)).Replace("-", "").ToLowerInvariant()
        finally:
            sha.Dispose()
        prefix = "file-document-v1:" if domain == "rookbim:file-workshared:v1" else "saved-document-v1:"
        return prefix + digest
    except Exception:
        return None


def get_active_revit_document_key(doc):
    """Compute the canonical RookBIM documentKey for an active Revit Document on the UI thread."""
    if doc is None:
        return None
    try:
        if doc.IsDetached or doc.IsFamilyDocument:
            return None
        creation_guid = doc.CreationGUID
        if creation_guid == Guid.Empty:
            return None
        guid_str = creation_guid.ToString("D")
        if doc.IsWorkshared:
            if doc.IsModelInCloud:
                return None
            mp = doc.GetWorksharingCentralModelPath()
            if mp is None or mp.ServerPath:
                return None
            clr.AddReference("RevitAPI")
            from Autodesk.Revit import DB
            central_path = DB.ModelPathUtils.ConvertModelPathToUserVisiblePath(mp)
            return _compute_document_key_hash("rookbim:file-workshared:v1", guid_str, central_path)
        doc_path = doc.PathName
        if not doc_path:
            return None
        return _compute_document_key_hash("rookbim:saved-project:v1", guid_str, doc_path)
    except Exception:
        return None


def _layer_info(rhino_doc, layer_index):
    try:
        if layer_index is not None and 0 <= layer_index < rhino_doc.Layers.Count:
            layer = rhino_doc.Layers[layer_index]
            return (layer.FullPath or "", bool(layer.IsVisible), bool(layer.IsLocked))
    except Exception:
        pass
    return ("", True, False)


def _iter_all_rhino_objects(rhino_doc):
    asm = _find_loaded_assembly("RhinoCommon")
    if asm is not None:
        try:
            settings_type = asm.GetType("Rhino.DocObjects.ObjectEnumeratorSettings")
            if settings_type is not None:
                settings = Activator.CreateInstance(settings_type)
                settings.NormalObjects = True
                settings.LockedObjects = True
                settings.HiddenObjects = True
                settings.ReferenceObjects = True
                settings.DeletedObjects = False
                return rhino_doc.Objects.GetObjectList(settings)
        except Exception:
            pass
    return rhino_doc.Objects


def get_inprocess_rhino_selected_revit_objects(rhino_doc):
    """Read selected Rhino objects directly via RhinoCommon.

    Returns (matched, skipped_non_revit, failed_reads).
    """
    matched = []
    skipped = 0
    failed_reads = []
    if rhino_doc is None:
        return matched, skipped, failed_reads
    for obj in rhino_doc.Objects.GetSelectedObjects(False, False):
        oid = None
        try:
            oid = str(obj.Id)
            attrs = obj.Attributes
            source = (attrs.GetUserString("rook.source") or "").strip().lower()
            uid = (attrs.GetUserString("revit.uniqueId") or "").strip()
            if not uid or (source and source != "revit"):
                skipped += 1
                continue
            layer_path, _, _ = _layer_info(rhino_doc, attrs.LayerIndex)
            matched.append({
                "rhinoObjectId": oid,
                "layer": layer_path,
                "name": attrs.Name or "",
                "uniqueId": uid,
                "elementId": (attrs.GetUserString("revit.elementId") or "").strip(),
                "documentKey": (attrs.GetUserString("revit.documentKey") or "").strip(),
                "category": (attrs.GetUserString("revit.category") or "").strip(),
                "family": (attrs.GetUserString("revit.family") or "").strip(),
                "type": (attrs.GetUserString("revit.type") or "").strip(),
                "level": (attrs.GetUserString("revit.level") or "").strip(),
            })
        except Exception as exc:
            failed_reads.append({"rhinoObjectId": oid or "unknown", "error": str(exc)})
    return matched, skipped, failed_reads


def find_inprocess_rhino_objects_by_revit_uids(rhino_doc, target_uids, active_doc_key):
    """Search ALL Rhino objects in-process by revit.uniqueId with documentKey & selectability checks.

    Returns dict: {"matched": [...], "unselectable": [...], "missingProvenance": [...],
                   "mismatched": [...], "failedReads": [...]}.
    """
    matched = []
    unselectable = []
    missing_prov = []
    mismatched = []
    failed_reads = []
    if rhino_doc is None or not target_uids:
        return {
            "matched": matched,
            "unselectable": unselectable,
            "missingProvenance": missing_prov,
            "mismatched": mismatched,
            "failedReads": failed_reads,
        }

    for obj in _iter_all_rhino_objects(rhino_doc):
        oid = None
        try:
            oid = str(obj.Id)
            if getattr(obj, "IsDeleted", False):
                continue
            attrs = obj.Attributes
            source = (attrs.GetUserString("rook.source") or "").strip().lower()
            uid = (attrs.GetUserString("revit.uniqueId") or "").strip()
            if not uid or (source and source != "revit") or uid not in target_uids:
                continue
            stamped_key = (attrs.GetUserString("revit.documentKey") or "").strip()
            if not stamped_key:
                missing_prov.append(oid)
                continue
            if stamped_key != active_doc_key:
                mismatched.append(oid)
                continue
            _, layer_visible, layer_locked = _layer_info(rhino_doc, attrs.LayerIndex)
            selectable = (
                bool(getattr(obj, "IsNormal", True))
                and not bool(getattr(obj, "IsLocked", False))
                and not bool(getattr(obj, "IsHidden", False))
                and layer_visible
                and not layer_locked
            )
            if selectable and hasattr(obj, "IsSelectable"):
                try:
                    selectable = bool(obj.IsSelectable(True, False, False, False))
                except Exception:
                    pass
            if selectable:
                matched.append(obj)
            else:
                unselectable.append(oid)
        except Exception as exc:
            failed_reads.append({"rhinoObjectId": oid or "unknown", "error": str(exc)})

    return {
        "matched": matched,
        "unselectable": unselectable,
        "missingProvenance": missing_prov,
        "mismatched": mismatched,
        "failedReads": failed_reads,
    }


def compute_file_sha256(path):
    """Compute 'sha256:<hex>' for an on-disk file, or None if missing/unreadable."""
    if not path or not os.path.isfile(path):
        return None
    try:
        sha = SHA256.Create()
        try:
            stream = File.OpenRead(path)
            try:
                digest = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant()
                return "sha256:" + digest
            finally:
                stream.Close()
        finally:
            sha.Dispose()
    except Exception:
        return None


def _pyrevit_handoff_dir():
    data_dir = os.environ.get("ROOK_DATA_DIR")
    if data_dir:
        return os.path.join(data_dir, "pyrevit")
    local_app = os.environ.get("LOCALAPPDATA")
    if local_app:
        return os.path.join(local_app, "Rook", "data", "pyrevit")
    return os.path.join(tempfile.gettempdir(), "rook-pyrevit")


def _last_bundle_record_path():
    return os.path.join(_pyrevit_handoff_dir(), "last_bundle.json")


def _legacy_last_bundle_record_path():
    if os.environ.get("ROOK_DATA_DIR"):
        return None
    local_app = os.environ.get("LOCALAPPDATA")
    if not local_app:
        return None
    return os.path.join(local_app, "Rook", "pyrevit", "last_bundle.json")


def save_last_bundle(info):
    path = _last_bundle_record_path()
    folder = os.path.dirname(path)
    if not os.path.isdir(folder):
        os.makedirs(folder)
    tmp_path = os.path.join(folder, "last_bundle.{0}.tmp".format(os.getpid()))
    with open(tmp_path, "w") as handle:
        json.dump(info, handle, indent=2)
    if File.Exists(path):
        File.Replace(tmp_path, path, None)
    else:
        File.Move(tmp_path, path)


def _newest_validation_fallback():
    export_dir = os.path.join(tempfile.gettempdir(), "rookbim-export-to-rhino")
    if not os.path.isdir(export_dir):
        return None
    validations = glob.glob(os.path.join(export_dir, "*.validation.json"))
    if not validations:
        return None
    validations.sort(key=lambda p: os.path.getmtime(p), reverse=True)
    val_path = validations[0]
    base = val_path[:-len(".validation.json")]
    return {
        "validation": val_path,
        "sidecar": base + ".sidecar.json",
        "model3dm": base + ".3dm",
        "bundleDirectory": export_dir,
    }


def _try_load_record_file(record_path):
    if not record_path or not os.path.isfile(record_path):
        return None
    try:
        with open(record_path, "r") as handle:
            record = json.load(handle)
        if isinstance(record, dict) and record.get("validation") and os.path.isfile(record.get("validation")):
            return record
    except Exception:
        pass
    return None


def load_last_bundle():
    """Return bundle metadata dict with validation + sidecar data if present."""
    record = _try_load_record_file(_last_bundle_record_path())
    if not record:
        record = _try_load_record_file(_legacy_last_bundle_record_path())
    if not record:
        record = _newest_validation_fallback()
    if not record:
        return None

    result = dict(record)
    for key in ("validation", "sidecar"):
        fpath = result.get(key)
        if fpath and os.path.isfile(fpath):
            try:
                with open(fpath, "r") as handle:
                    result[key + "Data"] = json.load(handle)
            except Exception:
                result[key + "Data"] = None
    return result


def _read_json_file(path):
    if not path or not os.path.isfile(path):
        return None
    try:
        with open(path, "r") as handle:
            data = json.load(handle)
        return data if isinstance(data, dict) else None
    except Exception:
        return None


def _collect_exported_unique_ids(sidecar_path):
    """Return UniqueIds only for successfully exported elements and materialized rooms."""
    uids = []
    sidecar = _read_json_file(sidecar_path)
    if not sidecar:
        return uids
    seen = set()
    for elem in (sidecar.get("elements") or []):
        if elem.get("geometryQuality") == "failed":
            continue
        uid = ((elem.get("identity") or {}).get("uniqueId") or "").strip()
        if uid and uid not in seen:
            seen.add(uid)
            uids.append(uid)
    for room in (sidecar.get("rooms") or []):
        if room.get("geometryRepresentation") not in ("room_mesh", "room_volume_brep"):
            continue
        uid = (room.get("uniqueId") or "").strip()
        if uid and uid not in seen:
            seen.add(uid)
            uids.append(uid)
    return uids


def run_async_export_workflow(
    uiapp,
    req_payload,
    expected_doc_key,
    expected_rhino_sn,
    export_dir,
    bundle_name,
    preset,
    port,
    expected_host_gen_id=None,
):
    """Run export + verified pre-import checks + import off Revit's UI thread via ExternalEvent."""
    clr.AddReference("RevitAPI")
    clr.AddReference("RevitAPIUI")
    from Autodesk.Revit import DB, UI

    state = {
        "ok": False,
        "error_title": "RookBIM Export",
        "error_message": "",
        "preset": preset,
        "levels": req_payload.get("levels") or [],
        "expected_doc_key": expected_doc_key,
        "imported_count": 0,
        "summary": {},
        "exported_uids": [],
        "handoff_warning": None,
        "event_entry": None,
    }

    class _ExportCompleteHandler(UI.IExternalEventHandler):
        def Execute(self, app):
            try:
                if not state["ok"]:
                    UI.TaskDialog.Show(state["error_title"], state["error_message"])
                    return

                uidoc = app.ActiveUIDocument
                doc = uidoc.Document if uidoc is not None else None
                if doc is None:
                    UI.TaskDialog.Show("RookBIM Export", "Exported to Rhino, but no Revit document is active.")
                    return

                current_key = get_active_revit_document_key(doc)
                highlighted = 0
                if expected_doc_key and current_key == expected_doc_key:
                    ids = List[DB.ElementId]()
                    for uid in state["exported_uids"]:
                        elem = doc.GetElement(uid)
                        if elem is not None:
                            ids.Add(elem.Id)
                    if ids.Count > 0:
                        uidoc.Selection.SetElementIds(ids)
                        highlighted = ids.Count

                summary = state["summary"] or {}
                lines = [
                    "Preset: {0}".format(state["preset"]),
                    "Levels: {0}".format(", ".join(state["levels"]) if state["levels"] else "All"),
                    "Layer scheme: by_level_then_category (by_category colors)",
                    "Rhino objects imported: {0}".format(state["imported_count"]),
                    "Revit elements highlighted: {0}".format(highlighted),
                ]
                if summary.get("digest"):
                    lines.append("")
                    lines.append(summary.get("digest"))
                if state["handoff_warning"]:
                    lines.append("")
                    lines.append("Warning: " + state["handoff_warning"])
                UI.TaskDialog.Show("RookBIM Export Complete", "\n".join(lines))
            finally:
                entry = state.get("event_entry")
                if entry is not None:
                    with _ACTIVE_EVENT_LOCK:
                        if entry in _ACTIVE_EXTERNAL_EVENTS:
                            _ACTIVE_EXTERNAL_EVENTS.remove(entry)

        def GetName(self):
            return "RookBIM Export Completion"

    handler = _ExportCompleteHandler()
    ext_event = UI.ExternalEvent.Create(handler)
    entry = (handler, ext_event)
    state["event_entry"] = entry
    with _ACTIVE_EVENT_LOCK:
        _ACTIVE_EXTERNAL_EVENTS.append(entry)

    def _worker():
        try:
            export_resp = http_json("POST", "/bim/export-preset", req_payload, port=port)
            if not is_success(export_resp):
                state["error_message"] = "Export failed: {0}".format(
                    export_resp.get("message") or json.dumps(export_resp)
                )
                return

            data = unwrap_data(export_resp) or {}
            paths = data.get("paths") or {}
            model3dm = paths.get("model3dm") or os.path.join(export_dir, bundle_name + ".3dm")
            sidecar_path = paths.get("sidecar") or os.path.join(export_dir, bundle_name + ".sidecar.json")
            validation_path = paths.get("validation") or os.path.join(export_dir, bundle_name + ".validation.json")

            # Verify exported bundle belongs to the originating Revit document before importing.
            val_data = _read_json_file(validation_path)
            sidecar_data = _read_json_file(sidecar_path)
            val_key = (((val_data or {}).get("document") or {}).get("documentKey") or "").strip()
            sc_key = (((sidecar_data or {}).get("document") or {}).get("documentKey") or "").strip()
            if not val_data or not sidecar_data or val_key != expected_doc_key or sc_key != expected_doc_key:
                state["error_title"] = "RookBIM Provenance Guard"
                state["error_message"] = (
                    "Exported bundle documentKey does not match the originating Revit document "
                    "(the active Revit document changed before export ran); aborting Rhino import."
                )
                return

            # Verify target Rhino document serial before calling /import.
            rhino_doc_resp = http_json("GET", "/document", port=port)
            rhino_doc_data = (unwrap_data(rhino_doc_resp) or {}) if is_success(rhino_doc_resp) else {}
            live_rhino_sn = rhino_doc_data.get("documentSerialNumber")
            if not is_success(rhino_doc_resp) or live_rhino_sn != expected_rhino_sn:
                state["error_title"] = "RookBIM Provenance Guard"
                state["error_message"] = (
                    "Target Rhino document changed or closed before import (expected serial {0}, got {1}); "
                    "aborting Rhino import."
                ).format(expected_rhino_sn, live_rhino_sn)
                return

            import_payload = {
                "path": model3dm,
                "documentSerialNumber": expected_rhino_sn,
                "strictDocumentSerial": True,
            }
            if expected_host_gen_id:
                import_payload["expectedHostGenerationId"] = expected_host_gen_id

            import_resp = http_json(
                "POST",
                "/import",
                import_payload,
                port=port,
            )
            if not is_success(import_resp):
                state["error_title"] = "RookBIM Import"
                state["error_message"] = "Export succeeded, but Rhino import failed: {0}".format(
                    import_resp.get("message") or json.dumps(import_resp)
                )
                return

            import_data = unwrap_data(import_resp) or {}
            imported_ids = import_data.get("importedIds") or import_data.get("ids") or []

            try:
                save_last_bundle({
                    "preset": preset,
                    "model3dm": model3dm,
                    "sidecar": sidecar_path,
                    "validation": validation_path,
                    "bundleDirectory": export_dir,
                    "importedObjectCount": len(imported_ids),
                    "summary": data.get("summary"),
                    "updatedAt": System.DateTime.UtcNow.ToString("o"),
                })
            except Exception as exc:
                state["handoff_warning"] = "Could not save last_bundle.json: {0}".format(exc)

            state["exported_uids"] = _collect_exported_unique_ids(sidecar_path)
            state["imported_count"] = len(imported_ids)
            state["summary"] = data.get("summary") or {}
            state["ok"] = True
        except Exception as exc:
            state["error_message"] = "Unexpected RookBIM export error: {0}".format(exc)
        finally:
            ext_event.Raise()

    worker_thread = Thread(ThreadStart(_worker))
    worker_thread.IsBackground = True
    worker_thread.Start()
