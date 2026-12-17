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
    const nlohmann::json body = ParseJsonBody(req);

    auto hasNoNul = [](const std::string& s) -> bool {
        return !s.empty() && s.find('\0') == std::string::npos;
    };
    auto isHexChar = [](char c) -> bool {
        return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    };
    auto hasExactUuidSyntax = [&](const std::string& raw) -> bool {
        std::string s = raw;
        if (s.size() >= 2 && s.front() == '{' && s.back() == '}')
            s = s.substr(1, s.size() - 2);
        if (s.size() == 36)
        {
            for (size_t i = 0; i < 36; ++i)
            {
                if (i == 8 || i == 13 || i == 18 || i == 23)
                {
                    if (s[i] != '-')
                        return false;
                }
                else if (!isHexChar(s[i]))
                {
                    return false;
                }
            }
            return true;
        }
        if (s.size() == 32)
        {
            for (size_t i = 0; i < 32; ++i)
            {
                if (!isHexChar(s[i]))
                    return false;
            }
            return true;
        }
        return false;
    };
    auto parseValidUuidStrict = [&](const std::string& raw, const char* fieldName, ON_UUID& outUuid) -> bool {
        if (!hasNoNul(raw) || !hasExactUuidSyntax(raw))
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", std::string("'") + fieldName + "' must be a non-empty UUID without NUL bytes or trailing garbage"},
            });
            return false;
        }
        outUuid = ON_UuidFromString(raw.c_str());
        if (ON_UuidIsNil(outUuid))
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", std::string("'") + fieldName + "' must be a valid non-nil UUID"},
            });
            return false;
        }
        return true;
    };

    if (!body.contains("ids") || !body["ids"].is_array() || body["ids"].empty())
    {
        CRookServer::SendError(res, "No object IDs provided");
        return;
    }

    std::vector<ON_UUID> ids;
    ids.reserve(body["ids"].size());
    for (const auto& entry : body["ids"])
    {
        if (!entry.is_string())
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", "'ids' entries must be UUID strings"},
            });
            return;
        }
        ON_UUID uid = ON_nil_uuid;
        if (!parseValidUuidStrict(entry.get<std::string>(), "ids", uid))
            return;
        ids.push_back(uid);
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
    auto parseStringMapStrict = [&](const nlohmann::json& mapNode, const char* fieldName,
                                    std::vector<std::pair<std::string, std::string>>& outPairs) -> bool {
        if (!mapNode.is_object())
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", std::string("'") + fieldName + "' must be a JSON object of non-empty strings"},
            });
            return false;
        }
        for (auto it = mapNode.begin(); it != mapNode.end(); ++it)
        {
            if (!hasNoNul(it.key()) || !it.value().is_string() || !hasNoNul(it.value().get<std::string>()))
            {
                CRookServer::SendErrorData(res, {
                    {"errorCode", "invalid_input"},
                    {"errorMessage", std::string("'") + fieldName + "' keys and values must be non-empty strings without NUL bytes"},
                });
                return false;
            }
            outPairs.emplace_back(it.key(), it.value().get<std::string>());
        }
        return true;
    };

    std::string expectedLayerId;
    if (body.contains("expectedLayerId"))
    {
        if (!body["expectedLayerId"].is_string())
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", "'expectedLayerId' must be a non-empty UUID string"},
            });
            return;
        }
        expectedLayerId = body["expectedLayerId"].get<std::string>();
        ON_UUID parsedLayerUuid = ON_nil_uuid;
        if (!parseValidUuidStrict(expectedLayerId, "expectedLayerId", parsedLayerUuid))
            return;
        expectedLayerId = UuidToString(parsedLayerUuid);
    }

    std::vector<std::pair<std::string, std::string>> expectedUserStrings;
    if (body.contains("expectedUserStrings"))
    {
        if (!parseStringMapStrict(body["expectedUserStrings"], "expectedUserStrings", expectedUserStrings))
            return;
    }

    std::unordered_map<std::string, std::vector<std::pair<std::string, std::string>>> expectedUserStringsById;
    if (body.contains("expectedUserStringsById"))
    {
        if (!body["expectedUserStringsById"].is_object())
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", "'expectedUserStringsById' must be a JSON object mapping UUIDs to tag maps"},
            });
            return;
        }
        for (auto it = body["expectedUserStringsById"].begin(); it != body["expectedUserStringsById"].end(); ++it)
        {
            ON_UUID objUuid = ON_nil_uuid;
            if (!parseValidUuidStrict(it.key(), "expectedUserStringsById", objUuid))
                return;
            std::vector<std::pair<std::string, std::string>> pairs;
            if (!parseStringMapStrict(it.value(), "expectedUserStringsById[]", pairs))
                return;
            expectedUserStringsById[UuidToString(objUuid)] = std::move(pairs);
        }
    }

    struct RequiredPresentSpec
    {
        ON_UUID id = ON_nil_uuid;
        std::string expectedLayerId;
        std::vector<std::pair<std::string, std::string>> expectedUserStrings;
    };
    std::vector<RequiredPresentSpec> requirePresentObjects;
    if (body.contains("requirePresentObjects"))
    {
        if (!body["requirePresentObjects"].is_array())
        {
            CRookServer::SendErrorData(res, {
                {"errorCode", "invalid_input"},
                {"errorMessage", "'requirePresentObjects' must be an array of replacement specs"},
            });
            return;
        }
        for (const auto& entry : body["requirePresentObjects"])
        {
            if (!entry.is_object() || !entry.contains("id") || !entry["id"].is_string())
            {
                CRookServer::SendErrorData(res, {
                    {"errorCode", "invalid_input"},
                    {"errorMessage", "Each 'requirePresentObjects' entry must be an object with string 'id'"},
                });
                return;
            }
            RequiredPresentSpec spec;
            if (!parseValidUuidStrict(entry["id"].get<std::string>(), "requirePresentObjects[].id", spec.id))
                return;
            if (entry.contains("expectedLayerId"))
            {
                if (!entry["expectedLayerId"].is_string())
                {
                    CRookServer::SendErrorData(res, {
                        {"errorCode", "invalid_input"},
                        {"errorMessage", "'requirePresentObjects[].expectedLayerId' must be a string"},
                    });
                    return;
                }
                ON_UUID reqLayerUuid = ON_nil_uuid;
                if (!parseValidUuidStrict(entry["expectedLayerId"].get<std::string>(), "requirePresentObjects[].expectedLayerId", reqLayerUuid))
                    return;
                spec.expectedLayerId = UuidToString(reqLayerUuid);
            }
            if (entry.contains("expectedUserStrings"))
            {
                if (!parseStringMapStrict(entry["expectedUserStrings"], "requirePresentObjects[].expectedUserStrings", spec.expectedUserStrings))
                    return;
            }
            requirePresentObjects.push_back(std::move(spec));
        }
    }

    const StrictDocRequest strictReq = ParseStrictDocRequest(req, &body);
    const std::string liveGenId = CRookServer::Instance().HostGenerationId();

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [strictReq, liveGenId, includeHidden, expectedLayerId, expectedUserStrings = std::move(expectedUserStrings), expectedUserStringsById = std::move(expectedUserStringsById), requirePresentObjects = std::move(requirePresentObjects), ids = std::move(ids)]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDocStrict(strictReq, liveGenId);

        auto matchesTagPairs = [](const CRhinoObject* obj, const std::vector<std::pair<std::string, std::string>>& pairs) -> bool
        {
            for (const auto& kv : pairs)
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

        // Atomically verify required replacement objects BEFORE creating UndoScope or deleting anything!
        for (const auto& reqSpec : requirePresentObjects)
        {
            const CRhinoObject* reqObj = pDoc->LookupObject(reqSpec.id);
            if (!reqObj || reqObj->IsDeleted())
            {
                throw StrictDocError(
                    "cutover_replacement_missing",
                    "Required replacement object '" + UuidToString(reqSpec.id) + "' is missing on main thread");
            }
            if (!reqSpec.expectedLayerId.empty())
            {
                const int reqLayerIdx = FindLayerIndexByUuid(pDoc, reqSpec.expectedLayerId);
                if (reqLayerIdx < 0 || reqObj->Attributes().m_layer_index != reqLayerIdx)
                {
                    throw StrictDocError(
                        "cutover_replacement_missing",
                        "Required replacement object '" + UuidToString(reqSpec.id) + "' moved off owned layer");
                }
            }
            if (!matchesTagPairs(reqObj, reqSpec.expectedUserStrings))
            {
                throw StrictDocError(
                    "cutover_replacement_missing",
                    "Required replacement object '" + UuidToString(reqSpec.id) + "' failed provenance check");
            }
        }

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

        auto matchesOwnership = [&](const CRhinoObject* obj, const std::string& objIdStr) -> bool
        {
            if (hasExpectedLayer)
            {
                if (expectedLayerIdx < 0 || obj->Attributes().m_layer_index != expectedLayerIdx)
                    return false;
            }
            if (!matchesTagPairs(obj, expectedUserStrings))
                return false;
            auto itById = expectedUserStringsById.find(objIdStr);
            if (itById != expectedUserStringsById.end() && !matchesTagPairs(obj, itById->second))
                return false;
            return true;
        };

        for (const auto& uuid : ids)
        {
            // Why this id was not deleted: "not_found", "ownership_mismatch", "hidden", "locked"
            // or "not_deletable".
            std::string reason;
            const std::string idStr = UuidToString(uuid);

            const CRhinoObject* obj = pDoc->LookupObject(uuid);
            if (!obj || obj->IsDeleted())
            {
                reason = "not_found";
            }
            else if ((hasExpectedLayer || !expectedUserStrings.empty() || !expectedUserStringsById.empty()) && !matchesOwnership(obj, idStr))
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

        if (SafeDocUndo(pDoc))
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

        if (SafeDocRedo(pDoc))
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
