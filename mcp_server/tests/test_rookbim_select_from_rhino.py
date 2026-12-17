"""Unit tests for rookbim_select_from_rhino and levels/colorPolicy pass-through."""

from __future__ import annotations

import datetime as dt
import os
import sys

import pytest

sys.path.insert(0, os.path.join(os.path.dirname(__file__), "..", "src"))

from rook import rookbim_export_to_rhino as export_workflow
from rook import rookbim_select_from_rhino as select_workflow
from rook import server
from rook.targeting import RhinoToolPolicy, policy_for_tool


@pytest.mark.asyncio
async def test_select_from_rhino_schema_and_policy():
    tools = {t.name: t for t in await server.list_tools()}
    schema = tools["rookbim_select_from_rhino"].inputSchema
    assert schema["required"] == []
    assert schema["additionalProperties"] is False
    assert set(schema["properties"]) == {"objectIds", "verifyDocumentKey", "port", "session"}
    assert policy_for_tool("rookbim_select_from_rhino") == RhinoToolPolicy(True, "mutate")


def test_build_export_request_forwards_levels_and_color_policy(monkeypatch, tmp_path):
    monkeypatch.setenv("TEMP", str(tmp_path))
    now = dt.datetime(2026, 12, 15, 13, 0, 0)
    request, _ = export_workflow.build_export_request(
        {
            "preset": "structural",
            "levels": ["L1", "L2"],
            "colorPolicy": "by_category",
        },
        now=now,
    )
    assert request["levels"] == ["L1", "L2"]
    assert request["colorPolicy"] == "by_category"


@pytest.mark.asyncio
async def test_select_from_rhino_reads_current_selection_and_selects_in_revit():
    calls = []

    async def fake_call_rhino(path, method="GET", payload=None, *, port=None):
        calls.append((path, method, payload, port))
        if path == "/selection":
            return {
                "success": True,
                "data": {"objects": [{"id": "rh-1"}, {"id": "rh-nonrevit"}]},
            }
        if path == "/usertext/object-get":
            if payload["id"] == "rh-1":
                return {
                    "success": True,
                    "data": {
                        "userStrings": {
                            "rook.source": "revit",
                            "revit.uniqueId": "uid-col-1",
                            "revit.elementId": "312540",
                            "revit.documentKey": "saved-document-v1:" + "a" * 64,
                            "revit.category": "Structural Columns",
                            "revit.family": "W-Wide Flange-Column",
                            "revit.type": "W12X65",
                            "revit.level": "Level 2",
                        }
                    },
                }
            return {"success": True, "data": {"userStrings": {}}}
        if path == "/bim/active-document":
            return {
                "success": True,
                "data": {
                    "document": {
                        "documentKey": "saved-document-v1:" + "a" * 64,
                        "documentKeySource": "revit_creation_guid_document_path_v1",
                        "guid": None,
                        "guidSource": "unavailable",
                        "title": "Snowdon Towers Sample Structural",
                        "path": "C:\\Samples\\Snowdon.rvt",
                    }
                },
            }
        if path == "/bim/select-elements":
            return {"success": True, "data": {"selectedCount": len(payload["identities"])}}
        raise AssertionError(path)

    result = await select_workflow.select_from_rhino({"port": 9950}, fake_call_rhino)

    assert result["success"] is True
    assert result["provenanceVerified"] is True
    assert result["selectedRevitCount"] == 1
    assert result["matchedRhinoObjectCount"] == 1
    assert result["skippedNonRevitCount"] == 1
    ident = result["identities"][0]
    assert ident["uniqueId"] == "uid-col-1"
    assert ident["elementId"] == 312540
    assert ident["documentKey"] == "saved-document-v1:" + "a" * 64
    assert ident["documentGuid"] is None
    assert ident["documentGuidSource"] == "unavailable"
    assert ident["confidence"] == "exact"
    assert calls[-1][0] == "/bim/select-elements"


@pytest.mark.asyncio
async def test_select_from_rhino_refuses_document_key_mismatch():
    calls = []

    async def fake_call_rhino(path, method="GET", payload=None, *, port=None):
        calls.append(path)
        if path == "/usertext/object-get":
            return {
                "success": True,
                "data": {
                    "userStrings": {
                        "rook.source": "revit",
                        "revit.uniqueId": "uid-1",
                        "revit.elementId": "101",
                        "revit.documentKey": "saved-document-v1:" + "1" * 64,
                    }
                },
            }
        if path == "/bim/active-document":
            return {
                "success": True,
                "data": {
                    "document": {
                        "documentKey": "saved-document-v1:" + "2" * 64,
                        "documentKeySource": "revit_creation_guid_document_path_v1",
                        "guid": None,
                        "guidSource": "unavailable",
                        "title": "OtherModel",
                    }
                },
            }
        raise AssertionError(f"Should not have called {path}")

    result = await select_workflow.select_from_rhino({"objectIds": ["rh-1"]}, fake_call_rhino)

    assert result["success"] is False
    assert result["error"] == "document_mismatch"
    assert "/bim/select-elements" not in calls


@pytest.mark.asyncio
async def test_select_from_rhino_refuses_missing_provenance_when_verified():
    calls = []

    async def fake_call_rhino(path, method="GET", payload=None, *, port=None):
        calls.append(path)
        if path == "/usertext/object-get":
            return {
                "success": True,
                "data": {
                    "userStrings": {
                        "rook.source": "revit",
                        "revit.uniqueId": "uid-legacy",
                        "revit.elementId": "101",
                    }
                },
            }
        if path == "/bim/active-document":
            return {
                "success": True,
                "data": {
                    "document": {
                        "documentKey": "saved-document-v1:" + "a" * 64,
                        "documentKeySource": "revit_creation_guid_document_path_v1",
                        "guid": None,
                        "guidSource": "unavailable",
                        "title": "Snowdon",
                    }
                },
            }
        raise AssertionError(f"Should not have called {path}")

    result = await select_workflow.select_from_rhino({"objectIds": ["rh-1"]}, fake_call_rhino)

    assert result["success"] is False
    assert result["error"] == "missing_document_provenance"
    assert result["missingObjectIds"] == ["rh-1"]
    assert "/bim/select-elements" not in calls


@pytest.mark.asyncio
async def test_select_from_rhino_legacy_unverified_and_int64_overflow():
    async def fake_call_rhino(path, method="GET", payload=None, *, port=None):
        if path == "/usertext/object-get":
            return {
                "success": True,
                "data": {
                    "userStrings": {
                        "rook.source": "revit",
                        "revit.uniqueId": "uid-64bit",
                        "revit.elementId": "3000000000",
                    }
                },
            }
        if path == "/bim/active-document":
            return {
                "success": True,
                "data": {
                    "document": {
                        "documentKey": None,
                        "documentKeySource": "unavailable",
                        "guid": "11111111-1111-1111-1111-111111111111",
                        "guidSource": "revit_persistent_guid",
                        "title": "RevitServerModel",
                    }
                },
            }
        if path == "/bim/select-elements":
            return {"success": True, "data": {"selectedCount": 1}}
        raise AssertionError(path)

    result = await select_workflow.select_from_rhino(
        {"objectIds": ["rh-1"], "verifyDocumentKey": False},
        fake_call_rhino,
    )

    assert result["success"] is True
    assert result["provenanceVerified"] is False
    ident = result["identities"][0]
    assert ident["elementId"] is None
    assert ident["uniqueId"] == "uid-64bit"
    assert ident["documentKey"] is None
    assert ident["documentGuid"] == "11111111-1111-1111-1111-111111111111"
    assert ident["documentGuidSource"] == "revit_persistent_guid"
    assert ident["confidence"] == "inferred"


@pytest.mark.asyncio
async def test_select_from_rhino_aborts_on_metadata_read_failure():
    calls = []

    async def fake_call_rhino(path, method="GET", payload=None, *, port=None):
        calls.append(path)
        if path == "/selection":
            return {"success": True, "data": {"objects": [{"id": "rh-1"}, {"id": "rh-2"}]}}
        if path == "/usertext/object-get":
            if payload["id"] == "rh-1":
                return {"success": False, "data": "timeout"}
            return {
                "success": True,
                "data": {"userStrings": {"rook.source": "revit", "revit.uniqueId": "uid-2"}},
            }
        raise AssertionError(path)

    result = await select_workflow.select_from_rhino({}, fake_call_rhino)

    assert result["success"] is False
    assert result["error"] == "metadata_read_failed"
    assert result["failedReads"][0]["rhinoObjectId"] == "rh-1"
    assert "/bim/select-elements" not in calls


@pytest.mark.asyncio
async def test_select_from_rhino_opt_out_never_claims_verified_even_when_stamps_match():
    doc_key = "saved-document-v1:" + "a" * 64

    async def fake_call_rhino(path, method="GET", payload=None, *, port=None):
        if path == "/usertext/object-get":
            return {
                "success": True,
                "data": {
                    "userStrings": {
                        "rook.source": "revit",
                        "revit.uniqueId": "uid-1",
                        "revit.elementId": "101",
                        "revit.documentKey": doc_key,
                    }
                },
            }
        if path == "/bim/active-document":
            return {
                "success": True,
                "data": {
                    "document": {
                        "documentKey": doc_key,
                        "documentKeySource": "revit_creation_guid_document_path_v1",
                        "guid": None,
                        "guidSource": "unavailable",
                        "title": "Snowdon",
                    }
                },
            }
        if path == "/bim/select-elements":
            return {"success": True, "data": {"selectedCount": 1}}
        raise AssertionError(path)

    result = await select_workflow.select_from_rhino(
        {"objectIds": ["rh-1"], "verifyDocumentKey": False},
        fake_call_rhino,
    )

    assert result["success"] is True
    assert result["provenanceVerified"] is False
    assert result["identities"][0]["confidence"] == "inferred"


@pytest.mark.asyncio
async def test_select_from_rhino_handles_empty_selection():
    async def fake_call_rhino(path, method="GET", payload=None, *, port=None):
        return {"success": True, "data": {"objects": []}}

    result = await select_workflow.select_from_rhino({}, fake_call_rhino)
    assert result["success"] is False
    assert result["error"] == "no_rhino_selection"


@pytest.mark.asyncio
async def test_select_from_rhino_enforces_batch_limit_on_implicit_selection():
    calls = []

    async def fake_call_rhino(path, method="GET", payload=None, *, port=None):
        calls.append(path)
        if path == "/selection":
            return {
                "success": True,
                "data": {"objects": [{"id": f"rh-{i}"} for i in range(1001)]},
            }
        raise AssertionError(f"Should not have called {path}")

    result = await select_workflow.select_from_rhino({}, fake_call_rhino)
    assert result["success"] is False
    assert result["error"] == "selection_limit_exceeded"
    assert result["count"] == 1001
    assert result["limit"] == 1000
    assert calls == ["/selection"]
