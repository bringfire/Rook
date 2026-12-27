# Runs inside Rhino through rhino_execute. JOB is filled in by gh/__init__.py.
import clr, decimal, hashlib, json, math, time, traceback, scriptcontext
clr.AddReference("Grasshopper"); clr.AddReference("GH_IO")
import Grasshopper as G, GH_IO, Rhino, System
import Rhino.Geometry as rg
JOB = json.loads(r'''@@JOB@@''')
canvas = G.Instances.ActiveCanvas
d = canvas.Document if canvas is not None else None
L = G.Kernel.GH_RuntimeMessageLevel


def find(g):
    return d.FindObject(System.Guid(g), True)


def alive(ids):
    """Those still on the canvas. One that cannot be looked up counts as still there, and as doubtful."""
    def there(g):
        try: return find(g) is not None
        except Exception: OUT["doubt"] = True; return True
    return [g for g in ids if there(g)]


def tn(o):
    return o.GetType().Name


def f(x):
    """Four decimals, and at least six digits, so that small numbers are not shown as zero. Below 1e-10 it is noise."""
    x = float(x)
    return round(x, min(10, max(4, 5 - math.floor(math.log10(abs(x)))))) if abs(x) > 1e-10 and math.isfinite(x) else 0.0 if abs(x) <= 1e-10 else x


def exact(x):
    """For a closer look: twelve digits. What is left of a zero after a calculation is shown as zero."""
    x = float(x)
    return 0.0 if abs(x) < 1e-14 else float("%.12g" % x)


def cut(t, n):
    return t if len(t) <= n else "%s ... (%d characters in all)" % (t[:n], len(t))


def xyz(p):
    return [f(p.X), f(p.Y), f(p.Z)]


KIND = {"GH_Number": "number", "GH_Integer": "integer", "GH_Boolean": "true/false", "GH_String": "text", "GH_Point": "point", "GH_Vector": "vector",
        "GH_Plane": "plane", "GH_Interval": "domain", "GH_Interval2D": "2D domain", "GH_Line": "line", "GH_Circle": "circle", "GH_Arc": "arc",
        "GH_Rectangle": "rectangle", "GH_Curve": "curve", "GH_Brep": "brep", "GH_Surface": "surface", "GH_Box": "box", "GH_Mesh": "mesh",
        "GH_SubD": "subd", "GH_Transform": "transform", "GH_Matrix": "matrix", "GH_Colour": "colour", "GH_StructurePath": "path"}


def short(g):
    t = tn(g)
    v = g.Value
    if t in ("GH_Number", "GH_Integer"): return exact(v)
    if t == "GH_Boolean": return bool(v)
    if t in ("GH_Point", "GH_Vector"): return xyz(v)
    if t == "GH_Line": return [xyz(v.From), xyz(v.To)]
    if t == "GH_Plane": return {"origin": xyz(v.Origin), "normal": xyz(v.ZAxis)}
    if t == "GH_Interval": return [f(v.T0), f(v.T1)]
    if t == "GH_Circle": return {"centre": xyz(v.Center), "radius": f(v.Radius)}
    return None if t in GEO else cut(str(g), 80)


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
                solid = b.IsSolid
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
        if t in ("GH_Number", "GH_Integer"):
            v = [float(x.Value) for x in items]; r["range"] = rng(v)
            if r["range"][0] == r["range"][1]: r["range"] = [exact(min(v)), exact(max(v))]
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


def safely(p, deep):
    """One odd value must not hide everything else."""
    try: return output(p, deep)
    except Exception as e: return {"name": p.NickName, "count": p.VolatileData.DataCount, "branches": p.VolatileData.PathCount, "used": p.Recipients.Count, "unreadable": str(e)[:200]}


def read():
    R = {}
    for name, g in JOB["nodes"].items():
        o = find(g)
        if o is None:
            R[name] = {"missing": True}
            continue
        e = {}
        if hasattr(o, "RuntimeMessages"):
            m = [str(x) for x in o.RuntimeMessages(L.Warning)]
            if m: e["warnings"] = m
        if errors(o): e["errors"] = errors(o)
        if str(o.Phase) not in ("Computed", "Failed"): e["unsolved"] = True     # the document itself says finished, also after Esc
        if name in JOB["show"]:
            ps = list(o.Params.Output) if hasattr(o, "Params") else [o]
            e["outputs"] = [safely(p, name in JOB["deep"]) for p in ps]
        R[name] = e
    return R


class Stop(Exception):
    """Nothing was changed; the text says why."""


def ports(o):
    """Inputs and outputs. A slider, toggle or panel is its own input and output."""
    return (list(o.Params.Input), list(o.Params.Output)) if hasattr(o, "Params") else ([o], [o])


def owner(p):
    return p.Attributes.GetTopLevel.DocObject


def foreign(o, mine, from_mine):
    return {"mine": mine, "other": str(o.NickName or o.Name), "from_mine": from_mine}


def outside(ids):
    """Wires between these components and anything else on the canvas."""
    W = []
    for g in ids:
        o = find(g)
        if o is None: continue
        ins, outs = ports(o)
        for q in [q for p in ins for q in p.Sources]:
            if str(owner(q).InstanceGuid) not in ids: W.append(foreign(owner(q), g, False))
        for q in [q for p in outs for q in p.Recipients]:
            if str(owner(q).InstanceGuid) not in ids: W.append(foreign(owner(q), g, True))
    return W


def saved(D):
    """A fingerprint of these values as Grasshopper itself would save them: all of them, with their types and branches."""
    c = GH_IO.Serialization.GH_LooseChunk("data")
    if not D.Write(c): raise ValueError("Grasshopper could not save these values")
    return hashlib.sha1(bytes(bytearray(c.Serialize_Binary()))).hexdigest()


def shown(D):
    items = list(D.AllData(False)); n = D.PathCount
    return (", ".join("null" if x is None else cut(str(x), 60) for x in items[:10]) or "empty") + (" and %d more" % (len(items) - 10) if len(items) > 10 else "") + (" in %d branches" % n if n > 1 else "")


def state(ids):
    """Everything about these components that a user may have changed by hand, apart from their looks. None: it could not be read."""
    def how(p):
        on = [k for k in ("Reverse", "Simplify", "UseDegrees", "Invert", "Negate", "Reparameterize", "Unitize") if getattr(p, k, False)]
        x = getattr(p, "Expression", None)
        return " ".join([str(getattr(p, "DataMapping", "None"))] + on + (["Expression " + str(x)] if x else []))
    def own(p):
        D = getattr(p, "PersistentData", None)
        return {"data": None, "show": "empty"} if D is None else {"data": saved(D), "show": shown(D)}
    def source(q):
        o = owner(q)
        return [str(o.InstanceGuid), [str(p.InstanceGuid) for p in ports(o)[1]].index(str(q.InstanceGuid))]
    S = {}
    for g in ids:
        try:
            o = find(g)
            if o is None: continue
            ins, outs = ports(o); t = tn(o)
            s = {"locked": bool(getattr(o, "Locked", False)), "out": [how(p) for p in outs],
                 "in": [{"from": [source(q) for q in p.Sources], "how": how(p), **own(p)} for p in ins]}
            if t == "GH_NumberSlider": s["value"] = [format(decimal.Decimal(str(x)).normalize(), "f") for x in (o.Slider.Value, o.Slider.Minimum, o.Slider.Maximum)]
            elif t == "GH_BooleanToggle": s["value"] = bool(o.Value)
            elif t == "GH_Panel": s["value"] = [str(getattr(o, "UserText", "")), bool(o.Properties.Multiline)]
            S[g] = s
        except Exception: S[g] = None
    return S


def digest(S):
    bare = {g: s and {**s, "in": [{k: v for k, v in p.items() if k != "show"} for p in s["in"]]} for g, s in S.items()}
    return hashlib.sha1(json.dumps(bare, sort_keys=True).encode("utf-8")).hexdigest()


def lost():
    """Which of the user's changes the new components do not have, compared one by one and exactly. Whatever fails counts as lost."""
    same = JOB["same"]      # previous component -> the new one with its name, if it is of the same kind
    was, now = state([g for g, _ in JOB["keep"]]), state(list(JOB["nodes"].values())); L = []
    for n, (g, what) in enumerate(JOB["keep"]):
        try:
            a, b = was[g], now[same[g]]
            if a is None or b is None: raise ValueError("not readable")
            if what[0] == "value": ok = a["value"] == b["value"] if len(what) == 1 else a["value"][what[1]] == b["value"][what[1]]
            elif what[0] == "from": ok = [[same.get(s), i] for s, i in a["in"][what[1]]["from"]] == b["in"][what[1]]["from"]
            else:       # values set in the input itself: the same has to arrive at the new input
                p, q = ports(find(g))[0][what[1]], ports(find(same[g]))[0][what[1]]
                fixed = all(tn(owner(x)) == "GH_Panel" and not list(owner(x).Sources) and len(list(x.Recipients)) == 1 for x in q.Sources)
                ok = fixed and not list(p.Sources) and saved(p.PersistentData) == saved(q.VolatileData)
        except Exception: ok = False
        if not ok: L.append(n)
    return L


def reached(ids, own):
    """Components that are not ours and that would run again if these controls changed."""
    seen = set(ids); todo = list(ids); W = []
    while todo:
        g = todo.pop()
        for q in [q for p in ports(find(g))[1] for q in p.Recipients]:
            t = owner(q); k = str(t.InstanceGuid)
            if k not in own: W.append(foreign(t, g, True))
            elif k not in seen: seen.add(k); todo.append(k)
    return W


def present():
    """Whether every new component and wire is on this canvas now."""
    if any(find(g) is None for g in JOB["nodes"].values()): return False
    for a, i, b, j in JOB["wires"]:
        p = ports(find(a))[1][i].InstanceGuid
        if not any(q.InstanceGuid == p for q in ports(find(b))[0][j].Sources): return False
    return True


def errors(o):
    if o is None: return []
    m = [str(x) for x in o.RuntimeMessages(L.Error)] if hasattr(o, "RuntimeMessages") else []
    return m or (["the calculation failed, without a message"] if str(o.Phase) == "Failed" else [])


def remove(ids, title):
    """Take components off this canvas as one undo step. Returns those still there."""
    L = System.Collections.Generic.List[G.Kernel.IGH_DocumentObject]()
    for g in ids:
        o = find(g)
        if o is not None: L.Add(o)
    if len(list(L)):
        d.UndoUtil.RecordRemoveObjectEvent(title, L)
        for o in list(L):
            try: d.RemoveObject(o, False)
            except Exception: pass      # still there, and returned as such
    return alive(ids)       # must not fail: the components are gone, and whatever replaces them has to stay


def key(x):
    """A saved copy keeps the document id and every component id; the runtime id tells it apart."""
    return "%s/%s" % (x.DocumentID, x.RuntimeID)


def documents():
    """The active document first, then the other open ones. One that cannot be read is left out, and OUT says so."""
    L = []
    try: every = list(G.Instances.DocumentServer)
    except Exception: every = []; OUT["skipped"] = True
    for x in [canvas.Document if canvas is not None else None] + every:
        try:
            if x is not None and key(x) not in [k for k, _ in L]: L.append((key(x), x))
        except Exception: OUT["skipped"] = True
    return [x for _, x in L]


def undo(ids, late=False):
    """Take the parts of an unfinished build off again, only in the document they were made for. In any other they are the user's.

    late: some time has passed, so the user may have changed them. Then they stay, and only what is there is reported."""
    global d
    active = d; home = None; OUT["elsewhere"] = []
    for x in documents():
        d = x
        if key(x) == JOB["doc"]: home = x; continue
        try: n = sum(1 for g in ids if find(g) is not None)
        except Exception: continue      # not ours, whatever is wrong there
        if n: OUT["elsewhere"].append(n)
    try:
        if home is None: OUT["closed"] = not OUT.get("skipped"); return     # no "stay", so nothing is claimed
        d = home
        here = alive(ids)
        OUT["found"] = len(here)
        was = {}        # how those that stay were left. Not known if someone was at them already
        try:
            if here and not late and not outside(here):
                was = state(here)
                remove(here, "Rook: take off an unfinished build")
        finally:
            OUT["stay"] = alive(ids)
            OUT["state"] = {g: was[g] for g in OUT["stay"] if was.get(g)}
        OUT["leftover"] = len(alive(JOB.get("stray", [])))
    finally: d = active


def value(o):
    return o.Slider.Value if tn(o) == "GH_NumberSlider" else o.Value


def assign(o, v):
    if tn(o) == "GH_NumberSlider": o.SetSliderValue(v)
    else: o.Value = v
    o.ExpireSolution(False)


def solve_and_read():
    """Try the control values in JOB, solve, read, and always put the controls back."""
    tries = JOB.get("set", {})
    OUT["gone"] = [g for g in tries if find(g) is None]
    if OUT["gone"]: raise Stop("gone")
    OUT["reached"] = reached(list(tries), JOB["own"])
    if OUT["reached"]: raise Stop("reached")
    old = []; OUT["applied"] = {}; OUT["clipped"] = []
    try:
        for g, v in tries.items():
            o = find(g)
            old.append((g, value(o)))
            if tn(o) == "GH_NumberSlider":
                if v < float(str(o.Slider.Minimum)) or v > float(str(o.Slider.Maximum)): OUT["clipped"].append(g)
                assign(o, System.Decimal(float(v)))
                OUT["applied"][g] = float(str(value(o)))
            else:
                assign(o, v)
                OUT["applied"][g] = bool(value(o))
        d.NewSolution(False)
        OUT["nodes"] = read()
    finally:
        for g, v in old:
            try: assign(find(g), v)
            except Exception: pass      # reported below
        try:
            if old:
                d.NewSolution(False)
                OUT["after"] = {}       # the trial was read before this, so it says nothing about the definition as it is now
                for name, g in JOB["nodes"].items():
                    o = find(g)
                    e = ["gone"] if o is None else errors(o) or ([] if str(o.Phase) in ("Computed", "Failed") else ["not calculated, the solution was interrupted"])
                    if e: OUT["after"][name] = e
        finally:        # only now: running the components again could have moved a control
            OUT["not_restored"] = [g for g, v in old if find(g) is None or value(find(g)) != v]


OUT = {}
# How every build ended, kept in Rhino so that a lost answer can be asked for again. "waiting": its last step did not start yet.
# Parts are only ever removed by the script that decides it: the last step itself, or the one that stops it from starting.
RESULTS = scriptcontext.sticky.setdefault("rook_gh_results", {})
UNKNOWN = '{"stop": "unknown"}'
record = None
try:
    if time.time() > JOB["until"]: raise Stop("late")       # it waited in Rhino's queue, and nobody waits for it any more
    if "step" in JOB:
        if RESULTS.get(JOB["step"]) != "waiting": raise Stop("spent")      # it ran before, or was called off
        record = JOB["step"]; RESULTS[record] = UNKNOWN
    if "recall" in JOB:
        if RESULTS.get(JOB["recall"]) == "waiting":     # from here on it can never start
            record = JOB["recall"]; RESULTS[record] = UNKNOWN
            OUT["stop"] = "never ran"
            undo(list(JOB["nodes"].values()), late=True)
        else:
            OUT = json.loads(RESULTS.get(JOB["recall"], UNKNOWN))
            if OUT.get("stop") == "unknown":
                for d in documents():
                    if key(d) == JOB["doc"]: OUT["alive"] = alive(JOB["own"]); break
                if "alive" not in OUT and OUT.get("skipped"): raise RuntimeError("an open document could not be read")
        raise Stop(OUT.get("stop"))
    if "discard" in JOB:    # Rook made only some of the parts
        undo(JOB["discard"])
        raise Stop("discarded")
    if d is None: raise Stop("no document")
    OUT["doc"] = key(d)
    OUT["document_id"] = str(d.DocumentID)
    if JOB.get("doc") not in (None, OUT["doc"]): raise Stop("other document")
    OUT["paused"] = not (G.Kernel.GH_Document.EnableSolutions and d.Enabled)
    if "begin" in JOB: RESULTS[JOB["begin"]] = "waiting"
    if "strays" in JOB: OUT["own"] = alive(JOB["strays"].get(OUT["doc"], []))
    if "builds" in JOB:     # look before building: whose wires are at stake, and where is there room
        own = JOB["builds"].get(OUT["doc"], [])
        OUT["own"] = alive(own)
        OUT["outside"] = [] if JOB["beside"] else outside(own)
        OUT["state"] = {} if JOB["beside"] else state(own); OUT["digest"] = digest(OUT["state"])
        b = [(o.Attributes.Bounds.Bottom, str(o.InstanceGuid) in own) for o in d.Objects if o.Attributes is not None]
        OUT["bottom"] = max([float(y) for y, mine in b if not mine] or [None])       # below everything else, or below everything
        OUT["below"] = max([float(y) for y, _ in b] or [None])
    if JOB["nodes"] and OUT["paused"]: raise Stop("paused")
    if "retire" in JOB:     # finish a build. Nothing else can happen on the canvas until this script ends
        if not present(): raise Stop("incomplete")
        for g in JOB["lists"]: find(g).Properties.Multiline = False
        for g, s in JOB["sliders"].items():
            o = find(g).Slider
            o.Type = G.GUI.Base.GH_SliderAccuracy.Integer if s["integer"] else G.GUI.Base.GH_SliderAccuracy.Float
            o.DecimalPlaces = 0 if s["integer"] else s["places"]
            o.Minimum = System.Decimal(s["min"]); o.Maximum = System.Decimal(s["max"]); o.Value = System.Decimal(s["value"])
        for g in JOB["nodes"].values(): find(g).ExpireSolution(False)
    if JOB["nodes"]: solve_and_read()
    if "retire" in JOB:     # the previous build goes only now that the new one is there and has been solved
        if not present(): raise Stop("incomplete")
        OUT["outside"] = outside(JOB["retire"])
        if OUT["outside"]: raise Stop("outside")
        if JOB["retire"] and digest(state(JOB["retire"])) != JOB["digest"]: raise Stop("changed")
        if any(x.get("unsolved") for x in OUT["nodes"].values()): raise Stop("unsolved")
        if any(x.get("errors") for x in OUT["nodes"].values()):
            w = [find(g) for g in JOB["working"] if find(g) is not None]
            if w and not any(errors(o) for o in w): raise Stop("errors")
        OUT["lost"] = lost()
        if OUT["lost"]: raise Stop("lost")
        OUT["left"] = remove(JOB["retire"], "Rook: replace the previous build")
        OUT["state"] = state(list(JOB["nodes"].values()) + OUT["left"])     # to recognise later what the user changed
    OUT["leftover"] = len(OUT["left"] if "left" in OUT else alive(JOB.get("stray", [])))
    OUT["others"] = sum(1 for o in d.Objects if str(o.InstanceGuid) not in JOB["own"])
except Stop as e:
    if e.args[0]: OUT["stop"] = str(e)
except Exception:
    OUT["crash"] = traceback.format_exc()[-900:]
if "step" in JOB and record and "left" not in OUT:      # refused or failed: undone in the same go, so nothing can come between
    try: undo(list(JOB["nodes"].values()))
    except Exception: OUT["undo"] = traceback.format_exc()[-300:]
if record:
    for k in list(RESULTS)[:-20]:       # old results keep how it ended, but not the values
        if len(RESULTS[k]) > 2000:
            old = json.loads(RESULTS[k]); old.pop("nodes", None); RESULTS[k] = json.dumps(old)
    RESULTS[record] = json.dumps(OUT)
print("GHJSON" + json.dumps(OUT))
