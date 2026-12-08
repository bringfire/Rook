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


def _harvest_companion_dispatch_names(pkg_dir: str, server_tree: ast.AST) -> set[str]:
    """Harvest static dispatch declarations anchored strictly to `pkg_dir`."""
    names: set[str] = set()

    routes_path = os.path.join(pkg_dir, "mcp_bridge_routes.py")
    if os.path.isfile(routes_path):
        names.update(_extract_module_var_strings(routes_path, "MCP_BRIDGE_ROUTES"))

    handlers_dir = os.path.join(pkg_dir, "handlers")
    if os.path.isdir(handlers_dir):
        for entry in sorted(os.listdir(handlers_dir)):
            if entry.endswith(".py"):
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
