"""Grasshopper by name: ports(), build(), check(). See SKILL.md."""
from __future__ import annotations

import ast
import asyncio
import difflib
import functools
import json
import math
import re
import threading
import time
import uuid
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
proxies = list(G.Instances.ComponentServer.ObjectProxies)
for p in proxies[%d:%d]:
    try:
        if p.Obsolete or "hidden" in str(p.Exposure): continue
        d = (p.Desc.Description or "").strip().split("\\n")[0][:140]
        out.append(dict(name=p.Desc.Name, category=p.Desc.Category, subCategory=p.Desc.SubCategory, guid=str(p.Guid), description=d))
    except Exception: pass
print("GHJSON" + json.dumps(dict(total=len(proxies), components=out)))
"""
_PAGE = 1000        # with many plug-ins the whole list is too large for one answer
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
    failed = False
    try:
        if _caller: r = await _caller(name, args)
        else:
            from rlm import mcp
            r = await mcp.call_tool("rook", name, args)
    except Exception as e: r = str(e); failed = True    # Rook puts the details of a failure, also of a partial one, in this text
    if isinstance(r, str):
        m = re.search(r"\{.*\}", r, re.S)
        try: r = json.loads(m.group(0)) if m else {"error": r}
        except ValueError: r = {"error": r}
    if isinstance(r, dict) and (failed or r.get("success") is False): r["failed"] = True
    return r


def _error(r):
    """Rook's error code. Only for a call that failed: an answer also holds text from the user's canvas."""
    if not isinstance(r, dict) or not r.get("failed"): return None
    return r.get("error") or (r.get("data") or {}).get("error")


async def _call(name, args=None, document_id=None):
    """document_id: for a change, the document it was planned for. Rook refuses if another one is active by then."""
    global _need_doc
    args = dict(args or {})
    for _ in range(2):
        if document_id and _need_doc: args["expectedGhDocumentId"] = document_id
        r = await _raw(name, args)
        if document_id and not _need_doc and _error(r) == "gh_target_required":
            _need_doc = True
            continue
        break
    return r["data"] if isinstance(r, dict) and r.get("success") and isinstance(r.get("data"), dict) else r


_START_WITHIN = 45      # seconds. Prime waits 60 for an answer; a script that starts after that could undo what the user did meanwhile


async def _rhino(job):
    code = _SCRIPT.replace("@@JOB@@", json.dumps({"nodes": {}, "show": [], "deep": [], "own": [], "until": time.time() + _START_WITHIN, **job}).replace("'", "\\u0027"))
    r = await _call("rhino_execute", {"code": code})
    m = re.search(r"GHJSON(\{.*\})", (r.get("output") or "") if isinstance(r, dict) else "")
    try: r = json.loads(m.group(1))
    except (AttributeError, ValueError): return {"crash": json.dumps(r)[:600]}      # no answer, or only a piece of one
    return {"crash": _BUSY} if r.get("stop") == "late" else r


# ---------------------------------------------------------------- component names and ports
def _key(s): return re.sub(r"[^a-z0-9]", "", s.replace("²", "2").lower())
def _camel(s): return re.sub(r"[^A-Za-z0-9]", "", "".join(w[:1].upper() + w[1:] for w in re.split(r"[^A-Za-z0-9²]+", s)).replace("²", "2"))


async def _library():
    global _lib
    if _lib is None:
        groups: dict = {}; at = 0; total = 1; size = _PAGE
        while at < total:
            r = await _call("rhino_execute", {"code": _LIST % (at, at + size)})
            m = re.search(r"GHJSON(\{.*\})", (r.get("output") or "") if isinstance(r, dict) else "")
            if not m and size > 50: size //= 4; continue        # perhaps still too large for one answer
            if not m: raise RuntimeError("Rook could not list the components. Is Grasshopper open? " + json.dumps(r)[:300])
            page = json.loads(m.group(1)); total = page["total"]; at += size
            for c in page["components"]: groups.setdefault(_key(c["name"]), []).append(c)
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
    o = ", ".join(one(p, n, 1) for p, n in zip(x["o"], _names(x["o"], "O"))) or "no outputs"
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
    def __init__(self, taken=()): self.nodes = {}; self.wires = []; self.problems = []; self.picked = set(); self.alias = {}; self.fixed = {}; self.taken = taken

    def add(self, name, own=False, **k):
        """own: the program gave it this name. Other components stay clear of the names in the program."""
        n, j = name, 2
        while n in self.nodes or not own and n in self.taken: n = f"{name}_{j}"; j += 1
        self.nodes[n] = {**k, "named": own}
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
    if isinstance(v, float): return repr(v) if v != int(v) or abs(v) > 1e15 else str(int(v))
    return str(v)


def _merge(tree):
    """Merge takes two inputs here; Merge(a, b, c) becomes Merge(Merge(a, b), c)."""
    class M(ast.NodeTransformer):
        def visit_Call(self, n):
            self.generic_visit(n)
            if isinstance(n.func, ast.Name) and _key(n.func.id) == "merge":
                a = n.args
                if len(a) > 2 and not n.keywords:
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
    env = {}
    taken = {t.id for a in tree.body if isinstance(a, ast.Assign) for t in a.targets if isinstance(t, ast.Name)}
    g = _Graph(taken)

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
        source = g.nodes[x[0]] if kind == "out" else None
        if source and source["kind"] == "comp" and not _info[source["entry"]["guid"]]["o"]: return bad(node, f"{source['entry']['call']} has no output, so nothing can be made from it")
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
        if e["guid"] not in _info: return bad(node, f"Rook could not read the inputs and outputs of {e['call']}, so it cannot be used here")
        n = g.add(label or name.lower(), bool(label), kind="comp", entry=e)
        ps = _info.get(e["guid"], {"i": []})["i"]; seen = set()
        for i, (k, v) in enumerate(args):
            idx = i if k is None else port(node, e, "I", k)
            if idx is None: continue
            if idx >= len(ps): bad(node, f"{e['call']} takes {len(ps)} inputs: {', '.join(_names(ps, 'I'))}"); continue
            if idx in seen: bad(node, f"the input {_names(ps, 'I')[idx]} of {e['call']} is given twice"); continue
            seen.add(idx); feed(node, n, idx, v, ps[idx])
        return ("out", (n, {"floor": 1, "ceil": 2}.get(_key(name), 0)))    # Round gives nearest, floor and ceiling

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
            b = ev(e.value, label)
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
                given = ["value", "min", "max"][:len(e.args)] + [x.arg for x in e.keywords]
                if len(e.args) > 3 or len(set(given)) < len(given) or set(given) - {"value", "min", "max", "name"} or any(x.arg == "name" and not (isinstance(x.value, ast.Constant) and isinstance(x.value.value, str)) for x in e.keywords): return bad(e, "write a slider as Slider(value, min, max). It takes nothing else, only name=\"a label\"")
                a = {n: _const(x, taken) for n, x in zip(("value", "min", "max"), e.args)} | {x.arg: (x.value.value if isinstance(x.value, ast.Constant) else _const(x.value, taken)) for x in e.keywords}
                if any(not isinstance(a.get(n), (int, float)) for n in ("value", "min", "max")): return bad(e, "write a slider as Slider(value, min, max) with plain numbers")
                if not a["min"] <= a["value"] <= a["max"]: return bad(e, f"slider value {a['value']} is outside {a['min']} to {a['max']}")
                if any(abs(round(a[n], 8) - a[n]) > 1e-6 * abs(a[n]) for n in ("value", "min", "max")): return bad(e, "a Grasshopper slider has at most 8 decimals. Use a larger number and divide the result")
                whole = all(isinstance(a[n], int) for n in ("value", "min", "max"))
                return ("out", (g.add(label or "slider", bool(label), kind="slider", integer=whole, nick=str(a.get("name") or label or "Slider"), **{n: a[n] for n in ("value", "min", "max")}), 0))
            if k in ("toggle", "booleantoggle"):
                a = list(e.args) + [x.value for x in e.keywords]; v = _const(a[0], taken) if a else True
                if len(a) > 1 or any(x.arg != "value" for x in e.keywords) or not isinstance(v, (bool, int)): return bad(e, "write a toggle as Toggle(True) or Toggle(False)")
                return ("out", (g.add(label or "toggle", bool(label), kind="toggle", value=bool(v)), 0))
            if k == "panel":
                if len(e.args) > 1 or e.keywords: return bad(e, "write a panel as Panel(value)")
                v = ev(e.args[0]) if e.args else ("const", "")
                if v[0] == "bad": return v
                n = g.add(label or "panel", bool(label), kind="panel", text=_text(v[1]) if v[0] == "const" else "", items=False, of=None)
                if v[0] != "const": feed(e, n, 0, v, None)
                return ("out", (n, 0))
            return comp(e, e.func.id, [(None, ev(x)) for x in e.args] + [(x.arg, ev(x.value)) for x in e.keywords], label)
        return bad(e, f"only component calls, names, numbers, text, lists and + - * / ** % comparisons are allowed, not {ast.unparse(e)[:70]!r}. To repeat something, feed a list (for example from Series) into one component instead of looping")

    for s in tree.body:
        if isinstance(s, ast.Assign) and len(s.targets) == 1 and isinstance(s.targets[0], ast.Name):
            n = s.targets[0].id
            if n in env: bad(s, f"{n!r} already has a value. A name stands for one component, so use a new one here, for example {n}_new")
            else: env[n] = ev(s.value, n)
        elif isinstance(s, (ast.Import, ast.ImportFrom)) or isinstance(s, ast.Expr) and isinstance(s.value, ast.Constant): pass
        elif isinstance(s, ast.Expr): ev(s.value)
        else: bad(s, f"only lines like name = Component(...) are allowed, not {ast.unparse(s).splitlines()[0][:70]!r}. To repeat something, feed a list (for example from Series) into one component instead of looping")
    for a, i, b, j in {w for w in g.wires if g.wires.count(w) > 1}:
        g.problems.append(f"{a!r} goes into the same input of {b!r} more than once, but Grasshopper keeps only one wire. Make a second component for the repeat, for example {a}_again, and use that")
    g.alias = {n: v[1][0] for n, v in env.items() if v[0] == "out" and v[1][0] != n}     # second = first
    g.fixed = {n: v for n, v in env.items() if v[0] in ("const", "list")}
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
_lock, _queue, _guard = None, [None, 0], threading.Lock()       # whose event loop it is, and how many calls run or wait there


def _one_at_a_time(f):
    """Two calls at once would mix up whose parts are whose."""
    @functools.wraps(f)
    async def g(*a, **k):
        global _lock
        loop = asyncio.get_running_loop()
        with _guard:
            if _queue[0] is not loop:
                if _queue[1]: return Report("NOT DONE, nothing was changed. Another call of gh.build() or gh.check() is still running. Wait for it.")
                _queue[0], _lock = loop, asyncio.Lock()
            _queue[1] += 1; lock = _lock
        try:
            async with lock: return await f(*a, **k)
        finally:
            with _guard: _queue[1] -= 1
    return g


@_one_at_a_time
async def build(program, beside=False):
    """Build a whole definition from a text program, replacing the one this skill built before. Returns the same report as check().

    What was changed by hand in the previous build is never removed. beside: build below it and leave it to the user, as it is."""
    if not isinstance(beside, bool): return Report("NOT BUILT, the canvas is unchanged. beside must be True or False, without quotes.")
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
    step = uuid.uuid4().hex
    look = await _rhino({"begin": step, "builds": {k: _owned(b) for k, b in _builds.items()}, "beside": beside})
    if look.get("crash") == _BUSY: return Report("NOT BUILT, the canvas is unchanged. " + _BUSY)
    if look.get("crash") or look.get("stop"): return Report("NOT BUILT. Is a Grasshopper document open? Rook's gh_document_new opens one. Rook answered: " + (look.get("crash") or look["stop"]))
    if "step" in _builds.get(look["doc"], {}): return Report("This program was not built, because the answer about the build before it was lost. " + await _ended(look["doc"], "gh.build() again"))
    if look["paused"]: return Report("NOT BUILT, the canvas is unchanged. " + _PAUSED)
    doc, last = look["doc"], _builds.get(look["doc"])
    before, own, bottom = (None, [], look["below"]) if beside else (last, look["own"], look["bottom"])
    if before and look["outside"]:
        return Report("NOT BUILT, the canvas is unchanged. The previous build is wired to components it did not make, and replacing it would cut these wires:\n"
                      + _wires(look["outside"], before) + "\nChange the existing components with Rook's gh_edit instead, ask the user to disconnect them first, or leave it as it is: gh.build(program, beside=True) builds the new version below it.")
    now = look["state"]; changes = _changes(before, now) if before else []
    same = _same(before, g); missing = [c for c in changes if not _might_keep(before, now, g, same, c)]
    if missing: return Report("NOT BUILT, the canvas is unchanged. " + _refusal(changes, missing))
    pos = _layout(g, 60 if bottom is None else bottom + 80); T = {n: f"T{i + 1}" for i, n in enumerate(g.nodes)}; create = []
    for n, x in g.nodes.items():
        c = {"temp_id": T[n], "pos": pos[n]}
        if x["kind"] == "comp": c |= {"guid": x["entry"]["guid"]}
        elif x["kind"] == "slider": c |= {"type": "slider", "nick": x["nick"], "value": x["value"], "min": x["min"], "max": x["max"]}
        elif x["kind"] == "toggle": c |= {"type": "toggle", "value": x["value"], "nick": n}
        else: c |= {"type": "panel", "content": x["text"]}
        create.append(c)
    connect = [f"{T[a]}.O{i}>{T[b]}.I{j}" for a, i, b, j in g.wires]
    kept = _kept(last, look["own"])
    snap = await _call("gh_snapshot", {"include_data": False})
    if "epoch" not in snap: return Report(f"NOT BUILT.{kept} Rook could not read the canvas: " + json.dumps(snap)[:400])
    runtime = (snap.get("document") or {}).get("runtime_id")        # tells two open copies of one file apart. An older Rook does not give it
    if snap.get("ghDocumentId") not in (None, look["document_id"]) or runtime not in (None, look["doc"].split("/")[1]): return Report(f"NOT BUILT.{kept} {_OTHER}")
    r = await _call("gh_edit", {"epoch": snap["epoch"], "create": create, "connect": connect}, look["document_id"])
    s = r.get("edit_summary") or (r.get("data") or {}).get("edit_summary") or {}
    ids, wired = s.get("instance_guids") or {}, s.get("connected")
    if _error(r) == "gh_target_changed": return Report(f"NOT BUILT.{kept} {_OTHER}")
    if not ids: return Report(f"NOT BUILT.{kept} Rook did not say what it made. Look with gh_snapshot before trying again: new components may be on the canvas. Rook answered: " + json.dumps(r)[:600])
    back = {t: n for n, t in T.items()}
    errs = [re.sub(r"\bT\d+\b", lambda m: back.get(m.group(0), m.group(0)), str(e)) for e in s.get("errors") or []]
    if r.get("failed") or errs or set(ids) != set(back) or wired != len(connect):     # all of it or none of it
        return Report(f"NOT BUILT.{kept} Rook made {len(ids)} of {len(create)} components and {wired} of {len(connect)} wires" + await _discard(doc, list(ids.values()), last)
                      + ".\nROOK REPORTED: " + ("; ".join(errs) or str(_error(r) or "a failure without a reason")[:400]))
    ids = {back[t]: i for t, i in ids.items()}
    _builds[doc] = {"ids": ids, "graph": g, "stray": own, "previous": before, "last": last, "there": len({*last["ids"].values()} & {*look["own"]}) if last else 0, "kept": kept, "step": step, "changes": changes, "wired": wired}     # both, until it is known which one stays
    r = await _ask(doc, {"step": step, "retire": own, "digest": look["digest"], "keep": [[c[1][0], c[2]] for c in changes],
                         "same": {before["ids"][n]: ids[m] for n, m in same.items()}, "working": list(before["ids"].values()) if before else [], "stray": before["stray"] if before else [],
                         "wires": [[ids[a], i, ids[b], j] for a, i, b, j in g.wires],
                         "lists": [ids[n] for n, x in g.nodes.items() if x.get("items")],
                         "sliders": {ids[n]: {**{k: x[k] for k in ("integer", "min", "max", "value")}, "places": _places(x)} for n, x in g.nodes.items() if x["kind"] == "slider"}})
    return await _settle(doc, r) or Report("It is NOT KNOWN whether the build was finished. " + _LOST)


async def _ended(doc, then):
    ended = await _settle(doc)
    return f"This is how that build ended:\n{ended}\nNow call {then}." if ended else _LOST


async def _settle(doc, r=None):
    """Conclude the last build in this document from the result of its last step. None: Rook does not answer.

    That step finishes the build or undoes it, in one go. It is never repeated: a lost answer is looked up in Rhino."""
    b = _builds[doc]; ids, g, before, last = b["ids"], b["graph"], b["previous"], b["last"]; new = list(ids.values())
    clear = lambda r: r and r.get("stop") != "spent" and ("doc" in r or "stop" in r) and not (r.get("stop") == "unknown" and r.get("crash"))
    if not clear(r): r = await _rhino({"recall": b["step"], "doc": doc, "nodes": ids, "own": _owned(b), "stray": before["stray"] if before else []})
    if not clear(r): return None
    stop = r.get("stop")
    if "left" in r:
        _builds[doc] = {"ids": ids, "graph": g, "stray": r["left"], "state": r.get("state", {})}
        n = len(last["ids"]) if last and not before else 0
        beside = f"{'The previous build was' if b['there'] == n else str(b['there']) + f' of the {n} components of the previous build were'} left on the canvas, above this one. gh.build() and gh.check() no longer touch that. Tell the user.\n" if n and b["there"] else ""
        return Report(f"BUILT {len(ids)} of {len(ids)} components, {b['wired']} wires.\n{beside}" + _text_of(r, g, ids, ()))
    if stop == "unknown":       # nothing may be removed. A later build must not replace either of them with errors
        alive = r.get("alive") or []; there = {"stray": [i for i in b["stray"] if i in alive], "state": (before or {}).get("state", {})}     # how the new ones were left is not known
        n, m = len({*new} & {*alive}), len({*(before["ids"].values() if before else ())} & {*alive}); older = len(alive) - n - m
        if not alive and last and not before: _builds[doc] = last
        elif not alive: del _builds[doc]
        elif not n and not m: _builds[doc] = {"ids": {}, "graph": None, **there, "stray": alive}
        elif m: _builds[doc] = {**before, **there, "stray": [i for i in alive if i not in before["ids"].values()]}
        else: _builds[doc] = {"ids": ids, "graph": g, **there}
        says = "Its document is closed." if "alive" not in r else "Nothing of it is on the canvas any more" + (", nor of a build before." if before else ".") if not alive else (
            f"On the canvas are {'possibly ' if r.get('doubt') else ''}{n} of its {len(new)} components{f', {m} of the build before' if before else ''}{f' and {older} older ones' if older else ''}."
            + (f" gh.check() now shows {'the build before' if m else 'this one'}." if n or m else "") + (" The previous build was left alone." if last and not before and b["there"] else "") + " Tell the user.")
        return Report("It is NOT KNOWN whether the build was finished: Rhino has no record of it. Nothing more was removed. " + says)
    if last: _builds[doc] = last
    else: del _builds[doc]
    off, left = _off(doc, new, r, stop == "never ran"), _left(r); r["leftover"] = 0
    if stop == "outside": why = "The user has wired something to the previous build meanwhile:\n" + _wires(r["outside"], before)
    elif stop == "errors": why = "They gave errors, and the previous build has none, so it stays. Fix them and build again. The new parts gave:\n" + _text_of(r, g, ids, ())
    elif stop == "unsolved": why = "The calculation was interrupted, so nothing is known about the new parts:\n" + _text_of(r, g, ids, ())
    else: why = {"paused": _PAUSED, "other document": _OTHER, "no document": "No Grasshopper document was open any more.", "never ran": "Rhino never ran the last step. " + "Build again." + (" If they are in the way then, gh.build(program, beside=True) leaves them where they are." if r.get("stay") else ""),
                 "lost": _refusal(b["changes"], [b["changes"][i] for i in r.get("lost", [])]) if stop == "lost" else "",
                 "incomplete": "Some of the new parts were gone before the last step.", "changed": "The previous build was changed meanwhile. Build again."}.get(stop) or "It could not be solved: " + str(r.get("crash"))
    return Report(f"NOT BUILT.{b['kept']} The new parts were made{off}.\n{left}{why}")


def _kept(before, alive):
    if not before or not before["ids"]: return ""
    n, gone = len(before["ids"]), len(set(before["ids"].values()) - set(alive))
    if gone == n: return " Nothing of the previous build was on the canvas any more."
    return " This did not touch the previous build" + (f", but {gone} of the {n} components of the previous build {'was' if gone == 1 else 'were'} already gone." if gone else ".")


def _kind(g, n):
    x = g.nodes.get(n) if g else None
    return x and (x["entry"]["guid"] if x["kind"] == "comp" else x["kind"])


def _places(x):
    """How many decimals a slider needs for the numbers the program gives it. Grasshopper allows eight."""
    return max([3] + [len(f"{x[k]:.8f}".rstrip("0").split(".")[1]) for k in ("value", "min", "max")])


def _same(b, g):
    """Which component of the new program takes the place of which in the previous build. Only a name given in both programs tells."""
    if not b or not b["graph"]: return {}
    old = b["graph"]
    return {n: n for n, x in old.nodes.items() if x["named"] and n in g.nodes and g.nodes[n]["named"] and _kind(old, n) == _kind(g, n)}


def _changes(b, now):
    """What was changed in the previous build since it was made: (in words, components, which part of their state).

    No part: a program can not hold it."""
    name = {i: n for n, i in b["ids"].items()}; was = b.get("state", {}); out = []; unsure = []; unread = []
    named = lambda i: i in name and b["graph"].nodes[name[i]]["named"]
    def called(i):      # one without a name is easier to find with the place where it is used
        n = name.get(i); x = n and b["graph"].nodes[n]
        to = [(b["ids"][m], j) for a, _, m, j in b["graph"].wires if a == n] if x and not x["named"] and not x.get("of") else []
        return (n or "a leftover component") + (f" (used in {port(*to[0], 'I')})" if to else "")
    def port(i, k, side):
        n = name.get(i)
        x = b["graph"].nodes[n] if n else None
        ps = _names(_info[x["entry"]["guid"]]["i" if side == "I" else "o"], side) if x and x["kind"] == "comp" else []
        return (n or "a leftover component") + (f".{ps[k]}" if k < len(ps) and (side == "I" or len(ps) > 1) else "")
    for i, new in now.items():      # what is there now decides: nothing is replaced without knowing how it was left
        old, n = was.get(i), called(i); mine = named(i)
        if not new or not old: (unsure if new else unread).append(i); continue
        add = lambda text, *what: out.append((text, [i], list(what) if mine else []))
        v, w = new.get("value"), old.get("value")
        if v != w and isinstance(v, list) and len(v) == 3:
            for k in range(3):
                if v[k] != w[k]: add(f"{n} is now {v[0]}, range {v[1]} to {v[2]} (it was {w[0]}, range {w[1]} to {w[2]})", "value", k)
        elif v != w and isinstance(v, bool): add(f"{n} is now {v}", "value")
        elif v != w: add(f"the text of {n} is now {json.dumps(v[0][:2000])}{f' ... ({len(v[0])} characters in all)' if len(v[0]) > 2000 else ''}, " + ("as one text" if v[1] else "one item per line"), "value")
        if old["locked"] != new["locked"]: add(f"{n} is now {'disabled' if new['locked'] else 'enabled'}")
        for k, (p, q) in enumerate(zip(old["in"], new["in"])):
            here = port(i, k, "I"); there = [s for s in p["from"] if s[0] in now]       # a deleted source is no change here
            by = "data" if p["data"] != q["data"] and not q["from"] else "from"      # a value typed in place of the wire: that value counts
            if any(not named(s[0]) for s in q["from"]): by = None       # no program can name that source
            wired = (by, k) if by else ()
            if there != q["from"]:
                for s in q["from"] + there:
                    if (s in q["from"]) != (s in there): add(f"the wire {port(*s, 'O')} -> {here} was {'added' if s in q['from'] else 'removed'}", *wired)
                if len(q["from"]) > 1: add(f"the order of the wires into {here} is now {', '.join(port(*s, 'O') for s in q['from'])}", *wired)
            if p["data"] != q["data"]: add(f"the value set in {here} is now {q['show']}", *(() if q["from"] else ("data", k)))     # under a wire no program can put it
            if p["how"] != q["how"]: add(f"{here} is now set to: {q['how']} (it was: {p['how']})")
        for k, (p, q) in enumerate(zip(old["out"], new["out"])):
            if p != q: add(f"{port(i, k, 'O')} is now set to: {q} (it was: {p})")
        if len(old["in"]) != len(new["in"]) or len(old["out"]) != len(new["out"]): add(f"{n} has other inputs or outputs now")
    out = [x for k, x in enumerate(out) if x not in out[:k]]
    names = lambda L: ", ".join(dict.fromkeys(name.get(i, "a leftover component") for i in L))
    if unsure: out.append((f"{names(unsure)}: it is not known how the skill left them, so a change cannot be ruled out", unsure, []))
    if unread: out.append((f"{names(unread)}: could not be read just now. Try again first", unread, []))
    return out


def _might_keep(b, now, g, same, change):
    """A first look at the program, to refuse early. What counts is the comparison in Rhino, with the finished components."""
    _, (i, *_), what = change
    name = {i: n for n, i in b["ids"].items()}; n = same.get(name.get(i))
    if not what or not n: return False
    x, s = g.nodes[n], now[i]
    if what[0] == "value":
        if x["kind"] == "slider": return abs(float(x[("value", "min", "max")[what[1]]]) - float(s["value"][what[1]])) < .01
        return x["value"] is s["value"] if x["kind"] == "toggle" else x["text"] == s["value"][0]
    feeds = [(a, o) for a, o, m, j in g.wires if (m, j) == (n, what[1])]
    fixed = all(g.nodes[a].get("of") == n for a, _ in feeds)       # written at this input. Anything with a wire to elsewhere only happens to have the same value now
    if what[0] == "data": return bool(feeds) and fixed and not s["in"][what[1]]["from"]
    return feeds == [(same.get(name.get(a)), o) for a, o in s["in"][what[1]]["from"]]


def _refusal(every, missing):
    """Name every change, not only those in the way, so that the next program does not lose another one."""
    kept = [t for t, *_ in every if t not in [m[0] for m in missing]]
    return ("The previous build stays as it is. The user, or another tool, changed it after it was made, and this program does not have these changes:\n  " + "\n  ".join(t + ("" if what else "   <- no program can have this") for t, _, what in missing)
            + ("\nAlso changed, and this program seems to have it:\n  " + "\n  ".join(kept) if kept else "")
            + "\nTake every change over into the program exactly, under the same variable names, and build again. A value typed into an input has to be written at that input as a plain value, not as a control or Panel. "
              "Where that is not possible, or the user does not want the changes, either change the existing components with Rook's gh_edit, or gh.build(program, beside=True) builds the new version below and leaves the previous one, with its changes, to the user.")


_PAUSED = "Grasshopper's solver is switched off, so nothing can be calculated or checked. Ask the user to switch it on again (Solution menu)."
_OTHER = "Another Grasshopper document became active in the meantime. Ask the user which one to use."


_BUSY = "Rhino was busy for too long, so this step did nothing. Try again."
_LOST = "Rook's answer was lost, so it is not known how that build ended. Call gh.check(): it asks Rhino again."


def _owned(b): return [*b["ids"].values(), *b["stray"]] if b else []


def _wires(W, b):
    name = {i: n for n, i in b["ids"].items()}
    return "\n".join(dict.fromkeys("  " + " -> ".join((name.get(w["mine"], "a leftover component"), w["other"])[::1 if w["from_mine"] else -1]) for w in W))


async def _discard(doc, ids, before):
    """Take the parts of a failed build off again, and say how that went."""
    r = await _rhino({"discard": ids, "doc": doc, "stray": list(before["stray"]) if before else []})
    t = _off(doc, ids, r)
    return t + (". " + _left(r).strip().rstrip(".") if _left(r) else "")


def _off(doc, ids, r, late=False):
    """What became of the parts of a failed build. Those still there stay ours, so the next build there removes them, if nobody changed them."""
    stay = r.get("stay", ids)
    if stay: _builds.setdefault(doc, {"ids": {}, "graph": None, "stray": []})["stray"] += stay
    if stay: _builds[doc]["state"] = {**_builds[doc].get("state", {}), **r.get("state", {})}
    if "stay" not in r: t = ", but their document is closed now" if r.get("closed") else ". Rhino was busy for too long to take them off again, so they are still on the canvas" if r.get("crash") == _BUSY else ", and it is NOT KNOWN whether they were taken off again"
    elif stay and late: t = f"; {len(stay)} of them were {'possibly ' if r.get('doubt') else ''}left on the canvas, because the user may have changed them by now"
    elif stay: t = f"; {len(stay)} of them could not be taken off again and are {'possibly ' if r.get('doubt') else ''}still on the canvas"
    else: t = ", and they were taken off again" if r["found"] else ", and are no longer on the canvas"
    E = r.get("elsewhere")
    if E: t += f"; there are also some in {'another open copy' if len(E) == 1 else str(len(E)) + ' other open copies'} of this file: {', '.join(map(str, E))}. Those were left alone. Tell the user"
    return t


def _fmt(o):
    v = lambda x: "(" + ", ".join(f"{a:.12g}" for a in x) + ")"
    rg = lambda x: f"{x[0]:.12g}" if x[0] == x[1] else f"{x[0]:.12g} to {x[1]:.12g}"
    s = f"{o['count']} {o.get('type', 'items')}"
    if "per_branch" in o: s += f" in {o['branches']} branches of {rg(o['per_branch'])}"
    if "unreadable" in o: s += f", could not be read: {o['unreadable']}"
    if o.get("empty_or_invalid"): s += f", {o['empty_or_invalid']} EMPTY OR INVALID"
    for k, t, m in (("range", "values", ""), ("length", "length", "length_of"), ("area", "area", "mass_of"), ("volume", "volume", "mass_of")):
        if k in o: s += f", {t} {rg(o[k])}" + (f" (only the first {o[m][0]} of {o[m][1]} measured)" if m in o else "")
    if "closed" in o: s += f", closed {o['closed']}"
    if "closed_solids" in o: s += f", closed solids {o['closed_solids']}"
    if "box" in o: s += f", box {v(o['box'][0])} to {v(o['box'][1])}"
    if "values" in o and (o.get("type") == "text" or not all(isinstance(x, str) for b in o["values"] for x in b)): s += "".join(f"\n      branch {i}: {json.dumps(b)}" for i, b in enumerate(o["values"]))
    elif "first_and_last" in o and "values" not in o and "range" not in o and "length" not in o: s += f", e.g. {json.dumps(o['first_and_last'][0])}"
    return s


async def _ask(doc, job, names=()):
    """Let Rhino solve and read the build in this document."""
    b = _builds[doc]; ids = b["ids"]
    comps = [n for n in ids if b["graph"].nodes[n]["kind"] == "comp"]
    return await _rhino({"stray": b["stray"], **job, "doc": doc, "nodes": ids, "own": _owned(b), "show": list(names) or comps, "deep": list(names)})


def _left(r):
    n = r.get("leftover")
    return f"{'POSSIBLY ' if r.get('doubt') else ''}STILL ON THE CANVAS: {n} component{'s' if n > 1 else ''} from another build with this skill, not part of this report. The next finished build removes them, unless they may have been changed by hand.\n" if n else ""


def _text_of(r, g, ids, names):
    """The report. A fault in it must not hide what happened on the canvas."""
    left = _left(r)
    if "nodes" not in r: return left + "Its values are no longer stored."
    try: return left + _write(r, g, ids, names)
    except Exception as e: return f"{left}The results could not be shown: {type(e).__name__} {e}. Look with Rook's gh_snapshot."


def _write(r, g, ids, names):
    R = r["nodes"]; out = []
    if r.get("others"): out.append(f"The canvas also holds {r['others']} objects that are not part of this build; they are not checked here.")
    gone = [n for n, x in R.items() if x.get("missing")]
    if gone: out.append("NO LONGER ON THE CANVAS: " + ", ".join(gone))
    for k in ("errors", "warnings"):
        L = [f"  {n} ({g.nodes[n]['entry']['call'] if g.nodes[n]['kind'] == 'comp' else g.nodes[n]['kind']}): {'; '.join(x[k])}" for n, x in R.items() if x.get(k)]
        out.append(f"{sum(len(x.get(k, ())) for x in R.values())} {k}" + (":\n" + "\n".join(L) if L else ""))
    cut = [n for n, x in R.items() if x.get("unsolved")]
    if cut: out.append("NOT CALCULATED, the solution was interrupted: " + ", ".join(cut))
    for g_ in r.get("clipped", []): out.append("OUTSIDE THE SLIDER'S RANGE, so it was limited: " + next(n for n, i in ids.items() if i == g_))
    for n, x in R.items():
        for i, o in enumerate(x.get("outputs", [])):
            multi = len(x["outputs"]) > 1
            known = _names(_info[g.nodes[n]["entry"]["guid"]]["o"], "O") if g.nodes[n]["kind"] == "comp" else []
            nm = "" if not multi else known[i] if len(known) == len(x["outputs"]) else f"O{i}"
            picks = {j for m, j in g.picked if m == n}
            if not o["used"] and not names and i not in (picks or {0}): continue
            out.append(f"  {n}{'.' + nm if nm else ''}: {_fmt(o)}{'' if o['used'] or names else '   <- end result'}")
    return "\n".join(out)


@_one_at_a_time
async def check(*names, set=None):
    """Read the solved definition. names: show these variables in full. set: try control values, e.g. {"count": 20}, then put them back."""
    where = await _rhino({"strays": {k: b["stray"] for k, b in _builds.items()}}) if _builds else {}
    t = await _check(where, names, set)
    waiting = any("step" in b for k, b in _builds.items() if k != where.get("doc"))
    return Report(t + ("\nThe answer about a build in another Grasshopper document was lost. To learn how it ended, make that document active and call gh.check()." if waiting else ""))


async def _check(where, names, set):
    b = _builds.get(where.get("doc"))
    if where.get("crash"): return Report("NOT CHECKED. Rook answered: " + where["crash"])
    if not b or not b["ids"]:
        return Report(_left({**where, "leftover": len(where.get("own", ()))}) + "Nothing has been built with gh.build() in the Grasshopper document that is open now.")
    if "step" in b:     # nothing else before the model knows which build is there
        t = await _ended(where["doc"], "gh.check() again")
        return Report(("NOT TRIED. " if set else "NOT CHECKED. ") + ("" if t == _LOST else "Rook's answer about the last build was lost. ") + t)
    ids, g = b["ids"], b["graph"]
    controls = {n: x["kind"] for n, x in g.nodes.items() if x["kind"] in ("slider", "toggle")}
    wrong = []

    def pick(n):
        """A name from the program first, then the same in other letters, then a slider's label."""
        if n in g.fixed:
            kind, v = g.fixed[n]
            plain = kind == "const" or all(k == "const" for k, _ in v)
            wrong.append(f"{n} is a fixed value in the program, {str(v if kind == 'const' else [x for _, x in v])[:200]}, not a slider or component. To try other values, make it a Slider"
                         if plain else f"{n} is a list of several components. Name one of them")
            return None
        if n in g.alias: return g.alias[n]
        for L in ([n] if n in ids else [], [m for m in ids if m.lower() == n.lower()], [m for m in controls if str(g.nodes[m].get("nick", "")).lower() == n.lower()]):
            if len(L) == 1: return L[0]
            if L: wrong.append(f"{n} can mean {', '.join(L)}: use one of these names"); return None
        wrong.append(f"Unknown: {n}. Controls: {', '.join(controls)}. Others: {', '.join(m for m in ids if m not in controls and not m.endswith('_value'))}")

    names = [pick(n.split(".")[0]) for n in names]      # "cross.A" shows cross
    tries = {pick(n): v for n, v in (set or {}).items()}
    if len(tries) < len(set or {}) and not wrong: wrong.append("Two of these names are the same control")
    for n, v in tries.items():
        if n is None: continue
        if n not in controls: wrong.append(f"{n} is not a control. Only sliders and toggles can be tried: {', '.join(controls)}")
        elif controls[n] == "toggle" and not isinstance(v, bool): wrong.append(f"{n} is a toggle: use True or False")
        elif controls[n] == "slider" and (isinstance(v, bool) or not isinstance(v, (int, float)) or not math.isfinite(v)): wrong.append(f"{n} is a slider: use a plain number")
    if wrong: return Report(("NOT TRIED, nothing was changed. " if set else "") + "\n".join(wrong))
    r = await _ask(where["doc"], {"set": {ids[n]: v for n, v in tries.items()}}, names)
    name = {i: n for n, i in ids.items()}
    say = {"paused": _PAUSED, "other document": _OTHER, "gone": "No longer on the canvas: " + ", ".join(name[i] for i in r.get("gone", [])),
           "reached": "This would also run components the user added, with a value they did not choose:\n" + _wires(r.get("reached", []), b)}
    if r.get("stop"): return Report(("NOT TRIED, nothing was changed. " if tries else "NOT CHECKED. ") + say.get(r["stop"], "No Grasshopper document is open any more."))
    if r.get("crash") == _BUSY: return Report(("NOT TRIED, nothing was changed. " if tries else "NOT CHECKED. ") + _BUSY)
    t = "THE CHECK FAILED: " + r["crash"] if r.get("crash") else _text_of(r, g, ids, names)
    if not tries: return Report(t)
    if "doc" not in r: return Report(f"It is NOT KNOWN whether {', '.join(tries)} was tried or put back: the answer was lost. Tell the user to look at it.\n{t}")
    got = {n: r["applied"][ids[n]] for n in tries if ids[n] in r.get("applied", {})}       # what Grasshopper made of it
    tried = ", ".join(f"{n}={int(x) if isinstance(x, float) and x == int(x) else x}" + ("" if x == tries[n] else f" (asked for {tries[n]})") for n, x in got.items())
    head = f"TRIED {tried}"
    if r.get("crash"): head = "THE TRIAL FAILED, so it shows nothing about these values"
    if "not_restored" not in r: return Report(f"{head}. It is NOT KNOWN whether the controls were put back. Tell the user to look at them.\n{t}")
    if r["not_restored"]: return Report(f"{head}. COULD NOT PUT BACK: {', '.join(name[i] for i in r['not_restored'])}. Tell the user.\n{t}")
    late = "".join(f"\nAFTER PUTTING BACK: {n}: {'; '.join(e)}" for n, e in r.get("after", {}).items())
    if late: late += "\nThe values are back, but the definition did not come out clean. Call gh.check()."
    return Report(f"{head} (now put back):{late}\n{t}")
