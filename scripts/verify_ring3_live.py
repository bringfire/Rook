"""Ring 3 Live Rhino 8 & Rhino 9 Verification Harness for Rook 2.0 Milestone 3.

Runs non-destructively on an isolated `_ROOK_RING3_SCRATCH` layer using strict
per-instance `session` targeting and cleans up all scratch objects/layers in `finally:`.

Usage:
    python scripts/verify_ring3_live.py --target rhino8|rhino9|both [--live-provider]
"""

from __future__ import annotations

import argparse
import asyncio
import json
import pathlib
import sys
import tempfile
from typing import Any

REPO_ROOT = pathlib.Path(__file__).resolve().parents[1]
SRC_DIR = REPO_ROOT / "mcp_server" / "src"
if str(SRC_DIR) not in sys.path:
    sys.path.insert(0, str(SRC_DIR))

from rook.server import call_tool  # noqa: E402

SCRATCH_LAYER = "_ROOK_RING3_SCRATCH"


async def _mcp(name: str, arguments: dict[str, Any]) -> Any:
    res = await call_tool(name, arguments)
    if not res:
        raise RuntimeError(f"{name} returned empty MCP response")
    txt = str(res[0].text)
    if txt.startswith("Error:"):
        raise RuntimeError(f"{name} failed: {txt}")
    return json.loads(txt)


async def _rhino_http(port: int, endpoint: str, method: str = "GET", data: dict[str, Any] | None = None) -> dict[str, Any]:
    from rook.bridge import call_rhino

    return await call_rhino(endpoint, method=method, data=data, port=port)


async def _verify_single_host(
    inst: dict[str, Any],
    *,
    live_provider: bool,
) -> dict[str, Any]:
    major = int(inst["rhinoMajorVersion"])
    session = str(inst["session"])
    port = int(inst["port"])
    label = f"Rhino {major} ({session} @ :{port})"
    print(f"\n=== Ring 3 Verification: {label} ===")

    ping = await _mcp("rhino_ping", {"session": session})
    assert ping == "pong", f"Unexpected ping response: {ping!r}"

    doc_before = await _rhino_http(port, "/document", method="GET")
    before_count = int((doc_before.get("data") or {}).get("objectCount", 0))
    doc_sn = int((doc_before.get("data") or {}).get("documentSerialNumber", 0))
    host_gen = str((doc_before.get("data") or {}).get("hostGenerationId") or "")

    with tempfile.TemporaryDirectory(prefix=f"rook_ring3_r{major}_") as tmp_dir:
        tmp_root = pathlib.Path(tmp_dir)
        (tmp_root / ".rook").mkdir(parents=True, exist_ok=True)
        created_ids: list[str] = []
        extra_scratch_ids: list[str] = []

        try:
            # 1. Create isolated scratch layer + 2 untagged boxes (`Default`-style messy intake)
            await _mcp("rhino_layer_create", {"session": session, "name": SCRATCH_LAYER})
            await _mcp("rhino_layer_current", {"session": session, "name": SCRATCH_LAYER})

            b1 = await _mcp(
                "rhino_create",
                {
                    "session": session,
                    "type": "BOX",
                    "origin": [900.0, 900.0, 0.0],
                    "width": 2.0,
                    "depth": 0.4,
                    "height": 0.6,
                    "layer": SCRATCH_LAYER,
                },
            )
            b2 = await _mcp(
                "rhino_create",
                {
                    "session": session,
                    "type": "BOX",
                    "origin": [905.0, 900.0, 0.0],
                    "width": 2.0,
                    "depth": 0.4,
                    "height": 0.6,
                    "layer": SCRATCH_LAYER,
                },
            )
            id1 = str(b1["id"])
            id2 = str(b2["id"])
            created_ids = [id1, id2]

            # 2. Pillar 3 `rook_classify_and_tag` dry_run + batch apply + baseline initialization
            cls_dry = await _mcp(
                "rook_classify_and_tag",
                {
                    "session": session,
                    "dry_run": True,
                    "ids": [id1, id2],
                    "project_root": str(tmp_root),
                    "use_decision_provider": live_provider,
                },
            )
            assert cls_dry["object_count"] == 2
            confirmations = []
            for c in cls_dry.get("needs_confirmation", []):
                confirmations.append(
                    {
                        "cluster_id": c["cluster_id"],
                        "action": "override",
                        "subsystem": "PrimaryStructure",
                        "role": "Beam",
                        "material_intent": "Glulam_Timber",
                        "category": "StructuralFraming",
                    }
                )
            cls_apply = await _mcp(
                "rook_classify_and_tag",
                {
                    "session": session,
                    "dry_run": False,
                    "ids": [id1, id2],
                    "project_root": str(tmp_root),
                    "use_decision_provider": live_provider,
                    "confirmations": confirmations,
                    "document_serial_number": doc_sn,
                    "expected_host_generation_id": host_gen,
                },
            )
            assert cls_apply["committed_count"] == 2
            print(f"  [PASS] rook_classify_and_tag tagged 2 objects (clusters={cls_apply['cluster_count']})")

            # Stamp a field_note on id1 and initialize baseline checkpoint
            await _rhino_http(
                port,
                "/usertext/object-set-batch",
                method="POST",
                data={
                    "documentSerialNumber": doc_sn,
                    "items": [{"id": id1, "userStrings": {"field_note": "Ring 3 approved beam"}}],
                },
            )
            (tmp_root / ".rook" / "last_reconcile_snapshot.json").unlink(missing_ok=True)
            init_rec = await _mcp(
                "rook_reconcile_changes",
                {
                    "session": session,
                    "dry_run": False,
                    "initialize_baseline": True,
                    "project_root": str(tmp_root),
                },
            )
            assert init_rec["status"] == "baseline_initialized"
            cid_b1 = init_rec["speckle_handoff"]["canonical_id_bindings"][id1]

            # 3. Native Rhino mutations: Copy (tests Copy-Dedup + field_note strip) & Move
            cp_res = await _mcp(
                "rhino_copy",
                {
                    "session": session,
                    "ids": [id1],
                    "offset": [0.0, 4.0, 0.0],
                },
            )
            copy_guid = ""
            for k in ("copyId", "newId", "id"):
                if isinstance(cp_res.get(k), str) and cp_res[k]:
                    copy_guid = cp_res[k]
                    break
            if not copy_guid:
                for list_k in ("copiedIds", "copied", "copies", "results", "objects", "ids"):
                    arr = cp_res.get(list_k)
                    if isinstance(arr, list) and arr:
                        first = arr[0]
                        if isinstance(first, str):
                            copy_guid = first
                        elif isinstance(first, dict):
                            copy_guid = str(first.get("copyId") or first.get("newId") or first.get("id") or "")
                        if copy_guid:
                            break
            if not copy_guid:
                layer_objs = await _mcp("rhino_objects", {"session": session, "layer": SCRATCH_LAYER})
                known = {id1.lower(), id2.lower()}
                for o in layer_objs.get("objects", []):
                    oid = str(o.get("id") or "")
                    if oid and oid.lower() not in known:
                        copy_guid = oid
                        break
            assert copy_guid, f"Could not extract copied GUID from rhino_copy response: {cp_res}"
            extra_scratch_ids.append(copy_guid)

            await _mcp(
                "rhino_transform",
                {
                    "session": session,
                    "ids": [id2],
                    "operation": "move",
                    "vector": [0.25, 0.0, 0.0],
                },
            )

            # Verify CLineageObserver sees sequence progression for this document
            lin_res = await _rhino_http(
                port,
                "/session/lineage",
                method="GET",
                data={"docSn": doc_sn, "sinceSeq": 0},
            )
            assert lin_res.get("success") is True

            # 4. Run `rook_reconcile_changes` and confirm Copy-Dedup + Speckle staged applicationId continuity
            rec_dry = await _mcp(
                "rook_reconcile_changes",
                {
                    "session": session,
                    "dry_run": True,
                    "project_root": str(tmp_root),
                    "use_decision_provider": live_provider,
                },
            )
            assert rec_dry["auto_reconciled"]["counts_by_source"].get("copy_mint", 0) >= 1
            alerts = rec_dry["auto_reconciled"].get("copy_dedup_alerts", [])
            assert any(a["after_uuid"] == copy_guid.lower() and a["stripped_cloned_field_note"] is True for a in alerts)

            rec_apply = await _mcp(
                "rook_reconcile_changes",
                {
                    "session": session,
                    "dry_run": False,
                    "apply_auto_only": True,
                    "project_root": str(tmp_root),
                    "use_decision_provider": live_provider,
                },
            )
            handoff = rec_apply["speckle_handoff"]
            clone_cid = handoff["canonical_id_bindings"][copy_guid.lower()]
            assert clone_cid != cid_b1

            # 5. Verify native /speckle/prepare-publish maps staged speckleApplicationId == rook:canonical_id
            import os

            if os.environ.get("ROOK_INSTALL_ROOT") and os.environ.get("ROOK_DATA_DIR"):
                speckle_root = pathlib.Path(os.environ["ROOK_DATA_DIR"]) / "speckle"
            else:
                speckle_root = pathlib.Path(os.environ["LOCALAPPDATA"]) / "Rook" / "data" / "speckle"
            principals_dir = speckle_root / "principals"
            existing_principals = sorted(
                p for p in principals_dir.iterdir()
                if p.is_dir() and len(p.name) == 32 and all(ch in "0123456789abcdef" for ch in p.name)
            ) if principals_dir.is_dir() else []
            principal_dir = existing_principals[0] if existing_principals else (principals_dir / ("0" * 32))
            stage_dir = principal_dir / "tmp"
            stage_dir.mkdir(parents=True, exist_ok=True)
            stage_name = f"ring3_r{major}_{doc_sn}.3dm"
            staged_file = stage_dir / stage_name
            doc_units = str((doc_before.get("data") or {}).get("units") or "Meters").strip().lower()
            try:
                prep_res = await _rhino_http(
                    port,
                    "/speckle/prepare-publish",
                    method="POST",
                    data={
                        "ids": [id1, id2, copy_guid],
                        "excludeReferences": True,
                        "requireActiveDocument": True,
                        "strictDocumentSerial": True,
                        "documentSerialNumber": doc_sn,
                        "expectedHostGenerationId": host_gen,
                        "expectedDocUnits": doc_units,
                        "maxObjects": 20000,
                        "maxFileBytes": 64 * 1024 * 1024,
                        "dryRunDigestOnly": False,
                        "stagingDir": str(stage_dir),
                        "fileName": stage_name,
                    },
                )
            finally:
                try:
                    staged_file.unlink(missing_ok=True)
                except OSError:
                    pass
                if not existing_principals:
                    try:
                        stage_dir.rmdir()
                        principal_dir.rmdir()
                    except OSError:
                        pass
            assert prep_res.get("success") is True, f"prepare-publish failed: {prep_res}"
            prep_data = prep_res.get("data") or {}
            raw_entries = prep_data.get("objects") or []
            prep_objs = {
                str(o.get("id") or "").lower(): str(o.get("speckleApplicationId") or "").lower()
                for o in raw_entries
                if isinstance(o, dict)
            }
            assert prep_objs.get(id1.lower()) == cid_b1.lower(), f"Expected id1->{cid_b1}, got {prep_objs}"
            assert prep_objs.get(copy_guid.lower()) == clone_cid.lower(), f"Expected clone->{clone_cid}, got {prep_objs}"
            assert prep_objs.get(copy_guid.lower()) != copy_guid.lower()
            print(f"  [PASS] rook_reconcile_changes + copy_mint + /speckle/prepare-publish staged UUID verified")

            # 6. Host-specific GH2 verification on Rhino 9
            gh2_ready = None
            if major >= 9:
                gh2 = await _mcp("gh2_status", {"session": session})
                assert gh2.get("gh2BridgeReady") is True, f"Rhino 9 GH2 bridge not ready: {gh2}"
                gh2_ready = True
                print("  [PASS] Rhino 9 gh2_status ready")

            return {
                "host": label,
                "doc_serial": doc_sn,
                "object_count_before": before_count,
                "copy_mint_verified": True,
                "staged_speckle_application_id_verified": True,
                "gh2_bridge_ready": gh2_ready,
            }
        finally:
            # Clean ALL scratch objects on SCRATCH_LAYER so open Rhino docs are left untouched
            try:
                layer_objs = await _mcp("rhino_objects", {"session": session, "layer": SCRATCH_LAYER, "includeUnlisted": True})
                all_scratch = sorted({str(o["id"]) for o in layer_objs.get("objects", []) if o.get("id")})
            except Exception:
                all_scratch = [oid for oid in (*created_ids, *extra_scratch_ids) if oid and "-" in oid]
            if all_scratch:
                try:
                    await _mcp("rhino_delete", {"session": session, "ids": all_scratch})
                except Exception as exc:
                    print(f"  [WARN] scratch delete issue on {label}: {exc}")
            try:
                await _mcp("rhino_layer_current", {"session": session, "name": "Default"})
                await _mcp("rhino_layer_delete", {"session": session, "name": SCRATCH_LAYER})
            except Exception:
                pass
            doc_after = await _rhino_http(port, "/document", method="GET")
            after_count = int((doc_after.get("data") or {}).get("objectCount", -1))
            if after_count != before_count:
                raise RuntimeError(
                    f"Scratch teardown mismatch on {label}: before={before_count}, after={after_count}"
                )
            print(f"  [CLEAN] Restored exact object count={after_count} on {label}")


async def _run(args: argparse.Namespace) -> int:
    inst_res = await _mcp("rhino_instances", {})
    instances = inst_res.get("instances") or []
    wanted_majors = {8, 9} if args.target == "both" else ({8} if args.target == "rhino8" else {9})
    selected = [i for i in instances if int(i.get("rhinoMajorVersion") or 0) in wanted_majors]
    if not selected:
        print(f"No matching Rhino instances running for --target={args.target}. Found: {len(instances)}")
        return 1

    results = []
    for inst in selected:
        results.append(await _verify_single_host(inst, live_provider=args.live_provider))
    print("\n=== Ring 3 Live Summary ===")
    print(json.dumps(results, indent=2))
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description="Rook 2.0 Ring 3 Live Rhino 8 & Rhino 9 Verification Harness")
    parser.add_argument("--target", choices=("rhino8", "rhino9", "both"), default="both")
    parser.add_argument("--live-provider", action="store_true", help="Also exercise live BYOK DecisionProvider during intake/reconcile")
    args = parser.parse_args()
    return asyncio.run(_run(args))


if __name__ == "__main__":
    raise SystemExit(main())
