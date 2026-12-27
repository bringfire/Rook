# Runs inside Rhino through rhino_execute. JOB is filled in by gh/__init__.py.
import clr, json, traceback
clr.AddReference("Grasshopper")
import Grasshopper as G, Rhino, System
import Rhino.Geometry as rg
JOB = json.loads(r'''@@JOB@@''')
canvas = G.Instances.ActiveCanvas
d = canvas.Document if canvas is not None else None
L = G.Kernel.GH_RuntimeMessageLevel


def find(g):
    return d.FindObject(System.Guid(g), True)


def tn(o):
    return o.GetType().Name


def f(x):
    x = round(float(x), 4)
    return 0.0 if x == 0 else x


def xyz(p):
    return [f(p.X), f(p.Y), f(p.Z)]


KIND = {"GH_Number": "number", "GH_Integer": "integer", "GH_Boolean": "true/false", "GH_String": "text", "GH_Point": "point", "GH_Vector": "vector",
        "GH_Plane": "plane", "GH_Interval": "domain", "GH_Interval2D": "2D domain", "GH_Line": "line", "GH_Circle": "circle", "GH_Arc": "arc",
        "GH_Rectangle": "rectangle", "GH_Curve": "curve", "GH_Brep": "brep", "GH_Surface": "surface", "GH_Box": "box", "GH_Mesh": "mesh",
        "GH_SubD": "subd", "GH_Transform": "transform", "GH_Matrix": "matrix", "GH_Colour": "colour", "GH_StructurePath": "path"}


def short(g):
    t = tn(g)
    v = g.Value
    if t in ("GH_Number", "GH_Integer"): return f(v)
    if t == "GH_Boolean": return bool(v)
    if t in ("GH_Point", "GH_Vector"): return xyz(v)
    if t == "GH_Line": return [xyz(v.From), xyz(v.To)]
    if t == "GH_Plane": return {"origin": xyz(v.Origin), "normal": xyz(v.ZAxis)}
    if t == "GH_Interval": return [f(v.T0), f(v.T1)]
    if t == "GH_Circle": return {"centre": xyz(v.Center), "radius": f(v.Radius)}
    return None if t in GEO else str(g)[:80]


def as_curve(g):
    t = tn(g)
    v = g.Value
    if t == "GH_Curve": return v
    if t == "GH_Line": return rg.LineCurve(v)
    if t in ("GH_Circle", "GH_Arc", "GH_Rectangle"): return v.ToNurbsCurve()


GEO = ("GH_Curve", "GH_Line", "GH_Circle", "GH_Arc", "GH_Rectangle", "GH_Brep", "GH_Surface", "GH_Box", "GH_Mesh", "GH_SubD")


def rng(v):
    return [f(min(v)), f(max(v))]


def output(p, deep):
    r = {"name": p.NickName, "count": p.VolatileData.DataCount, "branches": p.VolatileData.PathCount, "used": p.Recipients.Count}
    items = []
    nulls = 0
    for x in p.VolatileData.AllData(False):
        if x is None or not x.IsValid: nulls += 1
        else: items.append(x)
    if nulls: r["empty_or_invalid"] = nulls
    if p.VolatileData.PathCount > 1:
        r["per_branch"] = rng([p.VolatileData.get_Branch(i).Count for i in range(p.VolatileData.PathCount)])
    if not items: return r
    types = sorted(set(tn(x) for x in items))
    r["type"] = "/".join(KIND.get(t, t.replace("GH_", "")) for t in types)
    geo = [x for x in items if tn(x) in GEO]
    if geo:
        bb = rg.BoundingBox.Empty
        for x in geo: bb.Union(x.Boundingbox)
        r["box"] = [xyz(bb.Min), xyz(bb.Max)]
        cs = [as_curve(x) for x in geo]
        cs = [c for c in cs if c is not None]
        if cs:      # counts cover everything; slow measurements stop early and say so
            r["length"] = rng([c.GetLength() for c in cs[:300]])
            if len(cs) > 300: r["length_of"] = [300, len(cs)]
            r["closed"] = "%d of %d" % (sum(1 for c in cs if c.IsClosed), len(cs))
        sol = [x for x in geo if tn(x) in ("GH_Brep", "GH_Surface", "GH_Box", "GH_Mesh")]
        if sol:
            A = []; V = []; S = 0
            for i, x in enumerate(sol):
                t = tn(x)
                b = x.Value if t != "GH_Box" else x.Value.ToBrep()
                solid = b.IsClosed if t == "GH_Mesh" else b.IsSolid
                S += 1 if solid else 0
                if i >= 80: continue
                m = rg.AreaMassProperties.Compute(b)
                if m: A.append(m.Area)
                if solid:
                    m = rg.VolumeMassProperties.Compute(b)
                    if m: V.append(abs(m.Volume))
            if len(sol) > 80: r["mass_of"] = [80, len(sol)]
            r["closed_solids"] = "%d of %d" % (S, len(sol))
            if A: r["area"] = rng(A)
            if V: r["volume"] = rng(V)
    else:
        t = tn(items[0])
        if t in ("GH_Number", "GH_Integer"): r["range"] = rng([x.Value for x in items])
        if t == "GH_Point":
            bb = rg.BoundingBox([x.Value for x in items])
            r["box"] = [xyz(bb.Min), xyz(bb.Max)]
    if deep:
        T = []
        for i in range(min(6, p.VolatileData.PathCount)):
            b = p.VolatileData.get_Branch(i)
            T.append([None if x is None else KIND.get(tn(x), tn(x)) if short(x) is None else short(x) for x in list(b)[:12]] + (["... %d in all" % b.Count] if b.Count > 12 else []))
        r["values"] = T
    else:
        v = [short(x) for x in items[:3]] + ([short(items[-1])] if len(items) > 3 else [])
        if any(x is not None for x in v): r["first_and_last"] = v
    return r


def read():
    R = {}
    for name, g in JOB["nodes"].items():
        o = find(g)
        if o is None:
            R[name] = {"missing": True}
            continue
        e = {}
        if hasattr(o, "RuntimeMessages"):
            for k, l in (("errors", L.Error), ("warnings", L.Warning)):
                m = [str(x) for x in o.RuntimeMessages(l)]
                if m: e[k] = m
        if name in JOB["show"]:
            ps = list(o.Params.Output) if hasattr(o, "Params") else [o]
            e["outputs"] = [output(p, name in JOB["deep"]) for p in ps]
        R[name] = e
    return R


class Stop(Exception):
    """Nothing was changed; the text says why."""


def outside(ids):
    """Wires between these components and anything else on the canvas."""
    own = set(ids); W = []
    for g in ids:
        o = find(g)
        if o is None: continue
        ins, outs = (o.Params.Input, o.Params.Output) if hasattr(o, "Params") else ([o], [o])
        for ps, side in ((ins, "Sources"), (outs, "Recipients")):
            for p in ps:
                for q in getattr(p, side):
                    t = q.Attributes.GetTopLevel.DocObject
                    if str(t.InstanceGuid) not in own: W.append({"mine": g, "other": str(t.NickName or t.Name), "from_mine": side == "Recipients"})
    return W


def remove(ids):
    """Take components off the canvas as one undo step. Returns those still there."""
    L = System.Collections.Generic.List[G.Kernel.IGH_DocumentObject]()
    for g in ids:
        o = find(g)
        if o is not None: L.Add(o)
    if len(list(L)):
        d.UndoUtil.RecordRemoveObjectEvent("Rook: replace the previous build", L)
        for o in list(L): d.RemoveObject(o, False)
    return [g for g in ids if find(g) is not None]


def value(o):
    return o.Slider.Value if tn(o) == "GH_NumberSlider" else o.Value


def assign(o, v):
    if tn(o) == "GH_NumberSlider": o.SetSliderValue(v)
    else: o.Value = v
    o.ExpireSolution(False)


def solve_and_read():
    """Try the control values in JOB, solve, read, and always put the controls back."""
    want = []
    for g, v in JOB.get("set", {}).items():
        o = find(g)
        if o is None: OUT.setdefault("gone", []).append(g)
        else: want.append((g, o, v))
    if OUT.get("gone"): raise Stop("gone")
    old = []
    try:
        for g, o, v in want:
            old.append((g, o, value(o)))
            if tn(o) == "GH_NumberSlider":
                if v < float(str(o.Slider.Minimum)) or v > float(str(o.Slider.Maximum)): OUT.setdefault("clipped", []).append(g)
                assign(o, System.Decimal(float(v)))
            else: assign(o, bool(v))
        if JOB.get("fresh"):    # only our own components, and what is wired to them
            for g in JOB["nodes"].values():
                o = find(g)
                if o is not None: o.ExpireSolution(False)
        d.NewSolution(False)
        OUT["nodes"] = read()
        OUT["canvas_objects"] = d.ObjectCount
    finally:
        OUT["not_restored"] = []
        for g, o, v in old:
            try:
                assign(o, v)
                ok = value(o) == v
            except Exception: ok = False
            if not ok: OUT["not_restored"].append(g)
        if old: d.NewSolution(False)


OUT = {}
try:
    if d is None: raise Stop("no document")
    # A saved copy keeps the document id and every component id; the runtime id tells it apart.
    OUT["doc"] = "%s/%s" % (d.DocumentID, d.RuntimeID)
    OUT["document_id"] = str(d.DocumentID)
    if JOB.get("doc") not in (None, OUT["doc"]): raise Stop("other document")
    OUT["paused"] = not (G.Kernel.GH_Document.EnableSolutions and d.Enabled)
    if "builds" in JOB:     # look before building: whose wires are at stake, and where is there room
        own = JOB["builds"].get(OUT["doc"], [])
        OUT["outside"] = outside(own)
        b = [o.Attributes.Bounds.Bottom for o in d.Objects if o.Attributes is not None and str(o.InstanceGuid) not in own]
        OUT["bottom"] = float(max(b)) if b else None
    if JOB.get("remove"):
        OUT["outside"] = outside(JOB["remove"])
        if OUT["outside"]: raise Stop("outside")
        OUT["left"] = remove(JOB["remove"])
    for g in JOB.get("lists", []):
        o = find(g)
        o.Properties.Multiline = False
        o.ExpireSolution(False)
    for g, s in JOB.get("sliders", {}).items():
        o = find(g).Slider
        o.Type = G.GUI.Base.GH_SliderAccuracy.Integer if s["integer"] else G.GUI.Base.GH_SliderAccuracy.Float
        o.DecimalPlaces = 0 if s["integer"] else 3
        o.Minimum = System.Decimal(s["min"]); o.Maximum = System.Decimal(s["max"]); o.Value = System.Decimal(s["value"])
    if JOB["nodes"]:
        if OUT["paused"]: raise Stop("paused")
        solve_and_read()
except Stop as e:
    OUT["stop"] = str(e)
except Exception:
    OUT["crash"] = traceback.format_exc()[-900:]
print("GHJSON" + json.dumps(OUT))
