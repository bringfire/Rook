// DisplayModes.h
//
// Finds a display mode by name and reads back the one a view shows, for every
// route that sets one. Header-only. MUST only be used on the main thread.
//
// Never type a display mode name into _-SetDisplayMode. For a name the command
// does not accept it waits at "Select a display mode", which blocks Rhino, and
// a name with a space is cut at the space, so "Copy of Pen" selects "Pen".

#pragma once

#include "Infrastructure/JsonHelpers.h"
#include "Models/DocumentHelpers.h"

#include <stdexcept>
#include <string>
#include <vector>

namespace Rook {

// The names GET /display-modes lists, as one comma-separated line.
inline std::string DisplayModeNames()
{
    DisplayAttrsMgrList modes;
    const int count = CRhinoDisplayAttrsMgr::GetDisplayAttrsList(modes);

    std::string names;
    for (int i = 0; i < count; ++i)
    {
        if (!modes[i].m_pAttrs)
            continue;
        if (!names.empty())
            names += ", ";
        names += WideToUtf8(modes[i].m_pAttrs->EnglishName());
    }
    return names;
}

// The ids and names of these modes, as one comma-separated line.
inline std::string DisplayModeIds(const std::vector<const CDisplayPipelineAttributes*>& modes)
{
    std::string ids;
    for (const CDisplayPipelineAttributes* pAttrs : modes)
    {
        if (!ids.empty())
            ids += ", ";
        ids += UuidToString(pAttrs->Id()) + " (" + WideToUtf8(pAttrs->EnglishName()) + ")";
    }
    return ids;
}

// The id in this text, or nil if the text is anything but one complete id.
// ON_UuidFromString alone would ignore whatever follows the id.
inline ON_UUID ParseDisplayModeId(const std::string& text)
{
    const ON_UUID id = ON_UuidFromString(text.c_str());
    return IEquals(UuidToString(id), text) ? id : ON_nil_uuid;
}

// The id of the display mode with this name (case-insensitive) or this id.
// The English name comes first, because that is the one GET /display-modes
// lists; the localized name is what the Rhino menus show.
// Throws std::invalid_argument, naming the modes to choose from, if no mode or
// more than one mode matches.
inline ON_UUID ResolveDisplayMode(const std::string& nameOrId)
{
    const ON_wString wName = Utf8ToWide(nameOrId);

    DisplayAttrsMgrList modes;
    const int count = CRhinoDisplayAttrsMgr::GetDisplayAttrsList(modes);
    std::vector<const CDisplayPipelineAttributes*> english;
    std::vector<const CDisplayPipelineAttributes*> local;
    for (int i = 0; i < count; ++i)
    {
        const CDisplayPipelineAttributes* pAttrs = modes[i].m_pAttrs;
        if (!pAttrs)
            continue;
        if (wName.CompareNoCase(pAttrs->EnglishName()) == 0)
            english.push_back(pAttrs);
        if (wName.CompareNoCase(pAttrs->LocalName()) == 0)
            local.push_back(pAttrs);
    }

    const std::vector<const CDisplayPipelineAttributes*>& matches =
        english.empty() ? local : english;
    if (matches.size() > 1)
    {
        throw std::invalid_argument(
            "More than one display mode is named '" + nameOrId + "'. Nothing was changed. "
            "Use the id of the one you want instead of the name: " + DisplayModeIds(matches));
    }
    if (matches.size() == 1)
        return matches.front()->Id();

    const ON_UUID id = ParseDisplayModeId(nameOrId);
    if (!ON_UuidIsNil(id) && CRhinoDisplayAttrsMgr::FindDisplayAttrs(id))
        return id;

    throw std::invalid_argument(
        "Display mode '" + nameOrId + "' not found. Nothing was changed. "
        "Use one of these names exactly (rhino_display_modes lists them): " +
        DisplayModeNames());
}

// The name of the display mode this viewport of the view has now. On a layout
// page the viewport is the page itself or one detail; other details keep theirs.
// Empty if Rhino does not say, for example for a mode that is not installed here.
inline std::string AppliedDisplayModeName(const CRhinoView& view, const CRhinoViewport& viewport)
{
    const CDisplayPipelineAttributes* pAttrs =
        CRhinoDisplayAttrsMgr::FindDisplayAttrs(viewport.m_v.m_display_mode_id);
    // The view draws with these attributes. They say nothing about a detail.
    if (!pAttrs && viewport.RuntimeSerialNumber() == view.MainViewport().RuntimeSerialNumber())
        pAttrs = view.DisplayAttributes();
    return pAttrs ? WideToUtf8(pAttrs->EnglishName()) : std::string();
}

// Rhino captures a view with the display mode it was last painted with. Returns
// the name of that mode if the viewport has another one by now, else empty.
// A detail on a layout page always draws with its own mode.
inline std::string ModeOfLastPaintIfOther(const CRhinoView& view, const CRhinoViewport& viewport)
{
    const ON_UUID modeId = viewport.m_v.m_display_mode_id;
    const CDisplayPipelineAttributes* painted = view.DisplayAttributes();
    if (!painted ||
        viewport.RuntimeSerialNumber() != view.MainViewport().RuntimeSerialNumber() ||
        ON_UuidCompare(painted->Id(), modeId) == 0 ||
        !CRhinoDisplayAttrsMgr::FindDisplayAttrs(modeId))   // not installed: Rhino uses another
        return {};

    const std::string name = WideToUtf8(painted->EnglishName());
    return name.empty() ? std::string("another display mode") : name;
}

// Why Rhino did not paint a view, and what to do about it.
inline std::string WhyNotPainted()
{
    if (!CRhinoView::IsDrawingEnabled())
        return "Redrawing is switched off in this Rhino. Switch it on "
               "(scriptcontext.doc.Views.RedrawEnabled = True in rhino_execute)";
    if (::IsIconic(RhinoApp().MainWnd()))
        return "Rhino paints nothing while its window is minimized. Restore the Rhino window";
    return "Rhino gave no reason. Make sure that the view is visible and Windows is not locked";
}

// Sets the display mode of the view's active viewport.
// Throws std::runtime_error if Rhino did not take it.
inline void ApplyDisplayMode(CRhinoView& view, const ON_UUID& modeId)
{
    view.ActiveViewport().SetDisplayMode(modeId);
    view.Redraw();

    if (ON_UuidCompare(view.ActiveViewport().m_v.m_display_mode_id, modeId) != 0)
    {
        const std::string applied = AppliedDisplayModeName(view, view.ActiveViewport());
        throw std::runtime_error(
            "Rhino did not apply the display mode. The viewport " +
            (applied.empty() ? std::string("has a mode Rhino does not name")
                             : "still has '" + applied + "'") +
            ". Check it with rhino_display_modes.");
    }
}

} // namespace Rook
