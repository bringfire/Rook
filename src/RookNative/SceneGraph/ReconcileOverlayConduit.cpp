// ReconcileOverlayConduit.cpp
//
// Native 3D ghost overlay conduit for pre-publish reconciliation review.

#include "stdafx.h"
#include "SceneGraph/ReconcileOverlayConduit.h"

namespace Rook {

namespace {

// Corner ordering: 0..3 bottom face CCW, 4..7 top face CCW directly above 0..3.
constexpr int kBoxEdges[12][2] = {
    {0, 1}, {1, 2}, {2, 3}, {3, 0},
    {4, 5}, {5, 6}, {6, 7}, {7, 4},
    {0, 4}, {1, 5}, {2, 6}, {3, 7},
};

} // namespace

CReconcileOverlayConduit& CReconcileOverlayConduit::Instance()
{
    static CReconcileOverlayConduit instance;
    return instance;
}

CReconcileOverlayConduit::CReconcileOverlayConduit()
    : CRhinoDisplayConduit(CSupportChannels::SC_POSTDRAWOBJECTS |
                           CSupportChannels::SC_DRAWOVERLAY)
{
}

void CReconcileOverlayConduit::Show(
    unsigned int docSerial,
    const std::string& itemId,
    std::vector<OverlayBox> boxes,
    std::vector<OverlayLine> lines,
    std::vector<OverlayBadge> badges)
{
    {
        std::lock_guard<std::mutex> lock(m_drawMutex);
        m_itemId = itemId;
        m_boxes = std::move(boxes);
        m_lines = std::move(lines);
        m_badges = std::move(badges);
    }

    const unsigned int prevSerial = m_boundDocSerial.exchange(docSerial);
    if (m_enabled.load() && prevSerial != docSerial)
    {
        CRhinoDisplayConduit::Disable();
    }

    if (docSerial != 0)
    {
        CRhinoDisplayConduit::Enable(docSerial);
        m_enabled.store(true);
        if (CRhinoDoc* doc = CRhinoDoc::FromRuntimeSerialNumber(docSerial))
        {
            doc->Redraw();
        }
    }
    else
    {
        m_enabled.store(false);
        CRhinoDisplayConduit::Disable();
    }
}

void CReconcileOverlayConduit::Clear(bool redrawDoc)
{
    const unsigned int prevSerial = m_boundDocSerial.exchange(0);
    m_enabled.store(false);
    CRhinoDisplayConduit::Disable();

    {
        std::lock_guard<std::mutex> lock(m_drawMutex);
        m_itemId.clear();
        m_boxes.clear();
        m_lines.clear();
        m_badges.clear();
    }

    if (redrawDoc && prevSerial != 0)
    {
        if (CRhinoDoc* doc = CRhinoDoc::FromRuntimeSerialNumber(prevSerial))
        {
            doc->Redraw();
        }
    }
}

void CReconcileOverlayConduit::ClearForDocument(unsigned int docSerial)
{
    if (docSerial == 0)
        return;

    const unsigned int bound = m_boundDocSerial.load();
    if (bound != docSerial)
        return;

    // Never call Redraw() on a closing document.
    Clear(/*redrawDoc=*/false);
}

CReconcileOverlayConduit::OverlayStatus CReconcileOverlayConduit::GetStatus()
{
    OverlayStatus status;
    status.active = m_enabled.load();
    status.documentSerialNumber = m_boundDocSerial.load();
    std::lock_guard<std::mutex> lock(m_drawMutex);
    status.itemId = m_itemId;
    status.boxCount = m_boxes.size();
    status.lineCount = m_lines.size();
    status.badgeCount = m_badges.size();
    return status;
}

bool CReconcileOverlayConduit::ExecConduit(
    CRhinoDisplayPipeline& dp, UINT channel, bool& /*terminate*/)
{
    if (!m_enabled.load())
        return true;

    const unsigned int bound = m_boundDocSerial.load();
    if (bound == 0 || this->DocumentSerialNumber() != bound)
        return true;

    if (channel == CSupportChannels::SC_POSTDRAWOBJECTS)
    {
        std::lock_guard<std::mutex> lock(m_drawMutex);
        for (const auto& box : m_boxes)
        {
            for (int e = 0; e < 12; ++e)
            {
                dp.DrawLine(
                    box.corners[kBoxEdges[e][0]],
                    box.corners[kBoxEdges[e][1]],
                    box.color,
                    box.thickness);
            }
        }
        for (const auto& line : m_lines)
        {
            dp.DrawLine(line.from, line.to, line.color, line.thickness);
            dp.DrawPoint(line.midpoint, 3, RPS_ROUND_DOT, line.color);
        }
    }
    else if (channel == CSupportChannels::SC_DRAWOVERLAY)
    {
        std::lock_guard<std::mutex> lock(m_drawMutex);
        for (const auto& badge : m_badges)
        {
            dp.DrawDot(
                badge.position,
                static_cast<const wchar_t*>(badge.text),
                badge.fillColor,
                ON_Color(255, 255, 255));
        }
    }

    return true;
}

} // namespace Rook
