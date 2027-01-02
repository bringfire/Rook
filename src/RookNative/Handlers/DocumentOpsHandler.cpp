// DocumentOpsHandler.cpp
//
// POST /document/open       — Open an existing .3dm file
// POST /document/save       — Save document to disk
// POST /document/save-copy  — Write a copy without retargeting the document
// POST /document/new        — Create new document
// POST /document/units   — Change model units
// GET  /views            — List named views
// POST /views/save       — Save current viewport as named view
// POST /views/restore    — Restore a named view

#include "stdafx.h"
#include "Handlers/DocumentOpsHandler.h"
#include "Infrastructure/UndoScope.h"
#include "Infrastructure/JsonHelpers.h"
#include "Infrastructure/WriteResult.h"
#include "Infrastructure/PathValidation.h"
#include "Models/DocumentHelpers.h"
#include "Threading/MainThreadDispatcher.h"
#include "RookServer.h"

namespace Rook {
namespace Handlers {

// ─── Helpers ────────────────────────────────────────────────────────

// Map a unit name string (case-insensitive) to ON::LengthUnitSystem.
// Returns ON::LengthUnitSystem::None if unrecognized.
static ON::LengthUnitSystem ParseUnitSystem(const std::string& name)
{
    if (IEquals(name, "millimeters") || IEquals(name, "mm"))
        return ON::LengthUnitSystem::Millimeters;
    if (IEquals(name, "centimeters") || IEquals(name, "cm"))
        return ON::LengthUnitSystem::Centimeters;
    if (IEquals(name, "meters") || IEquals(name, "m"))
        return ON::LengthUnitSystem::Meters;
    if (IEquals(name, "kilometers") || IEquals(name, "km"))
        return ON::LengthUnitSystem::Kilometers;
    if (IEquals(name, "inches") || IEquals(name, "in"))
        return ON::LengthUnitSystem::Inches;
    if (IEquals(name, "feet") || IEquals(name, "ft"))
        return ON::LengthUnitSystem::Feet;
    if (IEquals(name, "yards") || IEquals(name, "yd"))
        return ON::LengthUnitSystem::Yards;
    if (IEquals(name, "miles") || IEquals(name, "mi"))
        return ON::LengthUnitSystem::Miles;
    if (IEquals(name, "microinches"))
        return ON::LengthUnitSystem::Microinches;
    if (IEquals(name, "mils"))
        return ON::LengthUnitSystem::Mils;
    if (IEquals(name, "microns") || IEquals(name, "micrometers"))
        return ON::LengthUnitSystem::Microns;
    if (IEquals(name, "nanometers"))
        return ON::LengthUnitSystem::Nanometers;
    if (IEquals(name, "angstroms"))
        return ON::LengthUnitSystem::Angstroms;
    if (IEquals(name, "decimeters"))
        return ON::LengthUnitSystem::Decimeters;
    return ON::LengthUnitSystem::None;
}

static std::string UnitSystemToString(ON::LengthUnitSystem units)
{
    switch (units)
    {
    case ON::LengthUnitSystem::Millimeters:  return "Millimeters";
    case ON::LengthUnitSystem::Centimeters:  return "Centimeters";
    case ON::LengthUnitSystem::Meters:       return "Meters";
    case ON::LengthUnitSystem::Kilometers:   return "Kilometers";
    case ON::LengthUnitSystem::Inches:       return "Inches";
    case ON::LengthUnitSystem::Feet:         return "Feet";
    case ON::LengthUnitSystem::Yards:        return "Yards";
    case ON::LengthUnitSystem::Miles:        return "Miles";
    case ON::LengthUnitSystem::Microinches:  return "Microinches";
    case ON::LengthUnitSystem::Mils:         return "Mils";
    case ON::LengthUnitSystem::Microns:      return "Microns";
    case ON::LengthUnitSystem::Nanometers:   return "Nanometers";
    case ON::LengthUnitSystem::Angstroms:    return "Angstroms";
    case ON::LengthUnitSystem::Decimeters:   return "Decimeters";
    default:                                 return "Unknown";
    }
}

static WriteResult OpFailure(const char* errorCode, const std::string& error,
                             const std::string& nextAction)
{
    WriteResult wr;
    wr.success = false;
    wr.error = error;
    wr.data = {{"errorCode", errorCode}, {"error", error}, {"next_action", nextAction}};
    return wr;
}

static const char* const kReadRhinoMessages =
    "Read what Rhino printed with rhino_execute: import Rhino; "
    "print(Rhino.RhinoApp.CommandHistoryWindowText[-500:]).";

// 'nothingDone' names what did not happen, 'repeat' the call to make again.
static WriteResult UnsavedChanges(CRhinoDoc* pDoc, const std::string& nothingDone,
                                  const std::string& repeat)
{
    const std::string title = WideToUtf8(pDoc->GetTitle());
    return OpFailure("unsaved_changes",
        nothingDone + ": " + (title.empty() ? std::string("the current document") : "'" + title + "'") +
            " has unsaved changes and is still active.",
        "Save it with rhino_document_ops {\"action\": \"save\", \"path\": ...}, then repeat " +
            repeat + ". Only if the user agrees to lose the changes, mark it "
            "unmodified first with rhino_execute: import Rhino; "
            "Rhino.RhinoDoc.ActiveDoc.Modified = False.");
}

// Opening a file or making a new document replaces the active document. Fills
// 'failure' when the caller means another one, or one that is gone.
static bool IsNotActive(unsigned int docSn, const CRhinoDoc* pActive, const std::string& nothingDone,
                        WriteResult& failure)
{
    const unsigned int activeSn = pActive ? pActive->RuntimeSerialNumber() : 0;
    if (docSn == 0 || docSn == activeSn)
        return false;
    if (!CRhinoDoc::FromRuntimeSerialNumber(docSn))
    {
        const auto active = DescribeDocument(pActive);
        failure = OpFailure("stale_document_serial",
            nothingDone + ". " + ClosedDocumentFact(docSn, active), ClosedDocumentNextStep(active));
    }
    else
    {
        failure = OpFailure("document_not_active",
            nothingDone + ": it would replace the active document, but this call belongs to another one "
                "(documentSerialNumber " + std::to_string(docSn) + "), which is not active.",
            "If the user wants to replace the document that is active now, reopen this conversation "
            "with the + button in its Rook panel, or send its documentSerialNumber.");
    }
    failure.data["documentSerialNumber"] = docSn;
    failure.data["activeDocumentSerialNumber"] = activeSn;
    return true;
}

// Fills 'failure' when there is no folder that could hold 'path'. A folder that
// cannot be checked is left for Rhino to try.
static bool NoFolderFor(const ON_wString& path, WriteResult& failure)
{
    const std::filesystem::path folder =
        std::filesystem::path(static_cast<const wchar_t*>(path)).parent_path();
    if (folder.empty())
        return false;

    std::error_code ec;
    const std::filesystem::file_type type = std::filesystem::status(folder, ec).type();
    const std::string folderName = WideToUtf8(ON_wString(folder.c_str()));
    if (type == std::filesystem::file_type::not_found)
    {
        failure = OpFailure("folder_not_found",
            "Nothing was saved: the folder does not exist: " + folderName,
            "Create that folder or choose a path in an existing folder, then repeat the call.");
    }
    else if (type == std::filesystem::file_type::regular)
    {
        failure = OpFailure("not_a_folder",
            "Nothing was saved: this is a file, not a folder: " + folderName,
            "Choose a path in an existing folder, then repeat the call.");
    }
    else
        return false;

    failure.data["folder"] = folderName;
    return true;
}

static WriteResult WriteFailure(const ON_wString& path, const CRhinoFileWriteOptions& written)
{
    const wchar_t* reason = written.WriteFailedReasonDescription();
    const std::string reasonText = reason ? WideToUtf8(ON_wString(reason)) : std::string();
    WriteResult wr = OpFailure("save_failed",
        "Rhino could not write " + WideToUtf8(path) + ". " +
            (reasonText.empty() ? std::string("Rhino gave no reason.") : "Rhino's reason: " + reasonText),
        "Check that the path is not a folder, and that the file is not read-only or open in "
        "another program, or save to a different path.");
    wr.data["reasonCode"] = written.WriteFailedReason();
    return wr;
}

// Whether Rhino can read 'path', a .3dm file or a backup of one. Rhino itself
// answers a file without a readable header with a dialog that blocks it, and one
// from a newer Rhino or with damaged tables by replacing the active document with
// an empty one. So this has to be known before Rhino is asked.
//
// Returns false and fills 'failure' for such a file. 'partMissing' is set when a part
// is missing that Rhino reads the file without.
// Reads where the tables start and end, not what is in them; needs no document.
// Call it on the main thread: openNURBS notes unreadable files in an error log and
// a counter that all of Rhino shares.
static bool RhinoCanRead(const ON_wString& path, WriteResult& failure, bool& partMissing)
{
    const std::string name = WideToUtf8(path);

    // Opened here and not by ON_BinaryFile, to be able to ask below whether reading failed.
    const std::unique_ptr<FILE, int (*)(FILE*)> file(
        ON_FileStream::Open(static_cast<const wchar_t*>(path), L"rb"), &ON_FileStream::Close);
    std::error_code ec;
    const std::uintmax_t fileSize =
        std::filesystem::file_size(static_cast<const wchar_t*>(path), ec);
    if (ec || !file)
    {
        failure = OpFailure("file_not_readable",
            "No file was opened: Windows did not allow Rook to read " + name + ".",
            "Check that it is a file and not a folder, that no other program has it open and "
            "that this Windows user may read it, then repeat this call.");
        return false;
    }

    ON_BinaryFile archive(ON::archive_mode::read3dm, file.get());

    // Set when Windows could not read a part of the file, as when a network drive stops
    // answering. Reaching the end of a file that is too short does not set it.
    // A failed seek shows only in the archive.
    const auto readingFailed = [&]() -> bool
    {
        if (std::ferror(file.get()) == 0 && archive.StorageDeviceError() != static_cast<unsigned int>(
                ON_BinaryArchive::eStorageDeviceError::SeekFailedDuringReading))
            return false;
        failure = OpFailure("file_not_readable",
            "No file was opened: Windows stopped reading " + name + " partway.",
            "The file itself may be fine. Check that its drive or network folder still answers and "
            "that no other program has locked it, then repeat this call, or copy the file to a "
            "local drive and open the copy.");
        return true;
    };

    int version = 0;
    ON_String comment;
    if (!archive.Read3dmStartSection(&version, comment) || version <= 0)
    {
        if (readingFailed())
            return false;
        failure = OpFailure("not_a_rhino_file",
            "No file was opened: " + name + " has no readable Rhino file header. It is " +
                (fileSize == 0 ? "empty."
                               : "another kind of file, or a damaged or incomplete .3dm file."),
            "Check that this is the intended file. If it should be a Rhino model, get a complete "
            "copy or an earlier one, such as the .3dmbak file beside it.");
        return false;
    }

    const int newestReadable = ON_BinaryArchive::CurrentArchiveVersion();
    if (version > newestReadable)
    {
        const std::string savedBy = std::to_string(version / 10);
        // An early test build of a new Rhino still uses the format before its own.
        const std::string newestFormat = std::to_string(newestReadable / 10);
        failure = OpFailure("newer_rhino_file",
            "No file was opened: " + name + " was saved in the format of Rhino " + savedBy +
                ", but the running Rhino " + std::to_string(RhinoApp().ExeVersion()) +
                " reads formats up to Rhino " + newestFormat + " only.",
            "Open it in Rhino " + savedBy + " or later, or have it saved there as a Rhino " +
                newestFormat + " file and open that one.");
        return false;
    }

    // Version 1 files have no tables.
    if (version == 1)
        return true;

    // Tables follow one another up to an end mark. Rhino gives up unless the property,
    // settings and object tables are there, and the history table if the openNURBS that
    // wrote the file knew it. The last two end with a mark of their own, also when empty.
    const std::uintmax_t lengthSize = version >= 50 ? 8 : 4;
    const std::uintmax_t markSize = 4 + lengthSize;  // a type code and a length
    unsigned int writtenBy = 0;  // version of openNURBS
    bool haveProperties = false;
    bool haveSettings = false;
    bool haveObjects = false;
    bool haveHistory = false;
    for (;;)
    {
        unsigned int typecode = 0;
        ON__INT64 length = 0;
        // Reading past the end would only add errors to Rhino's own log.
        const bool isTable = archive.CurrentPosition() < fileSize &&
            archive.BeginRead3dmBigChunk(&typecode, &length) && typecode != 0;
        const bool isShort = (typecode & TCODE_SHORT) != 0;
        const std::uintmax_t position = archive.CurrentPosition();
        const bool isComplete = isTable && (isShort || (length >= 0 && position <= fileSize &&
            static_cast<std::uintmax_t>(length) <= fileSize - position));
        if (isComplete && typecode == TCODE_ENDOFFILE)
        {
            // It holds the length that the file had when it was written.
            ON__UINT64 written = 0;
            unsigned int shortWritten = 0;
            if (static_cast<std::uintmax_t>(length) < lengthSize)
                partMissing = false;
            else if (lengthSize == 8)
                partMissing = !archive.ReadBigInt(&written);
            else
            {
                partMissing = !archive.ReadInt(&shortWritten);
                written = shortWritten;
            }
            partMissing = partMissing || fileSize - archive.ArchiveStartOffset() < written;
            break;
        }
        partMissing = true;
        if (!isComplete)
            break;

        if (typecode == TCODE_SETTINGS_TABLE)
            haveSettings = true;
        else if (typecode == TCODE_PROPERTIES_TABLE)
        {
            haveProperties = true;
            unsigned int record = 0;
            ON__INT64 value = 0;
            while (writtenBy == 0 && archive.BeginRead3dmBigChunk(&record, &value))
            {
                if (record == TCODE_PROPERTIES_OPENNURBS_VERSION)
                    writtenBy = static_cast<unsigned int>(value);
                if (!archive.EndRead3dmChunk(true) || record == 0 || record == TCODE_ENDOFTABLE)
                    break;
            }
        }
        else if (typecode == TCODE_OBJECT_TABLE || typecode == TCODE_HISTORYRECORD_TABLE)
        {
            unsigned int mark = 0;
            if (static_cast<std::uintmax_t>(length) < markSize ||
                !archive.SeekForward(static_cast<std::uintmax_t>(length) - markSize) ||
                !archive.ReadInt(&mark) || mark != TCODE_ENDOFTABLE)
                break;
            (typecode == TCODE_OBJECT_TABLE ? haveObjects : haveHistory) = true;
        }
        if (!archive.EndRead3dmChunk(true))
            break;
    }
    if (readingFailed())
        return false;

    // Same rule as ON_BinaryArchive::ArchiveContains3dmTable(). A file that does not say
    // which openNURBS wrote it counts as written by a current one.
    const bool needsHistory = version >= 4 && (writtenBy == 0 || writtenBy >= 200601180);
    if (haveProperties && haveSettings && haveObjects && (haveHistory || !needsHistory))
        return true;
    failure = OpFailure("file_damaged",
        "No file was opened: " + name + " is incomplete or damaged. Part of its geometry or of "
        "what Rhino needs to read it is missing, as after an interrupted copy or download.",
        "Get a complete copy or an earlier one, such as the .3dmbak file beside it. If there is "
        "none, the user can try Rhino's Rescue3dmFile command on it.");
    return false;
}

// ─── POST /document/open ────────────────────────────────────────────

void HandleDocumentOpen(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    if (!body.contains("path") || !body["path"].is_string())
    {
        CRookServer::SendError(res, "Missing required parameter 'path'");
        return;
    }

    std::string filePath = body["path"].get<std::string>();

    std::string pathErr = Rook::ValidateFilePath(filePath);
    if (!pathErr.empty())
    {
        CRookServer::SendError(res, pathErr);
        return;
    }

    const auto windowsPath = [](const std::string& path)
    {
        return ON_wString(std::filesystem::path(
            static_cast<const wchar_t*>(Utf8ToWide(path))).lexically_normal().c_str());
    };

    // For callers that own a scratch file: the path of the one document whose
    // unsaved changes may be lost.
    ON_wString discardChangesIn;
    if (body.contains("discardChangesIn"))
    {
        if (!body["discardChangesIn"].is_string())
        {
            CRookServer::SendError(res, "'discardChangesIn' must be the path of a document");
            return;
        }
        discardChangesIn = windowsPath(body["discardChangesIn"].get<std::string>());
    }

    // Verify file exists before attempting open (benign TOCTOU — Rhino handles missing files gracefully)
    // The scripted Open command fails on a path with forward slashes
    // ('Directory "" does not exist').
    const ON_wString widePath = windowsPath(filePath);
    if (!ON_FileSystem::PathExists(static_cast<const wchar_t*>(widePath)))
    {
        CRookServer::SendErrorData(res, OpFailure("file_not_found",
            "No file was opened: there is no file " + WideToUtf8(widePath),
            "Check the path, then repeat the call.").data);
        return;
    }

    // Rhino's own rule, which also knows backups named .3dm.bak.
    const wchar_t* extension =
        CRhinoFileUtilities::FileExtensionFromFileName(static_cast<const wchar_t*>(widePath));
    const bool isModelFile = CRhinoFileUtilities::Is3dmFileExtension(extension) ||
        CRhinoFileUtilities::Is3dmBackupFileExtension(extension);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, filePath, widePath, discardChangesIn, isModelFile]() -> WriteResult
    {
        // Capture current doc BEFORE open — used to detect whether open actually changed the doc
        CRhinoDoc* pOldDoc = RhinoApp().ActiveDoc();
        unsigned int oldSn = pOldDoc ? pOldDoc->RuntimeSerialNumber() : 0;
        const std::string oldPath = pOldDoc ? WideToUtf8(pOldDoc->GetPathName()) : std::string();
        WriteResult failure;
        if (IsNotActive(docSn, pOldDoc, "No file was opened", failure))
            return failure;

        // Here and not before: the file could change while this waits for the main thread.
        bool partMissing = false;
        if (isModelFile && !RhinoCanRead(widePath, failure, partMissing))
            return failure;

        // Opening replaces the current document, also when it is the same file.
        const bool wasModified = pOldDoc && pOldDoc->IsModified();
        const bool mayDiscard = wasModified && !discardChangesIn.IsEmpty() &&
            ON_wString(pOldDoc->GetPathName()).CompareNoCase(discardChangesIn) == 0;
        if (wasModified && !mayDiscard)
            return UnsavedChanges(pOldDoc, "No file was opened", "this call");

        // Without this Rhino asks "Save changes?" and gets no answer.
        if (wasModified)
            pOldDoc->SetModifiedFlag(false);

        // _-Open in scripted mode opens the file without the file-selection dialog
        ON_wString script = L"_-Open \"";
        script += widePath;
        script += L"\"";

        RhinoApp().RunScript(pOldDoc ? pOldDoc->RuntimeSerialNumber()
                                     : CRhinoDoc::NullRuntimeSerialNumber,
                             static_cast<const wchar_t*>(script), 0);

        // After RunScript, check if the active doc actually changed
        CRhinoDoc* pNewDoc = RhinoApp().ActiveDoc();

        // Count active (non-deleted) objects in a document
        auto countObjects = [](CRhinoDoc* pDoc) -> int {
            CRhinoObjectIterator it(pDoc->RuntimeSerialNumber(), CRhinoObjectIterator::undeleted_objects);
            it.IncludeLights(false);
            int count = 0;
            for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
                ++count;
            return count;
        };

        WriteResult wr;
        if (!pNewDoc)
        {
            wr = OpFailure("open_failed",
                "Rhino has no active document after trying to open " + WideToUtf8(widePath),
                kReadRhinoMessages);
        }
        else if (pNewDoc->RuntimeSerialNumber() == oldSn && oldSn != 0)
        {
            // The old document is still open, so its unsaved work must still count as unsaved.
            if (wasModified)
                pNewDoc->SetModifiedFlag(true);

            // Active doc didn't change. Report failure unless the old doc's path matches the requested path
            // (which would mean the file was already open)
            ON_wString currentPath = pNewDoc->GetPathName();
            if (currentPath.CompareNoCase(widePath) == 0)
            {
                // File was already open — this is fine
                wr.success = true;
                wr.data["name"] = WideToUtf8(pNewDoc->GetTitle());
                const ON_3dmUnitsAndTolerances& ut = pNewDoc->Properties().ModelUnitsAndTolerances();
                wr.data["units"] = WideToUtf8(ut.m_unit_system.ToString());
                wr.data["objectCount"] = countObjects(pNewDoc);
                wr.data["path"] = filePath;
                wr.data["alreadyOpen"] = true;
            }
            else
            {
                wr = OpFailure("open_failed",
                    "Rhino did not open " + WideToUtf8(widePath) + ". The file exists; why Rhino "
                    "did not open it is not known. The previous document is still active.",
                    kReadRhinoMessages);
            }
        }
        else if (isModelFile && ON_wString(pNewDoc->GetTitle()).IsEmpty() &&
                 countObjects(pNewDoc) == 0)
        {
            // What Rhino leaves when it gives up on a file after it began to read it. An
            // empty backup that it did read has no path either, but the title "Untitled".
            wr = OpFailure("open_failed",
                "Rhino could not read " + WideToUtf8(widePath) + ". It closed the previous "
                "document and now shows an empty, unnamed one.",
                (oldPath.empty() ? std::string()
                                 : "To go back, open the previous document again: " + oldPath + ". ") +
                    "For the reason: " + kReadRhinoMessages);
        }
        else
        {
            wr.success = true;
            wr.data["name"] = WideToUtf8(pNewDoc->GetTitle());
            const ON_3dmUnitsAndTolerances& ut = pNewDoc->Properties().ModelUnitsAndTolerances();
            wr.data["units"] = WideToUtf8(ut.m_unit_system.ToString());
            wr.data["objectCount"] = countObjects(pNewDoc);
            wr.data["path"] = filePath;
            if (partMissing)
            {
                wr.data["warning"] = "Rhino opened the file, but part of it is missing or damaged. "
                    "Something other than the objects, such as data of plug-ins, may be lost. "
                    "Compare with another copy before saving over this file.";
            }
        }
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
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /document/save ────────────────────────────────────────────

void HandleDocumentSave(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string path;
    if (body.contains("path") && body["path"].is_string())
        path = body["path"].get<std::string>();

    if (!path.empty())
    {
        std::string pathErr = Rook::ValidateFilePath(path);
        if (!pathErr.empty())
        {
            CRookServer::SendError(res, pathErr);
            return;
        }
    }

    bool saveSmall = body.value("small", false);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, path, saveSmall]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        ON_wString savePath;
        if (!path.empty())
        {
            savePath = Utf8ToWide(path);
        }
        else
        {
            savePath = pDoc->GetPathName();
            if (savePath.IsEmpty())
                throw std::invalid_argument("No path provided and document has no existing path");
        }

        WriteResult failure;
        if (NoFolderFor(savePath, failure))
            return failure;

        CRhinoFileWriteOptions opts;
        opts.SetFileName(static_cast<const wchar_t*>(savePath));
        // Without batch mode Rhino shows a failed write in a dialog that blocks it.
        opts.SetUseBatchMode(true);

        if (saveSmall)
            opts.SetIncludeRenderMeshes(false);

        CRhinoFileWriteOptions written;
        if (!pDoc->WriteFile(opts, written))
            return WriteFailure(savePath, written);

        WriteResult wr;
        wr.success = true;
        wr.data["path"] = WideToUtf8(savePath);
        wr.data["small"] = saveSmall;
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
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /document/save-copy ───────────────────────────────────────
// Writes the active document to a target path WITHOUT retargeting the
// document, changing its modified flag, or touching its undo stack.
// SDK contract: CRhinoFileWriteOptions::SetUpdateDocumentPath(false) =>
// "The document's default file path, title and modified state will not
// be changed under any circumstances." Render meshes stay included.

void HandleDocumentSaveCopy(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string path;
    if (body.contains("path") && body["path"].is_string())
        path = body["path"].get<std::string>();

    if (path.empty())
    {
        CRookServer::SendError(res, "Missing required parameter 'path'");
        return;
    }

    std::string pathErr = Rook::ValidateFilePath(path);
    if (!pathErr.empty())
    {
        CRookServer::SendError(res, pathErr);
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, path]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        const ON_wString pathBefore = pDoc->GetPathName();
        const ON_wString titleBefore = pDoc->GetTitle();
        const bool modifiedBefore = pDoc->IsModified();

        ON_wString copyPath = Utf8ToWide(path);

        WriteResult failure;
        if (NoFolderFor(copyPath, failure))
            return failure;

        CRhinoFileWriteOptions opts;
        opts.SetFileName(static_cast<const wchar_t*>(copyPath));
        opts.SetUpdateDocumentPath(false);
        opts.SetUseBatchMode(true);
        // Render meshes: default is included; never SetIncludeRenderMeshes(false) here.

        CRhinoFileWriteOptions written;
        if (!pDoc->WriteFile(opts, written))
            return WriteFailure(copyPath, written);

        WriteResult wr;
        wr.success = true;
        wr.data["copy_path"] = path;
        wr.data["path_before"] = WideToUtf8(pathBefore);
        wr.data["path_after"] = WideToUtf8(pDoc->GetPathName());
        wr.data["title_before"] = WideToUtf8(titleBefore);
        wr.data["title_after"] = WideToUtf8(pDoc->GetTitle());
        wr.data["modified_before"] = modifiedBefore;
        wr.data["modified_after"] = pDoc->IsModified() ? true : false;
        wr.data["save_small_used"] = false;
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
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /document/new ─────────────────────────────────────────────

void HandleDocumentNew(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    std::string templateName;
    if (body.contains("template") && body["template"].is_string())
        templateName = body["template"].get<std::string>();

    // Reject template names containing quotes — prevents RunScript command injection
    if (templateName.find('"') != std::string::npos)
    {
        CRookServer::SendError(res, "Template name cannot contain quotes");
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, templateName]() -> WriteResult
    {
        WriteResult failure;
        if (IsNotActive(docSn, RhinoApp().ActiveDoc(), "No new document was created", failure))
            return failure;
        CRhinoDoc* pDoc = ResolveDoc(0);

        // With unsaved changes the scripted command asks "Save changes?", gets no
        // answer and cancels. Do not answer it here: either answer decides about
        // the user's work.
        if (pDoc->IsModified())
        {
            return UnsavedChanges(pDoc, "No new document was created", "{\"action\": \"new\"}");
        }
        const unsigned int oldSn = pDoc->RuntimeSerialNumber();

        // Build the RunScript command
        // _-New _None creates a blank doc; _-New "template.3dm" uses a template
        ON_wString script;
        if (templateName.empty())
        {
            script = L"_-New _None";
        }
        else
        {
            ON_wString tmpl = Utf8ToWide(templateName);
            // If user didn't include .3dm extension, add it
            if (tmpl.Find(L".3dm") == -1)
                tmpl += L".3dm";
            script = L"_-New \"";
            script += tmpl;
            script += L"\"";
        }

        RhinoApp().RunScript(pDoc->RuntimeSerialNumber(), static_cast<const wchar_t*>(script), 0);

        // After RunScript, the active doc may have changed
        CRhinoDoc* pNewDoc = RhinoApp().ActiveDoc();

        if (!pNewDoc)
        {
            return OpFailure("new_document_failed",
                "Rhino has no active document after trying to create a new one.",
                kReadRhinoMessages);
        }
        if (pNewDoc->RuntimeSerialNumber() == oldSn)
        {
            return OpFailure("new_document_failed",
                "Rhino did not create a new document; the previous one is still active. "
                "The cause is not known." +
                    (templateName.empty() ? std::string()
                                          : " Check that the template '" + templateName + "' exists."),
                kReadRhinoMessages);
        }

        WriteResult wr;
        wr.success = true;
        wr.data["name"] = WideToUtf8(pNewDoc->GetTitle());
        const ON_3dmUnitsAndTolerances& ut = pNewDoc->Properties().ModelUnitsAndTolerances();
        wr.data["units"] = WideToUtf8(ut.m_unit_system.ToString());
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
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /document/units ───────────────────────────────────────────

void HandleDocumentUnits(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    if (!body.contains("units") || !body["units"].is_string())
    {
        CRookServer::SendError(res, "Missing 'units' field (string)");
        return;
    }

    std::string unitsStr = body["units"].get<std::string>();
    bool scale = body.value("scale", false);

    ON::LengthUnitSystem newUnits = ParseUnitSystem(unitsStr);
    if (newUnits == ON::LengthUnitSystem::None)
    {
        CRookServer::SendError(res, "Unrecognized unit system: " + unitsStr);
        return;
    }

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, newUnits, scale]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);
        UndoScope undo(pDoc, L"Change Units");

        const ON_3dmUnitsAndTolerances& curUt = pDoc->Properties().ModelUnitsAndTolerances();
        ON::LengthUnitSystem oldUnits = curUt.m_unit_system.UnitSystem();
        std::string prevStr = UnitSystemToString(oldUnits);

        if (scale && oldUnits != newUnits)
        {
            double scaleFactor = ON::UnitScale(oldUnits, newUnits);

            ON_Xform xform = ON_Xform::ScaleTransformation(ON_3dPoint::Origin, scaleFactor);

            // Collect all objects first — TransformObject(bDeleteOriginal=true)
            // mutates the document's object table, which invalidates the
            // iterator if done during iteration.
            std::vector<const CRhinoObject*> objects;
            CRhinoObjectIterator it(*pDoc,
                CRhinoObjectIterator::normal_or_locked_objects,
                CRhinoObjectIterator::active_objects);
            for (const CRhinoObject* obj = it.First(); obj; obj = it.Next())
                objects.push_back(obj);

            for (const CRhinoObject* obj : objects)
                pDoc->TransformObject(obj, xform, true, true, true);
        }

        // Set the new unit system
        ON_3dmUnitsAndTolerances ut = pDoc->Properties().ModelUnitsAndTolerances();
        ut.m_unit_system = ON_UnitSystem(newUnits);
        pDoc->Properties().SetModelUnitsAndTolerances(ut, true);

        pDoc->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["previousUnits"] = prevStr;
        wr.data["newUnits"] = UnitSystemToString(newUnits);
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendError(res, result.error);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── GET /views ─────────────────────────────────────────────────────

void HandleGetViews(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn]() -> nlohmann::json
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        nlohmann::json views = nlohmann::json::array();
        int count = pDoc->Properties().NamedViewCount();

        for (int i = 0; i < count; ++i)
        {
            const ON_3dmView* pView = pDoc->Properties().NamedView(i);
            if (!pView) continue;

            nlohmann::json v;
            v["name"] = WideToUtf8(pView->m_name);
            v["index"] = i;
            views.push_back(std::move(v));
        }

        nlohmann::json result;
        result["count"] = static_cast<int>(views.size());
        result["views"] = std::move(views);
        return result;
    });

    try
    {
        auto result = future.get();
        CRookServer::SendSuccess(res, result);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /views/save ───────────────────────────────────────────────

void HandleViewsSave(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    if (!body.contains("name") || !body["name"].is_string())
    {
        CRookServer::SendError(res, "Missing 'name' field (string)");
        return;
    }

    std::string viewName = body["name"].get<std::string>();

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, viewName]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        CRhinoView* pActiveView = pDoc->ActiveView();
        if (!pActiveView)
            throw std::runtime_error("No active view");

        // Capture current viewport state as named view
        ON_3dmView namedView;
        namedView.m_name = Utf8ToWide(viewName);
        namedView.m_vp = pActiveView->ActiveViewport().VP();

        int idx = pDoc->Properties().AddNamedView(namedView);
        if (idx < 0)
            throw std::runtime_error("Failed to save named view");

        WriteResult wr;
        wr.success = true;
        wr.data["name"] = viewName;
        wr.data["index"] = idx;
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendError(res, result.error);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

// ─── POST /views/restore ────────────────────────────────────────────

void HandleViewsRestore(const httplib::Request& req, httplib::Response& res)
{
    auto [docSn, body] = ParseBodyAndDocSn(req);

    if (!body.contains("name") || !body["name"].is_string())
    {
        CRookServer::SendError(res, "Missing 'name' field (string)");
        return;
    }

    std::string viewName = body["name"].get<std::string>();

    auto future = CMainThreadDispatcher::Instance().Dispatch(
        [docSn, viewName]() -> WriteResult
    {
        CRhinoDoc* pDoc = ResolveDoc(docSn);

        // Find named view by name
        ON_wString wName = Utf8ToWide(viewName);
        int viewIdx = -1;
        int count = pDoc->Properties().NamedViewCount();
        for (int i = 0; i < count; ++i)
        {
            const ON_3dmView* pView = pDoc->Properties().NamedView(i);
            if (pView && pView->m_name.CompareNoCase(wName) == 0)
            {
                viewIdx = i;
                break;
            }
        }

        if (viewIdx < 0)
            throw std::invalid_argument("Named view '" + viewName + "' not found");

        const ON_3dmView* pNamedView = pDoc->Properties().NamedView(viewIdx);
        if (!pNamedView)
            throw std::runtime_error("Failed to retrieve named view");

        CRhinoView* pActiveView = pDoc->ActiveView();
        if (!pActiveView)
            throw std::runtime_error("No active view");

        // Apply the named view's viewport settings
        pActiveView->ActiveViewport().SetVP(pNamedView->m_vp, true);
        pActiveView->Redraw();

        WriteResult wr;
        wr.success = true;
        wr.data["name"] = viewName;
        wr.data["restored"] = true;
        return wr;
    });

    try
    {
        auto result = future.get();
        if (result.success)
            CRookServer::SendSuccess(res, result.data);
        else
            CRookServer::SendError(res, result.error);
    }
    catch (const std::exception& ex)
    {
        CRookServer::SendError(res, ex.what());
    }
}

} // namespace Handlers
} // namespace Rook
