using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;

namespace Rook.GhMedia.UI
{
    internal readonly record struct PickerPillDescriptor(
        string Label,
        string ValueText,
        Action<Point> OpenPopup);

    internal interface IRookPickerPillHost
    {
        IReadOnlyList<PickerPillDescriptor> GetPickerPills();
        string? PickerStatusCaption { get; }
        Color PickerStatusColor { get; }
    }

    /// <summary>
    /// Compact dark-mode card attributes for Rook Preset pickers (<c>Rook → Presets</c>),
    /// inheriting <see cref="RookNodeAttributes"/> chrome, zoom LOD thresholds, and lock styling
    /// while rendering 1–2 clickable dropdown pills and an optional status caption.
    /// Ordinary right-click context menus and right-drag canvas panning remain completely untouched.
    /// </summary>
    public sealed class RookPickerAttributes : RookNodeAttributes
    {
        private const float PillHeight = 22f;
        private const float PillGap = 4f;
        private const float CaptionHeight = 14f;
        private const float CardWidth = 216f;

        private readonly List<RectangleF> _pillRects = new();
        private RectangleF _captionRect;

        public RookPickerAttributes(IGH_Component owner) : base(owner)
        {
        }

        internal IReadOnlyList<RectangleF> PillRectsForTest => _pillRects;

        protected override float GetDesiredCardWidth() => CardWidth;
        protected override float ComputeMinimumContentWidth() => CardWidth;

        protected override float ComputeBelowPinsHeight(float cardWidth)
        {
            if (Owner is not IRookPickerPillHost host)
                return 0f;

            var pills = host.GetPickerPills();
            if (pills.Count == 0 && string.IsNullOrWhiteSpace(host.PickerStatusCaption))
                return 0f;

            float height = 0f;
            if (pills.Count > 0)
                height += pills.Count * PillHeight + (pills.Count - 1) * PillGap;

            if (!string.IsNullOrWhiteSpace(host.PickerStatusCaption))
            {
                if (height > 0f) height += 3f;
                height += CaptionHeight;
            }

            return height;
        }

        protected override void LayoutBelowPins(RectangleF belowRect, RectangleF headerRect)
        {
            _pillRects.Clear();
            _captionRect = RectangleF.Empty;

            if (Owner is not IRookPickerPillHost host)
                return;

            var pills = host.GetPickerPills();
            float y = belowRect.Y;
            for (int i = 0; i < pills.Count; i++)
            {
                var rect = new RectangleF(belowRect.X, y, belowRect.Width, PillHeight);
                _pillRects.Add(rect);
                y += PillHeight + PillGap;
            }

            if (!string.IsNullOrWhiteSpace(host.PickerStatusCaption))
            {
                if (pills.Count > 0) y -= (PillGap - 3f);
                _captionRect = new RectangleF(belowRect.X + 2f, y, Math.Max(16f, belowRect.Width - 4f), CaptionHeight);
            }
        }

        protected override void RenderBelowPins(Graphics g, float zoom)
        {
            if (zoom < SimplifiedCardZoomThreshold || Owner is not IRookPickerPillHost host)
                return;

            var pills = host.GetPickerPills();
            bool isLocked = Owner.Locked;

            using var pillFill = new SolidBrush(isLocked ? Color.FromArgb(210, 26, 31, 44) : Color.FromArgb(255, 30, 36, 51));
            using var pillBorder = new Pen(isLocked ? Color.FromArgb(140, 59, 69, 91) : Color.FromArgb(220, 59, 69, 91), 1.0f);
            using var labelFont = new Font("Segoe UI", 6.8f, FontStyle.Regular);
            using var valueFont = new Font("Segoe UI", 7.4f, FontStyle.Bold);
            using var captionFont = new Font("Segoe UI", 6.7f, FontStyle.Regular);
            using var labelBrush = new SolidBrush(Color.FromArgb(148, 163, 184));
            using var valueBrush = new SolidBrush(isLocked ? Color.FromArgb(170, 203, 213, 225) : Color.FromArgb(245, 241, 245, 249));
            using var chevPen = new Pen(isLocked ? Color.FromArgb(130, 148, 163, 184) : Color.FromArgb(220, 203, 213, 225), 1.4f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
            };

            for (int i = 0; i < pills.Count && i < _pillRects.Count; i++)
            {
                var rect = _pillRects[i];
                var pill = pills[i];
                using var path = RoundedRect(rect, 4f);
                g.FillPath(pillFill, path);
                g.DrawPath(pillBorder, path);

                float contentLeft = rect.X + 6f;
                float chevRight = rect.Right - 8f;
                float chevCenterX = rect.Right - 10f;
                float chevCenterY = rect.Y + rect.Height * 0.5f;

                if (!string.IsNullOrWhiteSpace(pill.Label))
                {
                    float lblW = MeasureTextWidth(pill.Label, labelFont) + 6f;
                    var lblRect = new RectangleF(contentLeft, rect.Y, Math.Min(lblW, rect.Width * 0.36f), rect.Height);
                    g.DrawString(pill.Label, labelFont, labelBrush, lblRect, SingleLineEllipsisFormat);
                    contentLeft = lblRect.Right + 2f;
                }

                var valRect = new RectangleF(contentLeft, rect.Y, Math.Max(12f, chevRight - 8f - contentLeft), rect.Height);
                g.DrawString(pill.ValueText, valueFont, valueBrush, valRect, SingleLineEllipsisFormat);

                g.DrawLines(chevPen, new[]
                {
                    new PointF(chevCenterX - 3f, chevCenterY - 1.5f),
                    new PointF(chevCenterX, chevCenterY + 2f),
                    new PointF(chevCenterX + 3f, chevCenterY - 1.5f),
                });
            }

            if (!string.IsNullOrWhiteSpace(host.PickerStatusCaption) && !_captionRect.IsEmpty)
            {
                using var capBrush = new SolidBrush(host.PickerStatusColor);
                g.DrawString(host.PickerStatusCaption, captionFont, capBrush, _captionRect, SingleLineEllipsisFormat);
            }
        }

        public override GH_ObjectResponse RespondToMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (e.Button == MouseButtons.Left
                && sender != null
                && Owner is IRookPickerPillHost host
                && !Owner.Locked
                && CanInteractWithCardControls(sender.Viewport?.Zoom ?? 1.0f))
            {
                var pills = host.GetPickerPills();
                for (int i = 0; i < pills.Count && i < _pillRects.Count; i++)
                {
                    var pillRect = _pillRects[i];
                    if (pillRect.Contains(e.CanvasLocation))
                    {
                        var controlPt = sender.Viewport!.ProjectPoint(new PointF(pillRect.Left, pillRect.Bottom));
                        var screenPt = sender.PointToScreen(Point.Round(controlPt));
                        pills[i].OpenPopup(screenPt);
                        return GH_ObjectResponse.Handled;
                    }
                }
            }

            return base.RespondToMouseDown(sender, e);
        }

        internal bool TryHandleLeftClickForTest(PointF canvasPt, float zoom, Action<Point>? popupObserver = null)
        {
            if (Owner is not IRookPickerPillHost host || Owner.Locked || !CanInteractWithCardControls(zoom))
                return false;

            var pills = host.GetPickerPills();
            for (int i = 0; i < pills.Count && i < _pillRects.Count; i++)
            {
                var pillRect = _pillRects[i];
                if (pillRect.Contains(canvasPt))
                {
                    if (popupObserver != null)
                        popupObserver(Point.Round(new PointF(pillRect.Left, pillRect.Bottom)));
                    else
                        pills[i].OpenPopup(Point.Round(new PointF(pillRect.Left, pillRect.Bottom)));
                    return true;
                }
            }
            return false;
        }
    }
}
