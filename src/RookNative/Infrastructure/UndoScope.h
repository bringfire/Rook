// UndoScope.h
//
// RAII wrapper for Rhino undo records.
// Ensures EndUndoRecord is always called, even on exception.

#pragma once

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

} // namespace Rook
