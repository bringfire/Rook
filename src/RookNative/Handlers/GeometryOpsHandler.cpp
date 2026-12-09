// GeometryOpsHandler.cpp
//
// POST /delete    — Delete objects by ID
// POST /transform — Move, rotate, scale, mirror objects
// POST /copy      — Copy objects with optional offset
// POST /undo      — Undo last action
// POST /redo      — Redo last undone action

#include "stdafx.h"
#include "Handlers/GeometryOpsHandler.h"
#include "Infrastructure/UndoScope.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/WriteResult.h"
#include "Models/DocumentHelpers.h"
#include "Serialization/RhinoSerializer.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

namespace Rook {
namespace Handlers {

// ─── POST /delete ───────────────────────────────────────────────────

void HandleDelete(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    // Parse IDs on worker thread
    std::vector<ON_UUID> ids;
    try
    {
        ids = ParseUuids(body, "ids");
    }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendError(res, ex.what());
        return;
    }

    if (ids.empty())
    {
        CRookServer::SendError(res, "No object IDs provided");
        return;
    }

    // `includeHidden` is an opt-in, default false. Without it an object in
    // hidden mode is refused, as CRhinoDoc::DeleteObject refuses it, and the
    // response says why. With it, a hidden object named by id is deleted. It
    // never overrides a lock.
    //
    // "Hidden" here is the object's own mode (Hide/Show). An object in normal
    // mode on a layer that is turned off is not hidden in that sense: Rhino
    // deletes it by id without any opt-in, and so does this handler.
    bool includeHidden = false;
    if (body.contains("includeHidden"))
    {
        if (!body["includeHidden"].is_boolean())
        {
            nlohmann::json err = {
                {"errorCode", "invalid_input"},
                {"errorMessage", "'includeHidden' must be a boolean"},
            };
            CRookServer::SendErrorData(res, err);
            return;
        }
        includeHidden = body["includeHidden"].get<bool>();
    }

    std::string expectedLayerId;
    if (body.contains("expectedLayerId"))
    {
        if (!body["expectedLayerId"].is_string() || body["expectedLayerId"].get<std::string>().empty())
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", "'expectedLayerId' must be a non-empty UUID string"},
            });
            return;
        }
        expectedLayerId = body["expectedLayerId"].get<std::string>();
    }

    std::vector<std::pair<std::string, std::string>> expectedUserStrings;
    if (body.contains("expectedUserStrings"))
    {
        if (!body["expectedUserStrings"].is_object())
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", "'expectedUserStrings' must be a JSON object of non-empty strings"},
            });
            return;
        }
        for (auto it = body["expectedUserStrings"].begin(); it != body["expectedUserStrings"].end(); ++it)
        {
            if (it.key().empty() || !it.value().is_string() || it.value().get<std::string>().empty())
            {
                CRookServer::SendErrorData(res, {
                    {"errorCode", "invalid_input"},
                    {"errorMessage", "'expectedUserStrings' keys and values must be non-empty strings"},
                });
                return;
            }
            expectedUserStrings.emplace_back(it.key(), it.value().get<std::string>());
        }
    }

    const StrictDocRequest strictReq = ParseStrictDocRequest(req, &body);
    const std::string liveGenId = CRookServer::Instance().HostGenerationId();

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [strictReq, liveGenId, includeHidden, expectedLayerId, expectedUserStrings = std::move(expectedUserStrings), ids = std::move(ids)]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDocStrict(strictReq, liveGenId);
        UndoScope undo(pDoc, L"Delete Objects");

        int expectedLayerIdx = -1;
        bool hasExpectedLayer = !expectedLayerId.empty();
        if (hasExpectedLayer)
            expectedLayerIdx = FindLayerIndexByUuid(pDoc, expectedLayerId);

        int deletedCount = 0;
        int hiddenDeletedCount = 0;
        int hiddenRefusedCount = 0;
        int requestedCount = static_cast<int>(ids.size());
        std::vector<std::string> failedIds;
        nlohmann::json failureReasons = nlohmann::json::object();

        // An object's own mode is normal, locked or hidden; a locked layer
        // locks its objects without changing their mode.
        auto onLockedLayer = [pDoc](const CRhinoObject* obj) -> bool
        {
            const int layerIdx = obj->Attributes().m_layer_index;
            return layerIdx >= 0 && layerIdx < pDoc->m_layer_table.LayerCount() &&
                pDoc->m_layer_table[layerIdx].IsLocked();
        };

        auto matchesOwnership = [&](const CRhinoObject* obj) -> bool
        {
            if (hasExpectedLayer)
            {
                if (expectedLayerIdx < 0 || obj->Attributes().m_layer_index != expectedLayerIdx)
                    return false;
            }
            for (const auto& kv : expectedUserStrings)
            {
                ON_wString actualVal;
                if (!obj->Attributes().GetUserString(Utf8ToWide(kv.first), actualVal) ||
                    WideToUtf8(actualVal) != kv.second)
                {
                    return false;
                }
            }
            return true;
        };

        for (const auto& uuid : ids)
        {
            // Why this id was not deleted: "not_found", "ownership_mismatch", "hidden", "locked"
            // or "not_deletable".
            std::string reason;

            const CRhinoObject* obj = pDoc->LookupObject(uuid);
            if (!obj || obj->IsDeleted())
            {
                reason = "not_found";
            }
            else if ((hasExpectedLayer || !expectedUserStrings.empty()) && !matchesOwnership(obj))
            {
                reason = "ownership_mismatch";
            }
            else if (obj->Attributes().Mode() == ON::hidden_object)
            {
                // CRhinoDoc::DeleteObject refuses an object in hidden mode
                // unless bIgnoreModes is true. bIgnoreModes would also
                // override a layer lock, and includeHidden is consent to
                // delete a hidden object, not a locked or a reference one, so
                // those are refused first. Checking them before the opt-in
                // also keeps the "pass includeHidden" hint from being given
                // for an object that includeHidden would not delete.
                if (onLockedLayer(obj))
                {
                    reason = "locked";
                }
                else if (obj->IsReference())
                {
                    // Worksession reference objects cannot be modified.
                    reason = "not_deletable";
                }
                else if (!includeHidden)
                {
                    reason = "hidden";
                    ++hiddenRefusedCount;
                }
                else if (pDoc->DeleteObject(CRhinoObjRef(obj), true, true))
                {
                    ++deletedCount;
                    ++hiddenDeletedCount;
                }
                else
                {
                    reason = "not_deletable";
                }
            }
            else if (pDoc->DeleteObject(CRhinoObjRef(obj), true))
            {
                ++deletedCount;
            }
            else
            {
                const bool locked =
                    obj->Attributes().Mode() == ON::locked_object || onLockedLayer(obj);
                reason = locked ? "locked" : "not_deletable";
            }

            if (!reason.empty())
            {
                const std::string id = UuidToString(uuid);
                failedIds.push_back(id);
                failureReasons[id] = reason;
            }
        }

        WriteResult wr;
        wr.success = (deletedCount > 0);
        wr.data["deletedCount"] = deletedCount;
        wr.data["requestedCount"] = requestedCount;
        if (includeHidden)
            wr.data["hiddenDeletedCount"] = hiddenDeletedCount;
        if (!failedIds.empty())
        {
            wr.data["failedIds"] = failedIds;
            wr.data["failureReasons"] = std::move(failureReasons);
        }
        if (hiddenRefusedCount > 0)
        {
            wr.data["hint"] = std::to_string(hiddenRefusedCount) +
                (hiddenRefusedCount == 1 ? " object was" : " objects were") +
                " not deleted because " +
                (hiddenRefusedCount == 1 ? "it is" : "they are") +
                " hidden (mode \"hidden\" in rhino_objects). "
                "Pass includeHidden: true to delete hidden objects by id.";
        }

        if (deletedCount > 0)
            pDoc->Redraw();

        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendErrorData(res, result.data);
    }
    catch (const StrictDocError& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", ex.code},
            {"error", ex.what()},
        });
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /transform ────────────────────────────────────────────────

void HandleTransform(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    // Parse on worker thread
    std::vector<ON_UUID> ids;
    std::string operation;
    try
    {
        ids = ParseUuids(body, "ids");
        if (!body.contains("operation") || !body["operation"].is_string())
            throw std::invalid_argument("Missing required field: operation");
        operation = body["operation"].get<std::string>();
    }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendError(res, ex.what());
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, ids = std::move(ids), operation, body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Transform Objects");

        // Build the transform matrix based on operation type
        ON_Xform xform = ON_Xform::IdentityTransformation;

        if (IEquals(operation, "move"))
        {
            ON_3dVector vec = ParseVector3d(body, "vector");
            xform = ON_Xform::TranslationTransformation(vec);
        }
        else if (IEquals(operation, "rotate"))
        {
            double angleDeg = body.value("angle", 0.0);
            double angleRad = angleDeg * (ON_PI / 180.0);
            ON_3dVector axis = ParseVector3dOrDefault(body, "axis", ON_3dVector(0, 0, 1));
            ON_3dPoint center = ParsePoint3dOrDefault(body, "center", ON_3dPoint::Origin);
            xform.Rotation(angleRad, axis, center);
        }
        else if (IEquals(operation, "scale"))
        {
            double factor = body.value("factor", 1.0);
            ON_3dPoint center = ParsePoint3dOrDefault(body, "center", ON_3dPoint::Origin);
            xform = ON_Xform::ScaleTransformation(center, factor);
        }
        else if (IEquals(operation, "mirror"))
        {
            ON_3dPoint planeOrigin = ParsePoint3dOrDefault(body, "planeOrigin", ON_3dPoint::Origin);
            ON_3dVector planeNormal = ParseVector3dOrDefault(body, "planeNormal", ON_3dVector(1, 0, 0));
            xform.Mirror(planeOrigin, planeNormal);
        }
        else
        {
            throw std::invalid_argument("Unknown transform operation: " + operation);
        }

        int transformedCount = 0;
        nlohmann::json resultIds = nlohmann::json::array();

        for (const auto& uuid : ids)
        {
            const CRhinoObject* obj = pDoc->LookupObject(uuid);
            if (!obj)
                continue;

            CRhinoObjRef objRef(obj);
            // CRhinoObjRef overload: (objRef, xform, bDeleteOriginal, bIgnoreModes, bAddHistory)
            // bDeleteOriginal=true → in-place transform (delete original, add transformed copy)
            // bIgnoreModes=false → respect locked/hidden state
            // bAddHistory=true → enable transform history for undo
            if (pDoc->TransformObject(objRef, xform, true, false, true))
            {
                ++transformedCount;
                resultIds.push_back(UuidToString(uuid));
            }
        }

        WriteResult wr;
        wr.success = (transformedCount > 0);
        wr.data["transformedCount"] = transformedCount;
        wr.data["operation"] = operation;
        wr.data["ids"] = std::move(resultIds);

        if (transformedCount > 0)
            pDoc->Redraw();

        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendErrorData(res, result.data);
    }
    catch (const StrictDocError& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", ex.code},
            {"error", ex.what()},
        });
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /copy ─────────────────────────────────────────────────────

void HandleCopy(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::vector<ON_UUID> ids;
    try
    {
        ids = ParseUuids(body, "ids");
    }
    catch (const std::invalid_argument& ex)
    {
        CRookServer::SendError(res, ex.what());
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, ids = std::move(ids), body]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Copy Objects");

        // Offset defaults to zero (in-place copy)
        ON_3dVector offset(0, 0, 0);
        if (body.contains("offset"))
            offset = ParseVector3d(body, "offset");

        ON_Xform translation = ON_Xform::TranslationTransformation(offset);

        int copiedCount = 0;
        nlohmann::json copies = nlohmann::json::array();

        for (const auto& uuid : ids)
        {
            const CRhinoObject* obj = pDoc->LookupObject(uuid);
            if (!obj)
                continue;

            // const CRhinoObject* overload returns the new object pointer.
            // Params: (obj, xform, bCopy=true, bQuiet=false, bHistory=false)
            // bCopy=true → creates a transformed duplicate, original stays intact.
            CRhinoObject* newObj = pDoc->TransformObject(obj, translation, true, false, false);
            if (newObj)
            {
                ++copiedCount;
                nlohmann::json pair;
                pair["originalId"] = UuidToString(uuid);
                pair["newId"] = UuidToString(newObj->Attributes().m_uuid);
                copies.push_back(std::move(pair));
            }
        }

        WriteResult wr;
        wr.success = (copiedCount > 0);
        wr.data["copiedCount"] = copiedCount;
        wr.data["copies"] = std::move(copies);

        if (copiedCount > 0)
            pDoc->Redraw();

        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendError(res, "No objects copied");
    }
    catch (const StrictDocError& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", ex.code},
            {"error", ex.what()},
        });
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /undo ─────────────────────────────────────────────────────

void HandleUndo(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        WriteResult wr;

        if (pDoc->Undo())
        {
            wr.success = true;
            wr.data = "Undo successful";
            pDoc->Redraw();
        }
        else
        {
            wr.success = false;
            wr.data = "Nothing to undo";
        }
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendError(res, result.data.get<std::string>());
    }
    catch (const StrictDocError& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", ex.code},
            {"error", ex.what()},
        });
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /redo ─────────────────────────────────────────────────────

void HandleRedo(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        WriteResult wr;

        if (pDoc->Redo())
        {
            wr.success = true;
            wr.data = "Redo successful";
            pDoc->Redraw();
        }
        else
        {
            wr.success = false;
            wr.data = "Nothing to redo";
        }
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendError(res, result.data.get<std::string>());
    }
    catch (const StrictDocError& ex)
    {
        CRookServer::SendErrorData(res, {
            {"errorCode", ex.code},
            {"error", ex.what()},
        });
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

} // namespace Handlers
} // namespace Rook
