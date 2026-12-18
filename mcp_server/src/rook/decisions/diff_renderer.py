"""Pure-Pillow offscreen 3-view (XY / XZ / YZ) synthetic orthographic diff PNG renderer."""

from __future__ import annotations

import io
from typing import Mapping, Sequence

from PIL import Image, ImageDraw, ImageFont

from ..reconcile.models import ShapeMetrics
from .models import ImageAsset

RENDER_WIDTH = 960
RENDER_HEIGHT = 480
HEADER_HEIGHT = 40
PANEL_WIDTH = RENDER_WIDTH // 3
PANEL_HEIGHT = RENDER_HEIGHT - HEADER_HEIGHT
PANEL_PAD = 26
MIN_WORLD_SPAN = 0.25
MIN_BOX_PIXELS = 4.0

_BG_COLOR = (248, 249, 250)
_PANEL_BG = (255, 255, 255)
_BORDER_COLOR = (210, 214, 220)
_GRID_COLOR = (238, 241, 245)
_CONTEXT_COLOR = (203, 213, 225)
_CAND_COLOR = (214, 39, 40)
_TARGET_COLOR = (31, 119, 180)
_DATUM_COLOR = (100, 116, 139)
_TEXT_DARK = (26, 29, 33)
_PILL_TEXT = (255, 255, 255)


def _axis_range(vals_min: Sequence[float], vals_max: Sequence[float]) -> tuple[float, float]:
    lo = min(vals_min)
    hi = max(vals_max)
    span = hi - lo
    if span < MIN_WORLD_SPAN:
        mid = 0.5 * (lo + hi)
        lo = mid - 0.5 * MIN_WORLD_SPAN
        hi = mid + 0.5 * MIN_WORLD_SPAN
        span = MIN_WORLD_SPAN
    pad = span * 0.18
    return (lo - pad, hi + pad)


def _draw_dashed_rect(
    draw: ImageDraw.ImageDraw,
    x0: float,
    y0: float,
    x1: float,
    y1: float,
    *,
    color: tuple[int, int, int],
    width: int = 2,
    dash: int = 6,
    gap: int = 4,
) -> None:
    edges = [
        ((x0, y0), (x1, y0)),
        ((x1, y0), (x1, y1)),
        ((x1, y1), (x0, y1)),
        ((x0, y1), (x0, y0)),
    ]
    for (ax, ay), (bx, by) in edges:
        dx = bx - ax
        dy = by - ay
        length = (dx * dx + dy * dy) ** 0.5
        if length <= 0.5:
            continue
        ux, uy = dx / length, dy / length
        pos = 0.0
        while pos < length:
            end = min(length, pos + dash)
            draw.line(
                [(ax + ux * pos, ay + uy * pos), (ax + ux * end, ay + uy * end)],
                fill=color,
                width=width,
            )
            pos += dash + gap


def _draw_pill_label(
    draw: ImageDraw.ImageDraw,
    font: ImageFont.ImageFont | ImageFont.FreeTypeFont,
    cx: float,
    cy: float,
    text: str,
    *,
    fill: tuple[int, int, int],
    clip_box: tuple[float, float, float, float],
    used_boxes: list[tuple[float, float, float, float]],
    stagger_idx: int,
    skip_on_collision: bool = False,
) -> bool:
    bbox = draw.textbbox((0, 0), text, font=font)
    tw = max(8, bbox[2] - bbox[0]) + 8
    th = max(10, bbox[3] - bbox[1]) + 4

    offsets = (
        (0, -th - 2),
        (0, 6),
        (-tw - 4, -th // 2),
        (6, -th // 2),
        (-tw // 2, -2 * th - 4),
        (-tw // 2, th + 8),
    )
    ordered = offsets[stagger_idx % len(offsets) :] + offsets[: stagger_idx % len(offsets)]

    chosen: tuple[float, float, float, float] | None = None
    for ox, oy in ordered:
        lx0 = max(clip_box[0] + 2, min(clip_box[2] - tw - 2, cx - tw * 0.5 + ox))
        ly0 = max(clip_box[1] + 2, min(clip_box[3] - th - 2, cy + oy))
        cand = (lx0, ly0, lx0 + tw, ly0 + th)
        overlaps = any(
            not (cand[2] < u[0] or cand[0] > u[2] or cand[3] < u[1] or cand[1] > u[3])
            for u in used_boxes
        )
        if not overlaps:
            chosen = cand
            break
    if chosen is None:
        if skip_on_collision:
            return False
        lx0 = max(clip_box[0] + 2, min(clip_box[2] - tw - 2, cx - tw * 0.5))
        ly0 = max(clip_box[1] + 2, min(clip_box[3] - th - 2, cy - th * 0.5))
        chosen = (lx0, ly0, lx0 + tw, ly0 + th)

    used_boxes.append(chosen)
    draw.rectangle(list(chosen), fill=fill)
    draw.text((chosen[0] + 4, chosen[1] + 1), text, fill=_PILL_TEXT, font=font)
    return True


def render_three_view_diff_png(
    *,
    title: str,
    target_shape: ShapeMetrics | None,
    candidate_shapes: Sequence[tuple[str, ShapeMetrics]],
    context_shapes: Sequence[ShapeMetrics] = (),
    revit_datums: Mapping[str, float] | None = None,
    target_label: str = "T1",
) -> ImageAsset | None:
    """Render an in-memory `960x480` 3-view orthographic diff PNG (`XY`, `XZ`, `YZ`).

    Returns `None` gracefully when `target_shape` is absent or invalid (e.g., planar
    degenerate handling uses `MIN_WORLD_SPAN` / `MIN_BOX_PIXELS` clamping when valid).
    """
    if target_shape is None or not target_shape.is_valid:
        return None

    focus: list[ShapeMetrics] = [target_shape]
    focus.extend(sh for _lbl, sh in candidate_shapes if sh.is_valid)
    all_shapes = [*focus, *(sh for sh in context_shapes if sh.is_valid)]

    xs_min = [s.bbox_min[0] for s in focus]
    xs_max = [s.bbox_max[0] for s in focus]
    ys_min = [s.bbox_min[1] for s in focus]
    ys_max = [s.bbox_max[1] for s in focus]
    zs_min = [s.bbox_min[2] for s in focus]
    zs_max = [s.bbox_max[2] for s in focus]

    if revit_datums and zs_min and zs_max:
        z_focus_lo, z_focus_hi = min(zs_min), max(zs_max)
        z_pad = max(z_focus_hi - z_focus_lo, 2.0) * 1.5
        for z_val in revit_datums.values():
            zf = float(z_val)
            if (z_focus_lo - z_pad) <= zf <= (z_focus_hi + z_pad):
                zs_min.append(zf)
                zs_max.append(zf)

    # Expand window modestly if context slightly extends around focus without dwarfing small targets
    x_lo, x_hi = _axis_range(xs_min, xs_max)
    y_lo, y_hi = _axis_range(ys_min, ys_max)
    z_lo, z_hi = _axis_range(zs_min, zs_max)

    img = Image.new("RGB", (RENDER_WIDTH, RENDER_HEIGHT), _BG_COLOR)
    draw = ImageDraw.Draw(img)
    font = ImageFont.load_default()

    # Header & legend bar
    clean_title = (title or "Reconciliation Diff")[:76]
    draw.text((14, 13), clean_title, fill=_TEXT_DARK, font=font)
    draw.rectangle([RENDER_WIDTH - 295, 13, RENDER_WIDTH - 281, 25], outline=_CAND_COLOR, width=2)
    draw.text((RENDER_WIDTH - 275, 13), "Before (C1..Ck)", fill=_CAND_COLOR, font=font)
    draw.rectangle([RENDER_WIDTH - 155, 13, RENDER_WIDTH - 141, 25], outline=_TARGET_COLOR, width=2)
    draw.text((RENDER_WIDTH - 135, 13), f"After ({target_label})", fill=_TARGET_COLOR, font=font)

    views = [
        ("Plan (XY)", 0, 1, (x_lo, x_hi), (y_lo, y_hi), False),
        ("Front (XZ)", 0, 2, (x_lo, x_hi), (z_lo, z_hi), True),
        ("Side (YZ)", 1, 2, (y_lo, y_hi), (z_lo, z_hi), True),
    ]

    for p_idx, (v_title, ax_h, ax_v, (h_lo, h_hi), (v_lo, v_hi), has_z) in enumerate(views):
        px0 = p_idx * PANEL_WIDTH + 6
        py0 = HEADER_HEIGHT + 4
        px1 = (p_idx + 1) * PANEL_WIDTH - 6
        py1 = RENDER_HEIGHT - 8
        draw.rectangle([px0, py0, px1, py1], fill=_PANEL_BG, outline=_BORDER_COLOR, width=1)
        draw.text((px0 + 8, py0 + 6), v_title, fill=_TEXT_DARK, font=font)

        ix0 = px0 + PANEL_PAD
        iy0 = py0 + PANEL_PAD
        ix1 = px1 - PANEL_PAD
        iy1 = py1 - PANEL_PAD
        draw_w = max(1.0, ix1 - ix0)
        draw_h = max(1.0, iy1 - iy0)

        h_span = max(MIN_WORLD_SPAN, h_hi - h_lo)
        v_span = max(MIN_WORLD_SPAN, v_hi - v_lo)
        scale = min(draw_w / h_span, draw_h / v_span)
        x_off = ix0 + 0.5 * (draw_w - h_span * scale)
        y_off = iy0 + 0.5 * (draw_h - v_span * scale)

        def _proj(sh: ShapeMetrics) -> tuple[float, float, float, float]:
            sx0 = x_off + (sh.bbox_min[ax_h] - h_lo) * scale
            sx1 = x_off + (sh.bbox_max[ax_h] - h_lo) * scale
            # Invert vertical axis so +Y/+Z is up
            sy1 = y_off + (v_hi - sh.bbox_min[ax_v]) * scale
            sy0 = y_off + (v_hi - sh.bbox_max[ax_v]) * scale
            if (sx1 - sx0) < MIN_BOX_PIXELS:
                midx = 0.5 * (sx0 + sx1)
                sx0 = midx - 0.5 * MIN_BOX_PIXELS
                sx1 = midx + 0.5 * MIN_BOX_PIXELS
            if (sy1 - sy0) < MIN_BOX_PIXELS:
                midy = 0.5 * (sy0 + sy1)
                sy0 = midy - 0.5 * MIN_BOX_PIXELS
                sy1 = midy + 0.5 * MIN_BOX_PIXELS
            return (sx0, sy0, sx1, sy1)

        # Light center gridlines
        draw.line([(ix0, 0.5 * (iy0 + iy1)), (ix1, 0.5 * (iy0 + iy1))], fill=_GRID_COLOR, width=1)
        draw.line([(0.5 * (ix0 + ix1), iy0), (0.5 * (ix0 + ix1), iy1)], fill=_GRID_COLOR, width=1)

        # Revit horizontal datum lines in elevation views
        if has_z and revit_datums:
            for d_name, z_val in revit_datums.items():
                if v_lo <= z_val <= v_hi:
                    dy = y_off + (v_hi - z_val) * scale
                    draw.line([(ix0, dy), (ix1, dy)], fill=_DATUM_COLOR, width=1)
                    draw.text((ix0 + 2, dy - 11), f"{d_name}:{z_val:.2f}m", fill=_DATUM_COLOR, font=font)

        # Faint context outlines clipped within view window
        for ctx in all_shapes:
            if ctx in focus:
                continue
            cx0, cy0, cx1, cy1 = _proj(ctx)
            rx0 = max(px0 + 2, cx0)
            ry0 = max(py0 + 2, cy0)
            rx1 = min(px1 - 2, cx1)
            ry1 = min(py1 - 2, cy1)
            if rx1 < rx0 or ry1 < ry0:
                continue
            draw.rectangle(
                [rx0, ry0, rx1, ry1],
                outline=_CONTEXT_COLOR,
                width=1,
            )

        used_label_boxes: list[tuple[float, float, float, float]] = []
        clip = (float(px0 + 2), float(py0 + 18), float(px1 - 2), float(py1 - 2))

        for idx, (lbl, csh) in enumerate(candidate_shapes):
            if not csh.is_valid:
                continue
            rx0, ry0, rx1, ry1 = _proj(csh)
            _draw_dashed_rect(draw, rx0, ry0, rx1, ry1, color=_CAND_COLOR, width=2)
            _draw_pill_label(
                draw,
                font,
                0.5 * (rx0 + rx1),
                ry0,
                lbl,
                fill=_CAND_COLOR,
                clip_box=clip,
                used_boxes=used_label_boxes,
                stagger_idx=idx,
            )

        tx0, ty0, tx1, ty1 = _proj(target_shape)
        draw.rectangle([tx0, ty0, tx1, ty1], outline=_TARGET_COLOR, width=2)
        _draw_pill_label(
            draw,
            font,
            0.5 * (tx0 + tx1),
            ty1,
            target_label,
            fill=_TARGET_COLOR,
            clip_box=clip,
            used_boxes=used_label_boxes,
            stagger_idx=len(candidate_shapes) + 1,
        )

    buf = io.BytesIO()
    img.save(buf, format="PNG", optimize=True)
    return ImageAsset(data=buf.getvalue(), mime_type="image/png", label="diff_img")


def render_plan_zone_highlight_png(
    *,
    title: str,
    target_shapes: Sequence[ShapeMetrics],
    cluster_summaries: Sequence[tuple[str, Sequence[ShapeMetrics]]],
    target_label: str = "T1",
) -> ImageAsset | None:
    """Render a 640x480 2D XY floorplate overview highlighting `target_shapes` in scene context."""
    valid_targets = [s for s in target_shapes if s is not None and s.is_valid]
    if not valid_targets:
        return None

    valid_clusters: list[tuple[str, list[ShapeMetrics]]] = []
    for lbl, shapes in cluster_summaries:
        clean_sh = [s for s in shapes if s is not None and s.is_valid]
        if clean_sh:
            valid_clusters.append((str(lbl or "").strip()[:18], clean_sh))

    bound_shapes: list[ShapeMetrics] = [*valid_targets]
    for _lbl, c_shapes in valid_clusters:
        bound_shapes.extend(c_shapes)

    x_lo, x_hi = _axis_range(
        [s.bbox_min[0] for s in bound_shapes],
        [s.bbox_max[0] for s in bound_shapes],
    )
    y_lo, y_hi = _axis_range(
        [s.bbox_min[1] for s in bound_shapes],
        [s.bbox_max[1] for s in bound_shapes],
    )

    width, height = 640, 480
    img = Image.new("RGB", (width, height), _BG_COLOR)
    draw = ImageDraw.Draw(img)
    font = ImageFont.load_default()

    clean_title = (title or "Plan Zone Overview")[:64]
    draw.text((14, 13), clean_title, fill=_TEXT_DARK, font=font)
    draw.rectangle([width - 145, 13, width - 131, 25], outline=_TARGET_COLOR, width=2)
    draw.text((width - 125, 13), f"Target ({target_label})", fill=_TARGET_COLOR, font=font)

    px0, py0 = 8, HEADER_HEIGHT + 4
    px1, py1 = width - 8, height - 8
    draw.rectangle([px0, py0, px1, py1], fill=_PANEL_BG, outline=_BORDER_COLOR, width=1)
    draw.text((px0 + 8, py0 + 6), "Plan Zone Context (XY)", fill=_TEXT_DARK, font=font)

    ix0, iy0 = px0 + PANEL_PAD, py0 + PANEL_PAD
    ix1, iy1 = px1 - PANEL_PAD, py1 - PANEL_PAD
    draw_w = max(1.0, ix1 - ix0)
    draw_h = max(1.0, iy1 - iy0)
    x_span = max(MIN_WORLD_SPAN, x_hi - x_lo)
    y_span = max(MIN_WORLD_SPAN, y_hi - y_lo)
    scale = min(draw_w / x_span, draw_h / y_span)
    x_off = ix0 + 0.5 * (draw_w - x_span * scale)
    y_off = iy0 + 0.5 * (draw_h - y_span * scale)

    def _proj_xy(sh: ShapeMetrics) -> tuple[float, float, float, float]:
        sx0 = x_off + (sh.bbox_min[0] - x_lo) * scale
        sx1 = x_off + (sh.bbox_max[0] - x_lo) * scale
        sy1 = y_off + (y_hi - sh.bbox_min[1]) * scale
        sy0 = y_off + (y_hi - sh.bbox_max[1]) * scale
        if (sx1 - sx0) < MIN_BOX_PIXELS:
            midx = 0.5 * (sx0 + sx1)
            sx0, sx1 = midx - 0.5 * MIN_BOX_PIXELS, midx + 0.5 * MIN_BOX_PIXELS
        if (sy1 - sy0) < MIN_BOX_PIXELS:
            midy = 0.5 * (sy0 + sy1)
            sy0, sy1 = midy - 0.5 * MIN_BOX_PIXELS, midy + 0.5 * MIN_BOX_PIXELS
        return (sx0, sy0, sx1, sy1)

    draw.line([(ix0, 0.5 * (iy0 + iy1)), (ix1, 0.5 * (iy0 + iy1))], fill=_GRID_COLOR, width=1)
    draw.line([(0.5 * (ix0 + ix1), iy0), (0.5 * (ix0 + ix1), iy1)], fill=_GRID_COLOR, width=1)

    cluster_boxes: list[tuple[str, tuple[float, float, float, float]]] = []
    for lbl, c_shapes in valid_clusters:
        u0 = float("inf")
        v0 = float("inf")
        u1 = float("-inf")
        v1 = float("-inf")
        for csh in c_shapes:
            rx0, ry0, rx1, ry1 = _proj_xy(csh)
            draw.rectangle([rx0, ry0, rx1, ry1], outline=_CONTEXT_COLOR, width=1)
            u0, v0 = min(u0, rx0), min(v0, ry0)
            u1, v1 = max(u1, rx1), max(v1, ry1)
        if lbl and u1 >= u0 and v1 >= v0:
            cluster_boxes.append((lbl, (u0, v0, u1, v1)))

    tu0 = float("inf")
    tv0 = float("inf")
    tu1 = float("-inf")
    tv1 = float("-inf")
    for tsh in valid_targets:
        tx0, ty0, tx1, ty1 = _proj_xy(tsh)
        draw.rectangle([tx0, ty0, tx1, ty1], outline=_TARGET_COLOR, width=2)
        tu0, tv0 = min(tu0, tx0), min(tv0, ty0)
        tu1, tv1 = max(tu1, tx1), max(tv1, ty1)

    used_label_boxes: list[tuple[float, float, float, float]] = []
    clip = (float(px0 + 2), float(py0 + 18), float(px1 - 2), float(py1 - 2))
    # Reserve target label pill FIRST so dense neighbor labels cannot occlude T1.
    _draw_pill_label(
        draw,
        font,
        0.5 * (tu0 + tu1),
        tv1,
        target_label,
        fill=_TARGET_COLOR,
        clip_box=clip,
        used_boxes=used_label_boxes,
        stagger_idx=0,
        skip_on_collision=False,
    )
    for idx, (lbl, (cx0, cy0, cx1, _cy1)) in enumerate(cluster_boxes):
        _draw_pill_label(
            draw,
            font,
            0.5 * (cx0 + cx1),
            cy0,
            lbl,
            fill=_DATUM_COLOR,
            clip_box=clip,
            used_boxes=used_label_boxes,
            stagger_idx=idx + 1,
            skip_on_collision=True,
        )

    buf = io.BytesIO()
    img.save(buf, format="PNG", optimize=True)
    return ImageAsset(data=buf.getvalue(), mime_type="image/png", label="plan_zone_img")
