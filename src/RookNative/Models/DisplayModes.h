// DisplayModes.h
//
// Finds a display mode by name and reads back the one a view shows, for every
// route that sets one. Header-only. MUST only be used on the main thread.
//
// Never type a display mode name into _-SetDisplayMode. For a name the command
// does not accept it waits at "Select a display mode", which blocks Rhino, and
// a name with a space is cut at the space, so "Copy of Pen" selects "Pen".

#pragma once

#include "Models/DocumentHelpers.h"

#include <stdexcept>
#include <string>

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

// The id of the display mode with this name (case-insensitive).
// Throws std::invalid_argument, naming the available modes, if there is none.
inline ON_UUID ResolveDisplayModeByName(const std::string& name)
{
    const ON_wString wName = Utf8ToWide(name);

    const DisplayAttrsMgrListDesc* pDesc =
        CRhinoDisplayAttrsMgr::FindDisplayAttrsDesc(static_cast<const wchar_t*>(wName));
    if (pDesc && pDesc->m_pAttrs)
        return pDesc->m_pAttrs->Id();

    // The SDK looks up the localized name, but Rook lists the English one.
    DisplayAttrsMgrList modes;
    const int count = CRhinoDisplayAttrsMgr::GetDisplayAttrsList(modes);
    for (int i = 0; i < count; ++i)
    {
        const CDisplayPipelineAttributes* pAttrs = modes[i].m_pAttrs;
        if (pAttrs && wName.CompareNoCase(pAttrs->EnglishName()) == 0)
            return pAttrs->Id();
    }

    throw std::invalid_argument(
        "Display mode '" + name + "' not found. Nothing was changed. "
        "Use one of these names exactly (rhino_display_modes lists them): " +
        DisplayModeNames());
}

// The name of the display mode the view's active viewport has now. On a layout
// page that is the page itself, or the active detail; other details keep theirs.
inline std::string AppliedDisplayModeName(const CRhinoView& view)
{
    const CDisplayPipelineAttributes* pAttrs =
        CRhinoDisplayAttrsMgr::FindDisplayAttrs(view.ActiveViewport().m_v.m_display_mode_id);
    return pAttrs ? WideToUtf8(pAttrs->EnglishName()) : "current";
}

// Sets the display mode of the view's active viewport.
// Throws std::runtime_error if Rhino did not take it.
inline void ApplyDisplayMode(CRhinoView& view, const ON_UUID& modeId)
{
    view.ActiveViewport().SetDisplayMode(modeId);
    view.Redraw();

    if (ON_UuidCompare(view.ActiveViewport().m_v.m_display_mode_id, modeId) != 0)
    {
        throw std::runtime_error(
            "Rhino did not apply the display mode. The viewport still has '" +
            AppliedDisplayModeName(view) + "'. Check it with rhino_display_modes.");
    }
}

} // namespace Rook
