// ReconcileOverlayConduit.h
//
// CRhinoDisplayConduit subclass for Edge Case #3 (Human Cognitive-Load Layer):
// draws temporary 3D ghost wireframes of prior baseline OBB/AABB candidates,
// centroid shift vectors, and floating screen-space badges directly in Rhino's
// viewport without modifying CRhinoDoc or the UndoStack.

#pragma once

#include <atomic>
#include <cstddef>
#include <mutex>
#include <string>
#include <vector>

namespace Rook {

class CReconcileOverlayConduit : public CRhinoDisplayConduit
{
public:
    struct OverlayBox
    {
        ON_3dPoint corners[8];
        ON_Color color;
        int thickness = 2;
    };

    struct OverlayLine
    {
        ON_3dPoint from;
        ON_3dPoint to;
        ON_3dPoint midpoint;
        ON_Color color;
        int thickness = 2;
    };

    struct OverlayBadge
    {
        ON_3dPoint position;
        ON_wString text;
        ON_Color fillColor;
    };

    struct OverlayStatus
    {
        bool active = false;
        unsigned int documentSerialNumber = 0;
        std::string itemId;
        size_t boxCount = 0;
        size_t lineCount = 0;
        size_t badgeCount = 0;
    };

    static CReconcileOverlayConduit& Instance();

    // Must be called on Rhino's main thread.
    void Show(
        unsigned int docSerial,
        const std::string& itemId,
        std::vector<OverlayBox> boxes,
        std::vector<OverlayLine> lines,
        std::vector<OverlayBadge> badges);

    // Must be called on Rhino's main thread.
    void Clear(bool redrawDoc = true);

    // Called from OnCloseDocument — clears only if bound to docSerial and never redraws closing doc.
    void ClearForDocument(unsigned int docSerial);

    // Thread-safe status read.
    OverlayStatus GetStatus();

protected:
    bool ExecConduit(CRhinoDisplayPipeline& dp, UINT channel, bool& terminate) override;

private:
    CReconcileOverlayConduit();
    ~CReconcileOverlayConduit() override = default;

    CReconcileOverlayConduit(const CReconcileOverlayConduit&) = delete;
    CReconcileOverlayConduit& operator=(const CReconcileOverlayConduit&) = delete;

    std::mutex m_drawMutex;
    std::atomic<bool> m_enabled{false};
    std::atomic<unsigned int> m_boundDocSerial{0};
    std::string m_itemId;
    std::vector<OverlayBox> m_boxes;
    std::vector<OverlayLine> m_lines;
    std::vector<OverlayBadge> m_badges;
};

} // namespace Rook
