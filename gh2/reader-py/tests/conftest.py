"""Shared test setup.

Tests that need the frozen bundle read its location from the environment
variable ROOK_GH2_FIXTURES. Without it they are skipped with that reason, and
the tests that need no files still run.
"""

import json
import os
import sys

import pytest

HERE = os.path.dirname(os.path.abspath(__file__))
PACKAGE_ROOT = os.path.dirname(HERE)
for _p in (PACKAGE_ROOT, HERE):
    if _p not in sys.path:
        sys.path.insert(0, _p)

SKIP_REASON = "ROOK_GH2_FIXTURES is not set: this test needs the frozen bundle"


def bundle_root():
    root = os.environ.get("ROOK_GH2_FIXTURES")
    if not root:
        return None
    return root


def bundle_path(*parts):
    return os.path.join(bundle_root(), *parts)


def load_json(*parts):
    with open(bundle_path(*parts), "rb") as f:
        return json.loads(f.read().decode("utf-8"))


def read_bytes(*parts):
    with open(bundle_path(*parts), "rb") as f:
        return f.read()


_INDEX = None


def bundle_index():
    """The bundle's index.json, or None when the bundle is not available."""
    global _INDEX
    if bundle_root() is None:
        return None
    if _INDEX is None:
        _INDEX = load_json("index.json")
    return _INDEX


def cases(kind):
    """Parameters for one of the index's lists; one skipped placeholder without the bundle."""
    index = bundle_index()
    if index is None:
        return [pytest.param(None, id="needs-bundle", marks=pytest.mark.skip(reason=SKIP_REASON))]
    out = []
    for case in index[kind]:
        if kind == "fixtures":
            ident = os.path.basename(case["file"])[:16]
        else:
            ident = case["id"]
        out.append(pytest.param(case, id=ident))
    return out


needs_bundle = pytest.mark.skipif(bundle_root() is None, reason=SKIP_REASON)

_CACHE = {}


def limits_named(relative):
    """A limits file of the bundle by its path relative to the bundle root."""
    if relative not in _CACHE:
        _CACHE[relative] = load_json(*relative.split("/"))
    return _CACHE[relative]


def default_limits():
    return limits_named("contract/limits.json")


def table():
    return limits_named("contract/examined-types-table.json")
