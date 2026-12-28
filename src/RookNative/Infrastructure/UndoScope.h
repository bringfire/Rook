// UndoScope.h
//
// RAII wrapper for Rhino undo records.
// Ensures EndUndoRecord is always called, even on exception.

#pragma once

#include <memory>
#include <stdexcept>

namespace Rook {

class UndoScope
{
public:
    explicit UndoScope(CRhinoDoc* pDoc, const wchar_t* description)
        : m_pDoc(pDoc)
    {
        // BeginUndoRecord(const wchar_t*) is OBSOLETE — use BeginUndoRecordEx.
        m_sn = pDoc->BeginUndoRecordEx(description);
    }

    ~UndoScope()
    {
        if (m_sn > 0 && m_pDoc)
            m_pDoc->EndUndoRecord(m_sn);
    }

    UndoScope(const UndoScope&) = delete;
    UndoScope& operator=(const UndoScope&) = delete;

private:
    CRhinoDoc* m_pDoc;
    unsigned int m_sn = 0;
};

// Calling CRhinoDoc::Undo() or Redo() outside a running Rhino command leaves
// an internal undo/redo record open (UndoActive()/RedoActive() and
// UndoRecordingIsActive() remain true indefinitely, breaking subsequent
// BeginUndoRecordEx calls and causing CLineageObserver to skip events).
// Close any newly opened record immediately when the caller was not already
// inside an active undo recording bracket.
inline bool SafeDocUndoOrRedo(CRhinoDoc* pDoc, bool isRedo)
{
    if (!pDoc)
        return false;
    const bool wasRecording = pDoc->UndoRecordingIsActive();
    const bool ok = isRedo ? pDoc->Redo() : pDoc->Undo();
    if (ok && !wasRecording && pDoc->UndoRecordingIsActive())
    {
        const unsigned int curSn = pDoc->CurrentUndoRecordSerialNumber();
        if (curSn > 0)
            pDoc->EndUndoRecord(curSn);
    }
    return ok;
}

inline bool SafeDocUndo(CRhinoDoc* pDoc)
{
    return SafeDocUndoOrRedo(pDoc, false);
}

inline bool SafeDocRedo(CRhinoDoc* pDoc)
{
    return SafeDocUndoOrRedo(pDoc, true);
}

// An undo record that is taken back unless it is committed. UndoScope only
// closes its record, so a change that fails halfway stays in the document.
//
// Closing a record that holds something clears the user's list of steps to
// redo, as every edit does. So a change that is taken back costs them too.
//
//     UndoTransaction transaction(pDoc, L"...");   // throws if undo is unavailable
//     try { ...change the document...; transaction.Commit(); }
//     catch (...) { const bool restored = transaction.RollBack(); ... }
class UndoTransaction
{
public:
    UndoTransaction(CRhinoDoc* pDoc, const wchar_t* description)
        : m_pDoc(pDoc)
        , m_undone(std::make_shared<bool>(false))
    {
        m_sn = pDoc->BeginUndoRecordEx(description);
        if (m_sn == 0)
            throw std::runtime_error(
                "Rhino cannot record this for undo, because undo is turned off or a command is "
                "running. Nothing was changed, because a failure could not be taken back. End the "
                "command or turn undo on, then retry");
        // Rhino owns the handler from here on, and deletes it if this fails.
        if (pDoc->AddCustomUndoEvent(new Marker(m_undone)) == 0)
        {
            Close();
            throw std::runtime_error("Rhino did not accept an undo event. Nothing was changed");
        }
    }

    ~UndoTransaction() { Close(); }

    UndoTransaction(const UndoTransaction&) = delete;
    UndoTransaction& operator=(const UndoTransaction&) = delete;

    void Commit() { Close(); }

    // True if Rhino undid this record. The caller still has to check that the
    // document is as it was.
    bool RollBack()
    {
        if (m_sn == 0 || !m_pDoc->EndUndoRecord(m_sn))
            return false;
        m_sn = 0;
        if (!SafeDocUndo(m_pDoc))
            return false;
        // Redo would bring the failed change back.
        m_pDoc->ClearRedoRecords();
        return *m_undone;
    }

private:
    // CRhinoDoc::Undo takes back the last record that holds something. This
    // event keeps ours from being empty, in which case that would be the
    // user's own last step, and it reports that ours was the one undone.
    class Marker : public CRhinoUndoEventHandlerEx
    {
    public:
        explicit Marker(std::shared_ptr<bool> undone) : m_undone(std::move(undone)) {}
        void Undo(CRhinoDoc&, const CRhinoCommand*, const wchar_t*, bool, unsigned int) override
        {
            *m_undone = true;
        }

    private:
        std::shared_ptr<bool> m_undone;
    };

    void Close()
    {
        if (m_sn != 0)
            m_pDoc->EndUndoRecord(m_sn);
        m_sn = 0;
    }

    CRhinoDoc* m_pDoc;
    std::shared_ptr<bool> m_undone;
    unsigned int m_sn = 0;
};

} // namespace Rook
