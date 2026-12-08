# Step 2 — run INSIDE a Rhino process through rhino_execute. Reports the process it runs in and what that process holds.
# Set these three before exec()ing this file:  S2_OUT (file to write), S2_NAMES (object names to look for), S2_GH (dict or None:
# {"slider": instance id, "panel": instance id}).
import json, os, System
import Rhino

_doc = Rhino.RhinoDoc.ActiveDoc
_res = {
    "inside_process_id": System.Diagnostics.Process.GetCurrentProcess().Id,
    "rhino_exe_version": str(Rhino.RhinoApp.ExeVersion) + "." + str(Rhino.RhinoApp.ExeServiceRelease),
    "rhino_build": str(Rhino.RhinoApp.Version),
    "dotnet": str(System.Environment.Version),
    "objects": {},
    "plugins": {},
}
for _n in S2_NAMES:
    _found = [o for o in _doc.Objects if o.Attributes.Name == _n]
    _res["objects"][_n] = [{"id": str(o.Id), "type": o.Geometry.GetType().Name} for o in _found]
for _label, _id in (("RookNative", "a38e0e8f-e06e-40d2-a6bd-7edbc2cb1906"), ("Rook", "b7e4a8c9-1f62-4c7e-9a2b-5d4e8f1c3a7b")):
    _g = System.Guid(_id)
    _info = Rhino.PlugIns.PlugIn.GetPlugInInfo(_g)
    _res["plugins"][_label] = {"loaded": bool(_info.IsLoaded) if _info else None, "file": _info.FileName if _info else None,
                               "path_from_id": Rhino.PlugIns.PlugIn.PathFromId(_g)}
if S2_GH:
    import clr
    clr.AddReference("Grasshopper")
    import Grasshopper
    _gd = Grasshopper.Instances.ActiveCanvas.Document if Grasshopper.Instances.ActiveCanvas else None
    if _gd is None and Grasshopper.Instances.DocumentServer.DocumentCount:
        _gd = Grasshopper.Instances.DocumentServer[0]
    _gh = {"document": _gd is not None}
    if _gd is not None:
        _s = _gd.FindObject(System.Guid(S2_GH["slider"]), True)
        _p = _gd.FindObject(System.Guid(S2_GH["panel"]), True)
        _gh["slider_found"], _gh["panel_found"] = _s is not None, _p is not None
        if _s is not None and _p is not None:
            _gh["slider_value"] = float(str(_s.CurrentValue))
            _gh["wired"] = any(src.InstanceGuid == _s.InstanceGuid for src in _p.Sources)
            _gh["panel_shows"] = [str(x) for x in _p.VolatileData.AllData(True)]
    _res["grasshopper1"] = _gh
with open(S2_OUT, "w") as _f:
    json.dump(_res, _f, indent=1)
print(json.dumps(_res))
