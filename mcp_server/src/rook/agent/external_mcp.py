"""LM2G external_mcp public-wire-surface audit (read-only).

Reconciles the advertised public MCP catalog (server.list_tools names) against
the wire-dispatch handler names extracted by static AST parsing of
server._call_tool_dispatch. Standalone diagnostic report -- NOT an execution
profile. Never imports/executes rook.server, instantiates no ToolRegistry,
calls no tool, and mutates no schema/visibility/wire behavior.

Stdlib-only: ast, dataclasses, importlib.util, os (+ the Severity literal).
"""

from __future__ import annotations

import ast
import importlib.util
import os
from collections.abc import Iterable
from dataclasses import dataclass

from rook.agent.capability_record import Severity

_DISPATCH_FUNCTION = "_call_tool_dispatch"

_SEVERITY_BY_CODE: dict[str, Severity] = {
    "advertised_not_dispatchable": "error",
    "handler_not_advertised": "info",
    "empty_catalog": "error",
    "dispatch_function_missing": "error",
    "wire_source_unresolved": "error",
    "multiple_dispatch_matches": "warning",
    "unextractable_case": "warning",
}


@dataclass(frozen=True)
class ExternalMcpFinding:
    code: str
    tool: str
    severity: Severity
    message: str


@dataclass(frozen=True)
class WireDispatchEvidence:
    names: tuple[str, ...]
    findings: tuple[ExternalMcpFinding, ...]


@dataclass(frozen=True)
class ExternalMcpResolution:
    advertised_names: tuple[str, ...]
    wire_dispatch_names: tuple[str, ...]
    findings: tuple[ExternalMcpFinding, ...]


def _finding(code: str, tool: str, message: str) -> ExternalMcpFinding:
    return ExternalMcpFinding(
        code=code, tool=tool, severity=_SEVERITY_BY_CODE[code], message=message
    )


def _sorted_findings(
    findings: Iterable[ExternalMcpFinding],
) -> tuple[ExternalMcpFinding, ...]:
    return tuple(sorted(findings, key=lambda f: (f.code, f.tool, f.severity)))


def _subject_is_name(subject: ast.expr) -> bool:
    return isinstance(subject, ast.Name) and subject.id == "name"


def _string_value(pat: ast.pattern) -> str | None:
    if (
        isinstance(pat, ast.MatchValue)
        and isinstance(pat.value, ast.Constant)
        and isinstance(pat.value.value, str)
    ):
        return pat.value.value
    return None


def _is_wildcard(pat: ast.pattern) -> bool:
    return isinstance(pat, ast.MatchAs) and pat.pattern is None and pat.name is None


def _unextractable(node: ast.AST, reason: str) -> ExternalMcpFinding:
    line = getattr(node, "lineno", -1)
    return _finding(
        "unextractable_case",
        f"line {line}",
        f"Unextractable case ({reason}) at line {line}; skipped.",
    )


def _harvest_case(
    case: ast.match_case,
    names: set[str],
    findings: list[ExternalMcpFinding],
) -> None:
    pat = case.pattern
    if case.guard is not None:
        findings.append(_unextractable(pat, "guarded case"))
        return
    value = _string_value(pat)
    if value is not None:
        names.add(value)
        return
    if isinstance(pat, ast.MatchOr):
        for sub in pat.patterns:
            sub_value = _string_value(sub)
            if sub_value is not None:
                names.add(sub_value)
            else:
                findings.append(_unextractable(sub, "non-string OR sub-pattern"))
        return
    if _is_wildcard(pat):
        return
    findings.append(_unextractable(pat, "non-constant case pattern"))


def _has_meta_tool_dispatch_branch(tree: ast.AST) -> bool:
    """Return True if `call_tool` dispatches `name in META_TOOL_NAMES` to `_handle_meta_tool`."""
    for node in ast.walk(tree):
        if not isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)) or node.name != "call_tool":
            continue
        for sub in ast.walk(node):
            if not isinstance(sub, ast.If):
                continue
            test = sub.test
            if (
                isinstance(test, ast.Compare)
                and isinstance(test.left, ast.Name)
                and test.left.id == "name"
                and len(test.ops) == 1
                and isinstance(test.ops[0], ast.In)
                and len(test.comparators) == 1
                and isinstance(test.comparators[0], ast.Name)
                and test.comparators[0].id in {"META_TOOL_NAMES", "MCP_CAPABILITY_GATEWAY_NAMES"}
            ):
                for call in ast.walk(ast.Module(body=sub.body, type_ignores=[])):
                    if (
                        isinstance(call, ast.Call)
                        and isinstance(call.func, ast.Name)
                        and call.func.id == "_handle_meta_tool"
                    ):
                        return True
    return False


def _extract_literal_strings(expr: ast.expr) -> set[str]:
    """Extract constant string elements from a list/tuple/set/dict-keys/frozenset AST."""
    if isinstance(expr, ast.Call):
        if isinstance(expr.func, ast.Name) and expr.func.id in {"frozenset", "set", "tuple", "list"}:
            if expr.args:
                return _extract_literal_strings(expr.args[0])
        return set()
    if isinstance(expr, (ast.Set, ast.Tuple, ast.List)):
        return {
            elt.value
            for elt in expr.elts
            if isinstance(elt, ast.Constant) and isinstance(elt.value, str)
        }
    if isinstance(expr, ast.Dict):
        return {
            key.value
            for key in expr.keys
            if isinstance(key, ast.Constant) and isinstance(key.value, str)
        }
    return set()


def _extract_module_var_strings(path: str, var_name: str) -> set[str]:
    """Parse a Python source file statically and return literal strings for `var_name`."""
    try:
        with open(path, encoding="utf-8") as handle:
            tree = ast.parse(handle.read())
    except (OSError, SyntaxError):
        return set()

    for node in tree.body:
        if isinstance(node, ast.Assign):
            if any(isinstance(t, ast.Name) and t.id == var_name for t in node.targets):
                return _extract_literal_strings(node.value)
        elif isinstance(node, ast.AnnAssign) and isinstance(node.target, ast.Name) and node.target.id == var_name:
            if node.value is not None:
                return _extract_literal_strings(node.value)
    return set()


def _extract_registered_handler_names_from_file(path: str) -> set[str]:
    """Statically harvest registered tool names from an extracted handler module."""
    try:
        with open(path, encoding="utf-8") as handle:
            tree = ast.parse(handle.read())
    except (OSError, SyntaxError):
        return set()

    names: set[str] = set()
    for node in tree.body:
        if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)):
            for dec in node.decorator_list:
                if isinstance(dec, ast.Call):
                    fn = dec.func
                    fn_name = fn.id if isinstance(fn, ast.Name) else (fn.attr if isinstance(fn, ast.Attribute) else None)
                    if fn_name == "register_handler":
                        names.update(
                            arg.value
                            for arg in dec.args
                            if isinstance(arg, ast.Constant) and isinstance(arg.value, str)
                        )
        elif isinstance(node, ast.Expr) and isinstance(node.value, ast.Call):
            call = node.value
            fn = call.func
            fn_name = fn.id if isinstance(fn, ast.Name) else (fn.attr if isinstance(fn, ast.Attribute) else None)
            if fn_name == "register_handlers" and call.args:
                names.update(_extract_literal_strings(call.args[0]))
        elif isinstance(node, ast.Assign):
            if any(isinstance(t, ast.Name) and t.id == "TOOL_HANDLERS" for t in node.targets):
                names.update(_extract_literal_strings(node.value))
        elif isinstance(node, ast.AnnAssign) and isinstance(node.target, ast.Name) and node.target.id == "TOOL_HANDLERS":
            if node.value is not None:
                names.update(_extract_literal_strings(node.value))
    return names


def _find_dispatch_function(tree: ast.AST) -> ast.AST | None:
    """Return the `_call_tool_dispatch` function node from `tree`, if present."""
    for node in ast.walk(tree):
        if isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef)) and node.name == _DISPATCH_FUNCTION:
            return node
    return None


def _expr_references_name(expr: ast.AST, var_name: str = "name") -> bool:
    return any(isinstance(sub, ast.Name) and sub.id == var_name for sub in ast.walk(expr))


def _iter_unconditional_dispatch_stmts(stmts: list[ast.stmt]):
    """Yield leaf statements in `_call_tool_dispatch` not gated on restricting `name`."""
    for stmt in stmts:
        if isinstance(stmt, ast.If):
            if isinstance(stmt.test, ast.Constant):
                branch = stmt.body if stmt.test.value else stmt.orelse
                yield from _iter_unconditional_dispatch_stmts(branch)
                continue
            if _expr_references_name(stmt.test, "name"):
                continue
            yield from _iter_unconditional_dispatch_stmts(stmt.body)
            yield from _iter_unconditional_dispatch_stmts(stmt.orelse)
        elif isinstance(stmt, (ast.Try, ast.With, ast.AsyncWith)):
            yield from _iter_unconditional_dispatch_stmts(getattr(stmt, "body", []))
            for h in getattr(stmt, "handlers", []):
                yield from _iter_unconditional_dispatch_stmts(h.body)
            yield from _iter_unconditional_dispatch_stmts(getattr(stmt, "orelse", []))
            yield from _iter_unconditional_dispatch_stmts(getattr(stmt, "finalbody", []))
        elif isinstance(stmt, (ast.Match, ast.FunctionDef, ast.AsyncFunctionDef, ast.ClassDef)):
            continue
        else:
            yield stmt


def _is_symbol_ref(node: ast.AST, symbol_name: str) -> bool:
    return (isinstance(node, ast.Name) and node.id == symbol_name) or (
        isinstance(node, ast.Attribute) and node.attr == symbol_name
    )


def _is_table_lookup_on_name(expr: ast.AST, table_name: str) -> bool:
    """Match `<table_name>.get(name)` or `<table_name>[name]`."""
    if (
        isinstance(expr, ast.Call)
        and isinstance(expr.func, ast.Attribute)
        and expr.func.attr == "get"
        and _is_symbol_ref(expr.func.value, table_name)
        and len(expr.args) >= 1
        and isinstance(expr.args[0], ast.Name)
        and expr.args[0].id == "name"
    ):
        return True
    if (
        isinstance(expr, ast.Subscript)
        and _is_symbol_ref(expr.value, table_name)
        and isinstance(expr.slice, ast.Name)
        and expr.slice.id == "name"
    ):
        return True
    return False


def _extract_lookup_var(stmt: ast.stmt, table_name: str) -> str | None:
    """If `stmt` assigns `<var> = <table_name>.get(name)` / `[name]`, return `<var>`."""
    if isinstance(stmt, ast.Assign) and len(stmt.targets) == 1 and isinstance(stmt.targets[0], ast.Name):
        if _is_table_lookup_on_name(stmt.value, table_name):
            return stmt.targets[0].id
    elif isinstance(stmt, ast.AnnAssign) and isinstance(stmt.target, ast.Name) and stmt.value is not None:
        if _is_table_lookup_on_name(stmt.value, table_name):
            return stmt.target.id
    return None


def _has_bridge_route_dispatch(server_tree: ast.AST) -> bool:
    """Return True if `_call_tool_dispatch` looks up `MCP_BRIDGE_ROUTES` by `name` and feeds `dispatch_mcp_bridge_route`."""
    func = _find_dispatch_function(server_tree)
    if func is None:
        return False

    route_vars: set[str] = set()
    for stmt in _iter_unconditional_dispatch_stmts(func.body):
        var = _extract_lookup_var(stmt, "MCP_BRIDGE_ROUTES")
        if var is not None:
            route_vars.add(var)
        for sub in ast.walk(stmt):
            if isinstance(sub, ast.Call) and _is_symbol_ref(sub.func, "dispatch_mcp_bridge_route") and sub.args:
                first_arg = sub.args[0]
                if isinstance(first_arg, ast.Name) and first_arg.id in route_vars:
                    return True
                if _is_table_lookup_on_name(first_arg, "MCP_BRIDGE_ROUTES"):
                    return True
    return False


def _has_tool_handlers_dispatch(server_tree: ast.AST) -> bool:
    """Return True if `_call_tool_dispatch` looks up `TOOL_HANDLERS` by `name` and invokes the handler."""
    func = _find_dispatch_function(server_tree)
    if func is None:
        return False

    handler_vars: set[str] = set()
    for stmt in _iter_unconditional_dispatch_stmts(func.body):
        var = _extract_lookup_var(stmt, "TOOL_HANDLERS")
        if var is not None:
            handler_vars.add(var)
        for sub in ast.walk(stmt):
            if isinstance(sub, ast.Call):
                if isinstance(sub.func, ast.Name) and sub.func.id in handler_vars:
                    return True
                if _is_table_lookup_on_name(sub.func, "TOOL_HANDLERS"):
                    return True
    return False


def _is_main_guard(test: ast.expr) -> bool:
    if (
        isinstance(test, ast.Compare)
        and len(test.ops) == 1
        and isinstance(test.ops[0], ast.Eq)
        and len(test.comparators) == 1
    ):
        left, right = test.left, test.comparators[0]
        return (
            (isinstance(left, ast.Name) and left.id == "__name__" and isinstance(right, ast.Constant) and right.value == "__main__")
            or (isinstance(right, ast.Name) and right.id == "__name__" and isinstance(left, ast.Constant) and left.value == "__main__")
        )
    return False


def _is_non_import_time_guard(test: ast.expr) -> bool:
    if isinstance(test, ast.Name) and test.id == "TYPE_CHECKING":
        return True
    if isinstance(test, ast.Attribute) and test.attr == "TYPE_CHECKING":
        return True
    if isinstance(test, ast.Constant) and test.value is False:
        return True
    return _is_main_guard(test)


def _iter_runtime_import_nodes(stmts: list[ast.stmt]):
    """Yield top-level/startup `Import` and `ImportFrom` nodes (excluding `TYPE_CHECKING`, `__main__`, and defs)."""
    for stmt in stmts:
        if isinstance(stmt, (ast.Import, ast.ImportFrom)):
            yield stmt
        elif isinstance(stmt, ast.If):
            if _is_non_import_time_guard(stmt.test):
                yield from _iter_runtime_import_nodes(stmt.orelse)
            elif isinstance(stmt.test, ast.Constant) and stmt.test.value is True:
                yield from _iter_runtime_import_nodes(stmt.body)
            else:
                yield from _iter_runtime_import_nodes(stmt.body)
                yield from _iter_runtime_import_nodes(stmt.orelse)
        elif isinstance(stmt, (ast.Try, ast.With, ast.AsyncWith)):
            yield from _iter_runtime_import_nodes(getattr(stmt, "body", []))
            for h in getattr(stmt, "handlers", []):
                yield from _iter_runtime_import_nodes(h.body)
            yield from _iter_runtime_import_nodes(getattr(stmt, "orelse", []))
            yield from _iter_runtime_import_nodes(getattr(stmt, "finalbody", []))


def _resolve_local_modules(pkg_dir: str, rel_parts: tuple[str, ...]) -> list[tuple[tuple[str, ...], str, tuple[str, ...]]]:
    """Resolve `rel_parts` inside `pkg_dir` to `(module_key, file_path, current_pkg)` candidates."""
    results: list[tuple[tuple[str, ...], str, tuple[str, ...]]] = []
    if not rel_parts:
        init_path = os.path.join(pkg_dir, "__init__.py")
        if os.path.isfile(init_path):
            results.append((("__init__",), init_path, ()))
        return results

    init_path = os.path.join(pkg_dir, *rel_parts, "__init__.py")
    if os.path.isfile(init_path):
        results.append(((*rel_parts, "__init__"), init_path, rel_parts))
    mod_path = os.path.join(pkg_dir, *rel_parts[:-1], f"{rel_parts[-1]}.py")
    if os.path.isfile(mod_path):
        results.append((rel_parts, mod_path, rel_parts[:-1]))
    return results


def _collect_imported_handler_modules(server_tree: ast.AST, pkg_dir: str) -> set[str]:
    """Collect `<pkg>/handlers/*.py` module stems reachable via startup imports from `server_tree`."""
    root_pkg = os.path.basename(os.path.abspath(pkg_dir))
    handler_stems: set[str] = set()
    visited_keys: set[tuple[str, ...]] = set()
    queue: list[tuple[tuple[str, ...], tuple[str, ...], ast.AST]] = [(("__server__",), (), server_tree)]

    def _normalize_abs_parts(parts: tuple[str, ...]) -> tuple[str, ...] | None:
        if parts and parts[0] == root_pkg:
            return parts[1:]
        return None

    def _enqueue_parts(parts: tuple[str, ...], include_parents: bool = True) -> None:
        if include_parents:
            for k in range(1, len(parts)):
                for cand in _resolve_local_modules(pkg_dir, parts[:k]):
                    _enqueue_resolved(cand)
        for cand in _resolve_local_modules(pkg_dir, parts):
            _enqueue_resolved(cand)

    def _enqueue_resolved(resolved: tuple[tuple[str, ...], str, tuple[str, ...]]) -> None:
        mod_key, file_path, cur_pkg = resolved
        if mod_key[0] == "handlers" and len(mod_key) >= 2:
            handler_stems.add(mod_key[1] if len(mod_key) > 2 else mod_key[-1])
        if mod_key in visited_keys:
            return
        visited_keys.add(mod_key)
        try:
            with open(file_path, encoding="utf-8") as handle:
                sub_tree = ast.parse(handle.read())
        except (OSError, SyntaxError):
            return
        queue.append((mod_key, cur_pkg, sub_tree))

    # Importing `<pkg>.server` executes `<pkg>/__init__.py` first.
    _enqueue_parts((), include_parents=False)

    while queue:
        _, cur_pkg, tree = queue.pop(0)
        if not isinstance(tree, ast.Module):
            continue
        for node in _iter_runtime_import_nodes(tree.body):
            if isinstance(node, ast.Import):
                for alias in node.names:
                    norm = _normalize_abs_parts(tuple(alias.name.split(".")))
                    if norm:
                        _enqueue_parts(norm)
            elif isinstance(node, ast.ImportFrom):
                mod_parts = tuple(node.module.split(".")) if node.module else ()
                if node.level >= 1:
                    up = node.level - 1
                    if up > len(cur_pkg):
                        continue
                    base = cur_pkg[: len(cur_pkg) - up]
                    target_parts = base + mod_parts
                else:
                    norm = _normalize_abs_parts(mod_parts)
                    if norm is None:
                        continue
                    target_parts = norm
                if target_parts:
                    _enqueue_parts(target_parts)
                for alias in node.names:
                    if alias.name != "*":
                        _enqueue_parts((*target_parts, alias.name.split(".", 1)[0]), include_parents=False)

    return handler_stems


def _harvest_companion_dispatch_names(pkg_dir: str, server_tree: ast.AST) -> set[str]:
    """Harvest static dispatch declarations anchored strictly to `pkg_dir`."""
    names: set[str] = set()

    routes_path = os.path.join(pkg_dir, "mcp_bridge_routes.py")
    if _has_bridge_route_dispatch(server_tree) and os.path.isfile(routes_path):
        names.update(_extract_module_var_strings(routes_path, "MCP_BRIDGE_ROUTES"))

    handlers_dir = os.path.join(pkg_dir, "handlers")
    if _has_tool_handlers_dispatch(server_tree) and os.path.isdir(handlers_dir):
        imported_stems = _collect_imported_handler_modules(server_tree, pkg_dir)
        for entry in sorted(os.listdir(handlers_dir)):
            if not entry.endswith(".py"):
                continue
            stem = entry[:-3]
            if stem in imported_stems:
                names.update(_extract_registered_handler_names_from_file(os.path.join(handlers_dir, entry)))

    gateway_path = os.path.join(pkg_dir, "mcp_capability_gateway_contract.py")
    if _has_meta_tool_dispatch_branch(server_tree) and os.path.isfile(gateway_path):
        names.update(_extract_module_var_strings(gateway_path, "MCP_CAPABILITY_GATEWAY_NAMES"))

    return names


def extract_wire_dispatch_evidence_from_source(source: str) -> WireDispatchEvidence:
    """Pure AST extraction of wire-handler names from a source string.

    Locates the function named _call_tool_dispatch and harvests string case
    labels from its `match name:` statement(s). No execution, no imports.
    """
    tree = ast.parse(source)
    func: ast.AST | None = None
    for node in ast.walk(tree):
        if (
            isinstance(node, (ast.FunctionDef, ast.AsyncFunctionDef))
            and node.name == _DISPATCH_FUNCTION
        ):
            func = node
            break
    if func is None:
        return WireDispatchEvidence(
            names=(),
            findings=(
                _finding(
                    "dispatch_function_missing",
                    _DISPATCH_FUNCTION,
                    f"Function '{_DISPATCH_FUNCTION}' not found in source; "
                    f"cannot extract wire handlers.",
                ),
            ),
        )

    name_matches = [
        m
        for m in ast.walk(func)
        if isinstance(m, ast.Match) and _subject_is_name(m.subject)
    ]
    findings: list[ExternalMcpFinding] = []
    if len(name_matches) > 1:
        findings.append(
            _finding(
                "multiple_dispatch_matches",
                _DISPATCH_FUNCTION,
                f"{len(name_matches)} 'match name:' statements in "
                f"'{_DISPATCH_FUNCTION}'; expected exactly one.",
            )
        )

    names: set[str] = set()
    for match in name_matches:
        for case in match.cases:
            _harvest_case(case, names, findings)

    return WireDispatchEvidence(
        names=tuple(sorted(names)),
        findings=_sorted_findings(findings),
    )


def collect_wire_dispatch_evidence(
    module_name: str = "rook.server",
) -> WireDispatchEvidence:
    """Resolve a module's source via find_spec(...).origin and extract evidence.

    Reads the source FILE; never imports/executes the module. Provenance is
    caller-context-dependent: with the worktree importable, find_spec resolves
    the worktree source; under the deployed smoke (empty PYTHONPATH) it resolves
    deployed site-packages.

    A missing spec, a None/missing origin, or a non-file origin yields a
    structured wire_source_unresolved error -- never a raw traceback.
    """
    spec = None
    try:
        spec = importlib.util.find_spec(module_name)
    except (ImportError, AttributeError, ValueError):
        spec = None

    origin = getattr(spec, "origin", None) if spec is not None else None
    if not origin or not os.path.isfile(origin):
        return WireDispatchEvidence(
            names=(),
            findings=(
                _finding(
                    "wire_source_unresolved",
                    module_name,
                    f"Could not resolve a readable source file for module "
                    f"'{module_name}' (origin={origin!r}).",
                ),
            ),
        )

    try:
        with open(origin, encoding="utf-8") as handle:
            source = handle.read()
    except OSError as exc:
        return WireDispatchEvidence(
            names=(),
            findings=(
                _finding(
                    "wire_source_unresolved",
                    module_name,
                    f"Could not read source for module '{module_name}' at "
                    f"{origin!r}: {exc!r}.",
                ),
            ),
        )

    evidence = extract_wire_dispatch_evidence_from_source(source)
    if any(f.code == "dispatch_function_missing" for f in evidence.findings):
        return evidence

    pkg_dir = os.path.dirname(os.path.abspath(origin))
    companion_names = _harvest_companion_dispatch_names(pkg_dir, ast.parse(source))
    if not companion_names:
        return evidence
    merged_names = tuple(sorted(set(evidence.names) | companion_names))
    return WireDispatchEvidence(names=merged_names, findings=evidence.findings)


def reconcile_external_mcp(
    advertised_names: Iterable[str],
    wire_evidence: WireDispatchEvidence,
) -> ExternalMcpResolution:
    """Pure two-set reconcile of advertised catalog vs. wire-dispatch handlers.

    advertised - wire  -> advertised_not_dispatchable (error; the public gate)
    wire - advertised  -> handler_not_advertised (info; NOT a defect)
    empty advertised   -> empty_catalog (error)
    wire_evidence.findings are folded through verbatim.
    """
    advertised = frozenset(advertised_names)
    wire = frozenset(wire_evidence.names)
    findings: list[ExternalMcpFinding] = list(wire_evidence.findings)

    if not advertised:
        findings.append(
            _finding(
                "empty_catalog",
                "",
                "Advertised catalog is empty; the advertised evidence source "
                "is broken.",
            )
        )

    for name in sorted(advertised - wire):
        findings.append(
            _finding(
                "advertised_not_dispatchable",
                name,
                f"Advertised MCP tool '{name}' has no wire-dispatch handler.",
            )
        )
    for name in sorted(wire - advertised):
        findings.append(
            _finding(
                "handler_not_advertised",
                name,
                f"Wire handler '{name}' exists outside the public advertised "
                f"MCP surface (may be intentional).",
            )
        )

    return ExternalMcpResolution(
        advertised_names=tuple(sorted(advertised)),
        wire_dispatch_names=tuple(sorted(wire)),
        findings=_sorted_findings(findings),
    )


def format_external_mcp_report(resolution: ExternalMcpResolution) -> str:
    counts = {"error": 0, "warning": 0, "info": 0}
    for finding in resolution.findings:
        counts[finding.severity] += 1
    lines = [
        f"External MCP audit: {len(resolution.advertised_names)} advertised, "
        f"{len(resolution.wire_dispatch_names)} wire handlers, "
        f"{len(resolution.findings)} findings "
        f"(errors={counts['error']} warnings={counts['warning']} "
        f"info={counts['info']})",
    ]
    for finding in resolution.findings:
        lines.append(
            f"  [{finding.severity}] {finding.code} {finding.tool}: "
            f"{finding.message}"
        )
    return "\n".join(lines)
