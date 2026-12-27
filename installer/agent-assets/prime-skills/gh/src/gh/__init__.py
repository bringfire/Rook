"""Grasshopper by name: ports(), build(), check(). See SKILL.md."""
from __future__ import annotations

import ast
import difflib
import json
import math
import re
from pathlib import Path

__all__ = ["ports", "build", "check"]
_SCRIPT = (Path(__file__).parent / "inrhino.py").read_text(encoding="utf-8")
_STD = ("Maths", "Sets", "Vector", "Curve", "Surface", "Mesh", "Intersect", "Transform", "Display")
_PREFER = {"rotate": "Euclidean", "square": "Polynomials", "addition": "Operators", "subtraction": "Operators"}
_ALIAS = {"sin": "sine", "cos": "cosine", "tan": "tangent", "sqrt": "squareroot", "abs": "absolute", "min": "minimum", "max": "maximum", "round": "round",
          "floor": "round", "ceil": "round", "degrees": "degrees", "radians": "radians", "atan": "arctangent", "graft": "grafttree", "flatten": "flattentree"}
_LIST = """
import clr, json
clr.AddReference("Grasshopper")
import Grasshopper as G
out = []
for p in G.Instances.ComponentServer.ObjectProxies:
    try:
        if p.Obsolete or "hidden" in str(p.Exposure): continue
        d = (p.Desc.Description or "").strip().split("\\n")[0][:140]
        out.append(dict(name=p.Desc.Name, category=p.Desc.Category, subCategory=p.Desc.SubCategory, guid=str(p.Guid), description=d))
    except Exception: pass
print("GHJSON" + json.dumps(out))
"""
_PORTS = """
import clr, json, System
clr.AddReference("Grasshopper")
import Grasshopper as G
def default(p):
    try:
        L = list(p.PersistentData.AllData(True))
        return str(L[0])[:40] if len(L) == 1 else None
    except Exception: return None
def one(p):
    return dict(name=p.Name, nickName=p.NickName, typeName=p.TypeName, access=str(p.Access), optional=bool(p.Optional), default=default(p))
out = {}
for g in %s:
    try:
        o = G.Instances.ComponentServer.EmitObject(System.Guid(g))
        if hasattr(o, "Params"): out[g] = dict(i=[one(p) for p in o.Params.Input], o=[one(p) for p in o.Params.Output])
        else:
            q = dict(name=o.Name, nickName=o.NickName, typeName=o.Name, access="tree", optional=True, default=None)
            out[g] = dict(i=[q], o=[q])      # a plain container: one way in, one way out
    except Exception as e: out[g] = dict(error=str(e)[:200])
print("GHJSON" + json.dumps(out))
"""
_caller = None      # tests can replace this
_lib = None         # callable name -> library entry
_info: dict = {}    # guid -> ports
_need_doc = False
_builds: dict = {}  # open document -> what build() put there: ids, graph, and stray (ids it could not take off again)


class Report(str):
    """Text that shows itself without quotes when it is the last line of a cell."""
    def __repr__(self): return str(self)


class ProgramError(Exception): pass


# ---------------------------------------------------------------- talking to Rook
async def _raw(name, args):
    try:
        if _caller: r = await _caller(name, args)
        else:
            from rlm import mcp
            r = await mcp.call_tool("rook", name, args)
    except Exception as e: r = str(e)       # Rook puts the details of a failure, also of a partial one, in this text
    if isinstance(r, str):
        m = re.search(r"\{.*\}", r, re.S)
        try: r = json.loads(m.group(0)) if m else {"error": r}
        except ValueError: r = {"error": r}
    return r


async def _call(name, args=None, document_id=None):
    """document_id: for a change, the document it was planned for. Rook refuses if another one is active by then."""
    global _need_doc
    args = dict(args or {})
    for _ in range(2):
        if document_id and _need_doc: args["expectedGhDocumentId"] = document_id
        r = await _raw(name, args)
        if document_id and not _need_doc and "gh_target_required" in json.dumps(r):
            _need_doc = True
            continue
        break
    return r["data"] if isinstance(r, dict) and r.get("success") and isinstance(r.get("data"), dict) else r


async def _rhino(job):
    code = _SCRIPT.replace("@@JOB@@", json.dumps({"nodes": {}, "show": [], "deep": [], **job}).replace("'", "\\u0027"))
    r = await _call("rhino_execute", {"code": code})
    m = re.search(r"GHJSON(\{.*\})", (r.get("output") or "") if isinstance(r, dict) else "")
    return json.loads(m.group(1)) if m else {"crash": json.dumps(r)[:600]}


# ---------------------------------------------------------------- component names and ports
def _key(s): return re.sub(r"[^a-z0-9]", "", s.replace("²", "2").lower())
def _camel(s): return re.sub(r"[^A-Za-z0-9]", "", "".join(w[:1].upper() + w[1:] for w in re.split(r"[^A-Za-z0-9²]+", s)).replace("²", "2"))


async def _library():
    global _lib
    if _lib is None:
        r = await _call("rhino_execute", {"code": _LIST})
        m = re.search(r"GHJSON(\[.*\])", (r.get("output") or "") if isinstance(r, dict) else "")
        if not m: raise RuntimeError("Rook could not list the components. Is Grasshopper open? " + json.dumps(r)[:300])
        groups: dict = {}
        for c in json.loads(m.group(1)): groups.setdefault(_key(c["name"]), []).append(c)
        lib = {}
        def rank(c):
            cat, sub = c["category"], c.get("subCategory") or ""
            return (0 if _PREFER.get(_key(c["name"])) == sub else 1, 0 if cat in _STD else 1 if cat == "Params" else 2)
        for g in groups.values():
            g.sort(key=rank)
            for i, c in enumerate(g):
                n = base = _camel(c["name"]) or "Component"
                if i:
                    n = f"{base}_{_camel(c['category'])}"
                    j = 2
                    while _key(n) in lib: n = f"{base}_{_camel(c['category'])}{j}"; j += 1
                lib[_key(n)] = {**c, "call": n}
        for a, b in _ALIAS.items():
            if b in lib and (a not in lib or lib[a]["category"] not in _STD): lib[a] = lib[b]
        _lib = lib
    return _lib


def _near(name, lib, n=6):
    k = _key(name)
    std = {x for x in lib if lib[x]["category"] in _STD}
    words = [_key(w) for w in re.findall(r"[A-Z]?[a-z]+|\d+", name) if len(w) > 3]
    size = lambda x: (x not in std, abs(len(x) - len(k)))
    out = sorted((x for x in lib if len(k) > 2 and k in x), key=size)[:3]
    out += difflib.get_close_matches(k, sorted(std), 3, .75) or difflib.get_close_matches(k, lib, 2, .75)
    out += sorted((x for x in std if any(w in x for w in words)), key=lambda x: (-sum(w in x for w in words), len(x)))[:4]
    text = lambda x: sum(w in lib[x]["description"].lower() for w in words)
    out += sorted((x for x in std if text(x)), key=lambda x: (-text(x), len(x)))[:3]
    seen, res = set(), []
    for x in out:
        if lib[x]["guid"] not in seen: seen.add(lib[x]["guid"]); res.append(lib[x])
    return res[:n]


async def _load(entries):
    want = [e["guid"] for e in entries if e["guid"] not in _info]
    if not want: return
    r = await _call("rhino_execute", {"code": _PORTS % json.dumps(want)})
    m = re.search(r"GHJSON(\{.*\})", (r.get("output") or "") if isinstance(r, dict) else "")
    if not m: raise RuntimeError("Rook could not read the ports: " + json.dumps(r)[:300])
    for g, x in json.loads(m.group(1)).items():
        if "error" not in x: _info[g] = x


def _pname(p, all_):
    n = p["nickName"] or p["name"]
    return n if re.fullmatch(r"[A-Za-z_]\w*", n) and [q["nickName"] for q in all_].count(n) == 1 else None


def _names(ps, kind):
    """The name to write for each port. Odd symbols (>, =) get their position: O0, O1."""
    return [_pname(p, ps) or f"{kind}{i}" for i, p in enumerate(ps)]


def _line(e):
    x = _info.get(e["guid"])
    if not x: return f"{e['call']}: ports could not be read"
    t = {"Number": "number", "Integer": "whole number", "Boolean": "true/false", "Generic Data": "anything", "Text": "text", "Point": "point", "Vector": "vector",
         "Plane": "plane", "Curve": "curve", "Domain": "domain"}
    def one(p, n, out):
        a = {"list": " LIST", "tree": " TREE"}.get(p["access"], "")
        d = "" if p["name"].lower() == n.lower() else f" '{p['name']}'"
        return f"{n}{d}: {t.get(p['typeName'], p['typeName'].lower())}{a}{(' = ' + p['default'] if p['default'] else ' (optional)' if p['optional'] else '') if not out else ''}"
    i = ", ".join(one(p, n, 0) for p, n in zip(x["i"], _names(x["i"], "I"))) or "no inputs"
    o = ", ".join(one(p, n, 1) for p, n in zip(x["o"], _names(x["o"], "O"))) or "one output"
    return f"{e['call']}({i})\n    -> {o}\n    {e['description'].splitlines()[0] if e['description'] else ''} [{e['category']} / {e.get('subCategory')}]"


async def ports(*names):
    """Exact inputs and outputs of components, by name. Wrong names give the closest real ones."""
    names = [n for x in names for n in (x if isinstance(x, (list, tuple, set)) else [x])]
    lib = await _library()
    hit, miss = {}, {}
    for n in names:
        k = _key(str(n))
        if k == "slider" or k == "numberslider": continue
        if k in lib:
            also = [e for e in lib.values() if e["guid"] != lib[k]["guid"] and _key(e["name"]) == _key(lib[k]["name"])]
            for x in [lib[k]] + [e for e in also if e["category"] in _STD]: hit[x["call"]] = x
        else: miss[n] = _near(str(n), lib)
    await _load(hit.values())
    out = [_line(e) for e in hit.values()]
    if any(_key(str(n)) in ("slider", "numberslider") for n in names):
        out.append("Slider(value, min, max)\n    a control; whole numbers give a whole-number slider, 2.0 gives a decimal one. Toggle(True) gives an on/off control")
    for n, c in miss.items():
        out.append(f"NO COMPONENT CALLED {n!r}. Closest: " + ("; ".join(f"{e['call']} ({e['description'].splitlines()[0][:70] if e['description'] else ''})" for e in c) or "nothing similar"))
    return Report("\n".join(out))


# ---------------------------------------------------------------- text program -> graph
_BIN = {ast.Add: "Addition", ast.Sub: "Subtraction", ast.Mult: "Multiplication", ast.Div: "Division", ast.Pow: "Power", ast.Mod: "Modulus", ast.FloorDiv: "IntegerDivision"}
_CMP = {ast.Gt: ("LargerThan", 0), ast.GtE: ("LargerThan", 1), ast.Lt: ("SmallerThan", 0), ast.LtE: ("SmallerThan", 1), ast.Eq: ("Equality", 0), ast.NotEq: ("Equality", 1)}
_MATH = {n: getattr(math, n) for n in ("pi", "e", "tau", "sqrt", "sin", "cos", "tan", "radians", "degrees", "atan", "floor", "ceil")} | {"abs": abs, "min": min, "max": max, "round": round, "true": True, "false": False}


class _Graph:
    def __init__(self): self.nodes = {}; self.wires = []; self.problems = []; self.picked = set()

    def add(self, name, **k):
        n, j = name, 2
        while n in self.nodes: n = f"{name}_{j}"; j += 1
        self.nodes[n] = k
        return n


def _const(e, taken=()):
    """Value of an expression made only of numbers, else None. taken: names the program defines itself."""
    for x in ast.walk(e):
        if isinstance(x, ast.Name) and (x.id not in _MATH or x.id in taken): return None
        if isinstance(x, ast.Attribute) and not (isinstance(x.value, ast.Name) and x.value.id == "math"): return None
        if not isinstance(x, (ast.Constant, ast.Name, ast.Attribute, ast.BinOp, ast.UnaryOp, ast.Call, ast.Tuple, ast.operator, ast.unaryop, ast.expr_context)): return None
    try: return eval(compile(ast.Expression(e), "", "eval"), {"__builtins__": {}, "math": math, **_MATH})
    except Exception: return None


def _text(v, port=None):
    if port and port["typeName"] == "Boolean" and isinstance(v, (int, float)): v = bool(v)
    if isinstance(v, bool): return str(v)
    if isinstance(v, tuple): return "{" + ",".join(_text(x) for x in (list(v) + [0, 0])[:max(3, len(v))]) + "}"
    if isinstance(v, float): return repr(round(v, 10)) if v != int(v) or abs(v) > 1e15 else str(int(v))
    return str(v)


def _merge(tree):
    """Merge takes two inputs here; Merge(a, b, c) becomes Merge(Merge(a, b), c)."""
    class M(ast.NodeTransformer):
        def visit_Call(self, n):
            self.generic_visit(n)
            if isinstance(n.func, ast.Name) and _key(n.func.id) == "merge":
                a = n.args + [k.value for k in n.keywords]
                if len(a) > 2:
                    c = a[0]
                    for x in a[1:]: c = ast.copy_location(ast.Call(ast.copy_location(ast.Name("Merge", ast.Load()), n), [c, x], []), n)
                    return c
            return n
    return M().visit(tree)


def _names_used(tree):
    out = {c.func.id for c in ast.walk(tree) if isinstance(c, ast.Call) and isinstance(c.func, ast.Name)}
    for x in ast.walk(tree):
        if isinstance(x, ast.BinOp) and type(x.op) in _BIN: out.add(_BIN[type(x.op)])
        if isinstance(x, ast.Compare) and type(x.ops[0]) in _CMP: out.add(_CMP[type(x.ops[0])][0])
        if isinstance(x, ast.UnaryOp): out.add("Negative")
        if isinstance(x, ast.Tuple): out.add("ConstructPoint")
        if isinstance(x, ast.Subscript): out.add("ListItem")
    return out


def _compile(tree, lib):
    g = _Graph(); env = {}
    taken = {t.id for a in tree.body if isinstance(a, ast.Assign) for t in a.targets if isinstance(t, ast.Name)}

    def bad(node, msg):
        m = f"line {node.lineno}: {msg}"
        if m not in g.problems: g.problems.append(m)
        return ("bad", None)

    def port(node, entry, kind, name):
        ps = _info.get(entry["guid"], {"i": [], "o": []})["i" if kind == "I" else "o"]
        L = _names(ps, kind)
        if name in L: return L.index(name)
        for f in (lambda p: p["nickName"] == name, lambda p: _key(p["name"]) == _key(name), lambda p: p["nickName"].lower() == name.lower()):
            h = [i for i, p in enumerate(ps) if f(p)]
            if len(h) == 1: return h[0]
        m = re.fullmatch(kind + r"(\d+)", name)
        if m and int(m.group(1)) < len(ps): return int(m.group(1))
        bad(node, f"{entry['call']} has no {'input' if kind == 'I' else 'output'} {name!r}. It has: {', '.join(L) or 'none'}")

    def feed(node, target, idx, v, p):
        """Connect a value to an input. Constants become a panel of their own."""
        kind, x = v
        if kind == "bad": return
        if kind == "out": g.wires.append((x[0], x[1], target, idx)); return
        if kind == "list":
            consts = [y for y in x if y[0] == "const"]
            if len(consts) == len(x): feed(node, target, idx, ("const", [y[1] for y in x]), p)
            else:
                for y in x: feed(node, target, idx, y, p)
            return
        if x is None: return
        t = "\n".join(_text(y, p) for y in x) if isinstance(x, list) else _text(x, p)
        n = g.add(f"{target}_{(p or {}).get('nickName') or idx}_value", kind="panel", text=t, items=isinstance(x, list), of=target)
        g.wires.append((n, 0, target, idx))

    def comp(node, name, args, label):
        e = lib.get(_key(name))
        if not e: return bad(node, f"no component called {name!r}. Closest: {', '.join(c['call'] for c in _near(name, lib)) or 'none'}")
        n = g.add(label or name.lower(), kind="comp", entry=e)
        ps = _info.get(e["guid"], {"i": []})["i"]
        for i, (k, v) in enumerate(args):
            idx = i if k is None else port(node, e, "I", k)
            if idx is None: continue
            if idx >= len(ps): bad(node, f"{e['call']} takes {len(ps)} inputs: {', '.join(_names(ps, 'I'))}"); continue
            feed(node, n, idx, v, ps[idx])
        return ("out", (n, 0))

    def ev(e, label=None):
        c = None if label and isinstance(e, ast.Tuple) else _const(e, taken)     # p = (1, 2, 3) is a component
        if c is not None: return ("const", c)
        if isinstance(e, ast.Constant): return ("const", e.value)
        if isinstance(e, ast.Name): return env.get(e.id) or bad(e, f"{e.id!r} is used before it is defined")
        if isinstance(e, ast.List): return ("list", [ev(x) for x in e.elts])
        if isinstance(e, ast.Tuple):
            if len(e.elts) not in (2, 3): return bad(e, "a point or vector needs 2 or 3 numbers")
            return comp(e, "ConstructPoint", [(None, ev(x)) for x in e.elts], label)
        if isinstance(e, ast.Attribute):
            b = ev(e.value)
            if b[0] != "out": return b if b[0] == "bad" else bad(e, f"{ast.unparse(e.value)} has no outputs")
            nd = g.nodes[b[1][0]]
            if nd["kind"] != "comp": return b
            i = port(e, nd["entry"], "O", e.attr)
            return ("bad", None) if i is None else ("out", (b[1][0], i))
        if isinstance(e, ast.Subscript) and not isinstance(e.slice, ast.Slice): return comp(e, "ListItem", [(None, ev(e.value)), (None, ev(e.slice))], label)
        if isinstance(e, ast.UnaryOp) and isinstance(e.op, ast.USub): return comp(e, "Negative", [(None, ev(e.operand))], label)
        if isinstance(e, ast.BinOp) and type(e.op) in _BIN: return comp(e, _BIN[type(e.op)], [(None, ev(e.left)), (None, ev(e.right))], label)
        if isinstance(e, ast.Compare) and len(e.ops) == 1 and type(e.ops[0]) in _CMP:
            n, i = _CMP[type(e.ops[0])]
            r = comp(e, n, [(None, ev(e.left)), (None, ev(e.comparators[0]))], label)
            return r if r[0] == "bad" else ("out", (r[1][0], i))
        if isinstance(e, ast.Call) and isinstance(e.func, ast.Name):
            k = _key(e.func.id)
            if k in ("slider", "numberslider"):
                a = {n: _const(x, taken) for n, x in zip(("value", "min", "max"), e.args)} | {x.arg: (x.value.value if isinstance(x.value, ast.Constant) else _const(x.value, taken)) for x in e.keywords}
                if any(not isinstance(a.get(n), (int, float)) for n in ("value", "min", "max")): return bad(e, "write a slider as Slider(value, min, max) with plain numbers")
                if not a["min"] <= a["value"] <= a["max"]: return bad(e, f"slider value {a['value']} is outside {a['min']} to {a['max']}")
                whole = all(isinstance(a[n], int) for n in ("value", "min", "max"))
                return ("out", (g.add(label or "slider", kind="slider", integer=whole, nick=str(a.get("name") or label or "Slider"), **{n: a[n] for n in ("value", "min", "max")}), 0))
            if k in ("toggle", "booleantoggle"):
                v = _const(e.args[0], taken) if e.args else True
                return ("out", (g.add(label or "toggle", kind="toggle", value=bool(v)), 0))
            if k == "panel":
                n = g.add(label or "panel", kind="panel", text=_text(_const(e.args[0], taken) if _const(e.args[0], taken) is not None else getattr(e.args[0], "value", "")) if e.args else "", items=False, of=None)
                return ("out", (n, 0))
            return comp(e, e.func.id, [(None, ev(x)) for x in e.args] + [(x.arg, ev(x.value)) for x in e.keywords], label)
        return bad(e, f"only component calls, names, numbers, text, lists and + - * / ** % comparisons are allowed, not {ast.unparse(e)[:70]!r}. To repeat something, feed a list (for example from Series) into one component instead of looping")

    for s in tree.body:
        if isinstance(s, ast.Assign) and len(s.targets) == 1 and isinstance(s.targets[0], ast.Name): env[s.targets[0].id] = ev(s.value, s.targets[0].id)
        elif isinstance(s, (ast.Import, ast.ImportFrom)) or isinstance(s, ast.Expr) and isinstance(s.value, ast.Constant): pass
        elif isinstance(s, ast.Expr): ev(s.value)
        else: bad(s, f"only lines like name = Component(...) are allowed, not {ast.unparse(s).splitlines()[0][:70]!r}. To repeat something, feed a list (for example from Series) into one component instead of looping")
    g.picked = {v[1] for v in env.values() if v[0] == "out"}     # the outputs the program gave a name
    return g


def _layout(g, top=60):
    src = {}
    for a, _, b, _ in g.wires: src.setdefault(b, []).append(a)
    depth = {}
    def dep(n):
        if n not in depth: depth[n] = 0; depth[n] = max((dep(x) + 1 for x in src.get(n, [])), default=0)
        return depth[n]
    for n in g.nodes: dep(n)
    for n, x in g.nodes.items():
        if x["kind"] == "panel" and x.get("of"): depth[n] = max(0, depth[x["of"]] - 1)
    y, pos = {}, {}
    for n, x in g.nodes.items():
        c = depth[n]
        p = _info.get(x["entry"]["guid"], {"i": [], "o": []}) if x["kind"] == "comp" else None
        h = max(len(p["i"]), len(p["o"]), 1) * 22 + 34 if p else 36 if x["kind"] == "slider" else 40 + 16 * x.get("text", "").count("\n")
        pos[n] = [60 + 230 * c, top + y.get(c, 0)]
        y[c] = y.get(c, 0) + h
    return pos


# ---------------------------------------------------------------- build and check
async def build(program):
    """Build a whole definition from a text program, replacing the one this skill built before. Returns the same report as check()."""
    program = re.sub(r"^\s*```\w*\n|\n```\s*$", "", program)
    try: tree = _merge(ast.parse(program))
    except SyntaxError as e: return Report(f"NOT BUILT, the canvas is unchanged.\nline {e.lineno}: {e.msg}: {(e.text or '').strip()[:100]}")
    lib = await _library()
    used = [lib[_key(n)] for n in _names_used(tree) if _key(n) in lib]
    await _load(used)
    g = _compile(tree, lib)
    if not g.nodes and not g.problems: g.problems.append("the program is empty")
    if g.problems:
        need = {re.match(r"line \d+: (\w+) (?:has no|takes)", p).group(1) for p in g.problems if re.match(r"line \d+: (\w+) (?:has no|takes)", p)}
        tail = "\n\nPorts of the components above:\n" + "\n".join(_line(e) for e in used if e["call"] in need) if need else ""
        return Report("NOT BUILT, the canvas is unchanged. Fix all of these:\n" + "\n".join(g.problems) + tail)
    look = await _rhino({"builds": {k: _owned(b) for k, b in _builds.items()}})
    if look.get("crash") or look.get("stop"): return Report("NOT BUILT. Is a Grasshopper document open? Rook's gh_document_new opens one. Rook answered: " + (look.get("crash") or look["stop"]))
    if look["paused"]: return Report("NOT BUILT, the canvas is unchanged. " + _PAUSED)
    doc, before = look["doc"], _builds.get(look["doc"])
    if look["outside"]:
        return Report("NOT BUILT, the canvas is unchanged. The previous build is wired to components it did not make, and replacing it would cut these wires:\n"
                      + _wires(look["outside"], before) + "\nChange the existing components with Rook's gh_edit instead, or ask the user to disconnect them first.")
    pos = _layout(g, 60 if look["bottom"] is None else look["bottom"] + 80); T = {n: f"T{i + 1}" for i, n in enumerate(g.nodes)}; create = []
    for n, x in g.nodes.items():
        c = {"temp_id": T[n], "pos": pos[n]}
        if x["kind"] == "comp": c |= {"guid": x["entry"]["guid"]}
        elif x["kind"] == "slider": c |= {"type": "slider", "nick": x["nick"], "value": x["value"], "min": x["min"], "max": x["max"]}
        elif x["kind"] == "toggle": c |= {"type": "toggle", "value": x["value"], "nick": n}
        else: c |= {"type": "panel", "content": x["text"]}
        create.append(c)
    connect = list(dict.fromkeys(f"{T[a]}.O{i}>{T[b]}.I{j}" for a, i, b, j in g.wires))
    kept = " The previous build is unchanged." if before and before["ids"] else ""
    snap = await _call("gh_snapshot", {"include_data": False})
    if "epoch" not in snap: return Report(f"NOT BUILT.{kept} Rook could not read the canvas: " + json.dumps(snap)[:400])
    if snap.get("ghDocumentId") not in (None, look["document_id"]): return Report(f"NOT BUILT.{kept} {_OTHER}")
    r = await _call("gh_edit", {"epoch": snap["epoch"], "create": create, "connect": connect}, look["document_id"])
    s = r.get("edit_summary") or (r.get("data") or {}).get("edit_summary") or {}
    ids, wired = s.get("instance_guids") or {}, s.get("connected")
    if "gh_target_changed" in json.dumps(r): return Report(f"NOT BUILT.{kept} {_OTHER}")
    if not ids: return Report(f"NOT BUILT.{kept} Rook did not say what it made. Look with gh_snapshot before trying again: new components may be on the canvas. Rook answered: " + json.dumps(r)[:600])
    back = {t: n for n, t in T.items()}
    errs = [re.sub(r"\bT\d+\b", lambda m: back.get(m.group(0), m.group(0)), str(e)) for e in s.get("errors") or []]
    if errs or set(ids) != set(back) or wired != len(connect):     # all of it or none of it
        left = await _take_off(doc, list(ids.values()))
        if left: _builds.setdefault(doc, {"ids": {}, "graph": None, "stray": []})["stray"] += left
        return Report(f"NOT BUILT.{kept} Rook made {len(ids)} of {len(create)} components and {wired} of {len(connect)} wires"
                      + (f"; {len(left)} of them could not be taken off again and are still on the canvas" if left else ", and they were taken off again")
                      + ".\nROOK REPORTED: " + ("; ".join(errs) or "no reason"))
    old = _owned(before)
    now = _builds[doc] = {"ids": {back[t]: i for t, i in ids.items()}, "graph": g, "stray": old}
    if old: now["stray"] = await _take_off(doc, old)
    head = f"BUILT {len(ids)} of {len(create)} components, {wired} wires."
    if now["stray"]: head += f"\nFROM THE PREVIOUS BUILD, STILL ON THE CANVAS: {len(now['stray'])} component{'s' if len(now['stray']) > 1 else ''} that could not be removed. The next build tries again."
    ids = now["ids"]
    job = {"lists": [ids[n] for n, x in g.nodes.items() if x.get("items")],
           "sliders": {ids[n]: {k: x[k] for k in ("integer", "min", "max", "value")} for n, x in g.nodes.items() if x["kind"] == "slider"}, "fresh": True}
    return Report(head + "\n" + (await _report(doc, job, ()))[0])


_PAUSED = "Grasshopper's solver is switched off, so nothing can be calculated or checked. Ask the user to switch it on again (Solution menu)."
_OTHER = "Another Grasshopper document became active in the meantime. Ask the user which one to use."


def _owned(b): return [*b["ids"].values(), *b["stray"]] if b else []


def _wires(W, b):
    name = {i: n for n, i in b["ids"].items()}
    return "\n".join(dict.fromkeys("  " + " -> ".join((name.get(w["mine"], "a leftover component"), w["other"])[::1 if w["from_mine"] else -1]) for w in W))


async def _take_off(doc, ids):
    """Remove components build() made. Returns those still on the canvas."""
    return (await _rhino({"doc": doc, "remove": ids})).get("left", ids)


def _fmt(o):
    v = lambda x: "(" + ", ".join(f"{a:g}" for a in x) + ")"
    rg = lambda x: f"{x[0]:g}" if x[0] == x[1] else f"{x[0]:g} to {x[1]:g}"
    s = f"{o['count']} {o.get('type', 'items')}"
    if o.get("branches", 1) > 1: s += f" in {o['branches']} branches of {rg(o['per_branch'])}"
    if o.get("empty_or_invalid"): s += f", {o['empty_or_invalid']} EMPTY OR INVALID"
    for k, t, m in (("range", "values", ""), ("length", "length", "length_of"), ("area", "area", "mass_of"), ("volume", "volume", "mass_of")):
        if k in o: s += f", {t} {rg(o[k])}" + (f" (only the first {o[m][0]} of {o[m][1]} measured)" if m in o else "")
    if "closed" in o: s += f", closed {o['closed']}"
    if "closed_solids" in o: s += f", closed solids {o['closed_solids']}"
    if "box" in o: s += f", box {v(o['box'][0])} to {v(o['box'][1])}"
    if "values" in o and not all(isinstance(x, str) for b in o["values"] for x in b): s += "".join(f"\n      branch {i}: {json.dumps(b)}" for i, b in enumerate(o["values"]))
    elif "first_and_last" in o and "values" not in o and "range" not in o and "length" not in o: s += f", e.g. {json.dumps(o['first_and_last'][0])}"
    return s


async def _report(doc, job, names):
    """Returns the text and Rhino's answer."""
    g, ids = _builds[doc]["graph"], _builds[doc]["ids"]
    comps = [n for n in ids if g.nodes[n]["kind"] == "comp"]
    r = await _rhino({**job, "doc": doc, "nodes": ids, "show": list(names) or comps, "deep": list(names)})
    if r.get("stop"): return {"paused": "NOT SOLVED. " + _PAUSED, "other document": "NOT CHECKED. " + _OTHER}.get(r["stop"], r["stop"]), r
    if r.get("crash"): return "THE CHECK FAILED: " + r["crash"], r
    R = r["nodes"]; out = []
    if r["canvas_objects"] > len(ids): out.append(f"The canvas also holds {r['canvas_objects'] - len(ids)} objects that gh.build() did not make; they are not checked here.")
    gone = [n for n, x in R.items() if x.get("missing")]
    if gone: out.append("NO LONGER ON THE CANVAS: " + ", ".join(gone))
    for k in ("errors", "warnings"):
        L = [f"  {n} ({g.nodes[n]['entry']['call'] if g.nodes[n]['kind'] == 'comp' else g.nodes[n]['kind']}): {'; '.join(x[k])}" for n, x in R.items() if x.get(k)]
        out.append(f"{len(L)} {k}" + (":\n" + "\n".join(L) if L else ""))
    for g_ in r.get("clipped", []): out.append("OUTSIDE THE SLIDER'S RANGE, so it was limited: " + next(n for n, i in ids.items() if i == g_))
    for n, x in R.items():
        for i, o in enumerate(x.get("outputs", [])):
            multi = len(x["outputs"]) > 1
            nm = _names(_info[g.nodes[n]["entry"]["guid"]]["o"], "O")[i] if g.nodes[n]["kind"] == "comp" and multi else ""
            picks = {j for m, j in g.picked if m == n}
            if not o["used"] and not names and i not in (picks or {0}): continue
            out.append(f"  {n}{'.' + nm if nm else ''}: {_fmt(o)}{'' if o['used'] or names else '   <- end result'}")
    return "\n".join(out), r


async def check(*names, set=None):
    """Read the solved definition. names: show these variables in full. set: try control values, e.g. {"count": 20}, then put them back."""
    where = await _rhino({}) if _builds else {}
    b = _builds.get(where.get("doc"))
    if where.get("crash"): return Report("NOT CHECKED. Rook answered: " + where["crash"])
    if not b or not b["ids"]: return Report("Nothing has been built with gh.build() in the Grasshopper document that is open now.")
    ids, g = b["ids"], b["graph"]
    names = [n.split(".")[0] for n in names]      # "cross.A" shows cross
    low = {n.lower(): n for n in ids} | {str(x.get("nick", "")).lower(): n for n, x in g.nodes.items() if x["kind"] == "slider"}
    unknown = [n for n in list(names) + list(set or {}) if n.lower() not in low]
    controls = [n for n, x in g.nodes.items() if x["kind"] in ("slider", "toggle")]
    if unknown: return Report(f"Unknown: {', '.join(unknown)}. Controls: {', '.join(controls)}. Others: {', '.join(n for n in ids if n not in controls and not n.endswith('_value'))}")
    fixed = [n for n in (set or {}) if low[n.lower()] not in controls]
    if fixed: return Report(f"Only sliders and toggles can be tried: {', '.join(controls)}")
    t, r = await _report(where["doc"], {"set": {ids[low[n.lower()]]: v for n, v in (set or {}).items()}, "fresh": not set}, [low[n.lower()] for n in names])
    if not set: return Report(t)
    name = {i: n for n, i in ids.items()}
    tried = ", ".join(f"{k}={v}" for k, v in set.items())
    if r.get("gone"): return Report("NOT TRIED, nothing was changed. No longer on the canvas: " + ", ".join(name[i] for i in r["gone"]))
    if r.get("stop"): return Report("NOT TRIED, nothing was changed. " + t)
    if "not_restored" not in r: return Report(f"TRIED {tried}. It is NOT KNOWN whether the controls were put back: look at them with gh.check({', '.join(repr(low[n.lower()]) for n in set)}).\n{t}")
    if r["not_restored"]: return Report(f"TRIED {tried}. COULD NOT PUT BACK: {', '.join(name[i] for i in r['not_restored'])}. Tell the user.\n{t}")
    return Report(f"TRIED {tried} (now put back):\n{t}")
