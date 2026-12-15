using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using Grasshopper;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;

namespace Rook.GhMedia.UI
{
    /// <summary>
    /// Shared unified dark-mode Grasshopper node chrome for all active Rook Media &amp; Camera components:
    /// horizontal header bar, type-colored pin dots at exact SDK grip coordinates,
    /// visual-only display-row grouping, zoom LOD, central hit-test corridor,
    /// and standard Grasshopper state borders (Selected/Warning/Error/Locked).
    /// </summary>
    public class RookNodeAttributes : GH_ComponentAttributes
    {
        public const float SimplifiedCardZoomThreshold = 0.35f;
        public const float HidePinLabelsZoomThreshold = 0.50f;

        protected const float OuterCornerRadius = 7f;
        protected const float HeaderHeight = 28f;
        protected const int PinRowHeight = 20;
        protected const int DividerGap = 6;
        protected const float MinCentralCorridor = 28f;
        protected const float PinLabelPadding = 10f;
        protected const float DotRadius = 3.5f;
        protected const float BodyPaddingX = 6f;
        protected const float BodyPaddingBottom = 6f;

        private static readonly object MeasureLock = new();
        private static Bitmap? _measureBitmap;
        private static Graphics? _measureGraphics;
        private static readonly StringFormat TypographicMeasureFormat = new(StringFormat.GenericTypographic);
        protected static readonly StringFormat SingleLineEllipsisFormat = new()
        {
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap,
            LineAlignment = StringAlignment.Center,
        };
        protected static readonly StringFormat WrappedEllipsisFormat = new()
        {
            Trimming = StringTrimming.EllipsisCharacter,
            LineAlignment = StringAlignment.Near,
        };

        private RectangleF _headerRect;
        private int[] _visualInputOrder = Array.Empty<int>();
        private int[] _visualOutputOrder = Array.Empty<int>();
        private int _inputDividerBeforeDisplayIdx = -1;
        private bool _hasInputDivider;
        private float _inputDividerY;

        public RookNodeAttributes(IGH_Component owner) : base(owner)
        {
            EnsureLinkedParamAttributes(forceInvalidateDocumentCache: false);
        }

        internal float LastRenderedZoom { get; set; } = 1.0f;
        internal RectangleF HeaderRect => _headerRect;
        internal int[] VisualInputOrderForTest => (int[])_visualInputOrder.Clone();
        internal int[] VisualOutputOrderForTest => (int[])_visualOutputOrder.Clone();

        internal bool CanInteractWithCardControls(float zoom) => zoom >= SimplifiedCardZoomThreshold;
        internal bool CanShowPinLabelsAndTagTooltips(float zoom) => zoom >= HidePinLabelsZoomThreshold;

        protected virtual float GetDesiredCardWidth() => 180f;
        protected virtual float ComputeMinimumContentWidth() => 140f;
        protected virtual bool HasHeaderCollapseButton => false;
        protected virtual float ComputeBelowPinsHeight(float cardWidth) => 0f;
        protected virtual void LayoutBelowPins(RectangleF belowRect, RectangleF headerRect) { }
        protected virtual void RenderHeaderExtras(Graphics g, RectangleF headerRect, float zoom) { }
        protected virtual void RenderBelowPins(Graphics g, float zoom) { }

        protected RectangleF ComputeCentralCorridorBoundsForTest()
            => m_innerBounds;

        protected void EnsureLinkedParamAttributes(bool forceInvalidateDocumentCache)
        {
            bool changed = false;
            void AttachList(IList<IGH_Param> list)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var param = list[i];
                    if (param.Attributes is RookLinkedParamAttributes existing)
                    {
                        if (!ReferenceEquals(existing.Parent, this))
                        {
                            existing.Parent = this;
                            changed = true;
                        }
                    }
                    else
                    {
                        param.Attributes = new RookLinkedParamAttributes(param, this);
                        changed = true;
                    }
                }
            }

            AttachList(Owner.Params.Input);
            AttachList(Owner.Params.Output);

            if (changed || forceInvalidateDocumentCache)
            {
                try { Owner.OnAttributesChanged(); } catch { }
                try { Owner.OnPingDocument()?.DestroyAttributeCache(); } catch { }
            }
        }

        protected static float MeasureTextWidth(string? text, Font font, StringFormat? format = null)
        {
            if (string.IsNullOrEmpty(text))
                return 0f;

            lock (MeasureLock)
            {
                _measureBitmap ??= new Bitmap(1, 1);
                _measureGraphics ??= Graphics.FromImage(_measureBitmap);
                return _measureGraphics.MeasureString(text, font, 2000, format ?? TypographicMeasureFormat).Width;
            }
        }

        protected static float MeasureWrappedTextHeight(string? text, Font font, float maxWidth, StringFormat? format = null)
        {
            if (string.IsNullOrEmpty(text))
                return 0f;

            lock (MeasureLock)
            {
                _measureBitmap ??= new Bitmap(1, 1);
                _measureGraphics ??= Graphics.FromImage(_measureBitmap);
                return _measureGraphics.MeasureString(text, font, new SizeF(Math.Max(20f, maxWidth), 1000f), format ?? WrappedEllipsisFormat).Height;
            }
        }

        protected override void Layout()
        {
            EnsureLinkedParamAttributes(forceInvalidateDocumentCache: false);

            int cardX = (int)Math.Round(Pivot.X);
            int cardY = (int)Math.Round(Pivot.Y);

            bool drawFullNames = false;
            try { drawFullNames = CentralSettings.CanvasFullNames; } catch { }

            using var headerFont = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            using var pinFont = new Font("Segoe UI", 7.3f, FontStyle.Regular);

            _visualInputOrder = RookPinPalette.GetVisualInputOrder(Owner.ComponentGuid, Owner.Params.Input.Count);
            _visualOutputOrder = RookPinPalette.GetVisualOutputOrder(Owner.ComponentGuid, Owner.Params.Output.Count);
            _inputDividerBeforeDisplayIdx = RookPinPalette.GetInputDividerBeforeDisplayIndex(Owner, _visualInputOrder);

            float maxLeftLabelW = 0f;
            int maxLeftTagW = 0;
            for (int d = 0; d < _visualInputOrder.Length; d++)
            {
                int regIdx = _visualInputOrder[d];
                var p = Owner.Params.Input[regIdx];
                if (p.Attributes is RookLinkedParamAttributes linked)
                {
                    linked.PrepareTags();
                    maxLeftTagW = Math.Max(maxLeftTagW, linked.RequiredTagWidth);
                }

                var label = RookPinPalette.ResolvePinLabel(Owner.ComponentGuid, p, isInput: true, regIdx, drawFullNames);
                maxLeftLabelW = Math.Max(maxLeftLabelW, MeasureTextWidth(label, pinFont) + PinLabelPadding + DotRadius * 2f);
            }

            float maxRightLabelW = 0f;
            int maxRightTagW = 0;
            for (int d = 0; d < _visualOutputOrder.Length; d++)
            {
                int regIdx = _visualOutputOrder[d];
                var p = Owner.Params.Output[regIdx];
                if (p.Attributes is RookLinkedParamAttributes linked)
                {
                    linked.PrepareTags();
                    maxRightTagW = Math.Max(maxRightTagW, linked.RequiredTagWidth);
                }

                var label = RookPinPalette.ResolvePinLabel(Owner.ComponentGuid, p, isInput: false, regIdx, drawFullNames);
                maxRightLabelW = Math.Max(maxRightLabelW, MeasureTextWidth(label, pinFont) + PinLabelPadding + DotRadius * 2f);
            }

            int leftColW = (int)Math.Ceiling(maxLeftLabelW + maxLeftTagW);
            int rightColW = (int)Math.Ceiling(maxRightLabelW + maxRightTagW);
            if (_visualInputOrder.Length > 0) leftColW = Math.Max(leftColW, 28);
            if (_visualOutputOrder.Length > 0) rightColW = Math.Max(rightColW, 28);

            string titleText = drawFullNames ? Owner.Name : Owner.NickName;
            float titleWidth = MeasureTextWidth(titleText, headerFont);
            float headerMinW = 8f + 16f + 6f + titleWidth + (HasHeaderCollapseButton ? 28f : 12f);

            float minPinsW = leftColW + MinCentralCorridor + rightColW;
            float desiredW = GetDesiredCardWidth();
            float minContentW = ComputeMinimumContentWidth();
            int cardW = (int)Math.Ceiling(Math.Max(Math.Max(desiredW, Math.Max(minPinsW, headerMinW)), minContentW));

            _headerRect = new RectangleF(cardX, cardY, cardW, HeaderHeight);

            int pinsTop = cardY + (int)HeaderHeight + 4;
            int inputY = pinsTop;
            _hasInputDivider = false;
            _inputDividerY = 0f;

            for (int d = 0; d < _visualInputOrder.Length; d++)
            {
                if (d == _inputDividerBeforeDisplayIdx)
                {
                    _hasInputDivider = true;
                    _inputDividerY = inputY + (DividerGap * 0.5f);
                    inputY += DividerGap;
                }

                int regIdx = _visualInputOrder[d];
                var p = Owner.Params.Input[regIdx];
                int hitW = Math.Max(16, leftColW);
                var rowRect = new Rectangle(cardX, inputY, hitW, PinRowHeight);
                if (p.Attributes is RookLinkedParamAttributes linked)
                    linked.PositionTags(rowRect, isInput: true);
                else if (p.Attributes != null)
                    p.Attributes.Bounds = rowRect;

                inputY += PinRowHeight;
            }

            int outputY = pinsTop;
            for (int d = 0; d < _visualOutputOrder.Length; d++)
            {
                int regIdx = _visualOutputOrder[d];
                var p = Owner.Params.Output[regIdx];
                int hitW = Math.Max(16, rightColW);
                var rowRect = new Rectangle(cardX + cardW - hitW, outputY, hitW, PinRowHeight);
                if (p.Attributes is RookLinkedParamAttributes linked)
                    linked.PositionTags(rowRect, isInput: false);
                else if (p.Attributes != null)
                    p.Attributes.Bounds = rowRect;

                outputY += PinRowHeight;
            }

            int maxPinsBottom = Math.Max(pinsTop + 8, Math.Max(inputY, outputY));
            int pinsSectionHeight = maxPinsBottom - pinsTop;

            // Central corridor reserved strictly inside m_innerBounds for reliable body pick/drag/right-click.
            int corridorLeft = cardX + leftColW;
            int corridorWidth = Math.Max((int)MinCentralCorridor, cardW - leftColW - rightColW);
            m_innerBounds = new RectangleF(corridorLeft, cardY, corridorWidth, (maxPinsBottom - cardY) + 4f);

            float belowH = ComputeBelowPinsHeight(cardW);
            if (belowH > 0f)
            {
                var belowRect = new RectangleF(cardX + BodyPaddingX, maxPinsBottom + 4f, cardW - BodyPaddingX * 2f, belowH);
                LayoutBelowPins(belowRect, _headerRect);
                float totalH = (belowRect.Bottom - cardY) + BodyPaddingBottom;
                Bounds = new RectangleF(cardX, cardY, cardW, totalH);
            }
            else
            {
                _ = pinsSectionHeight;
                float totalH = (maxPinsBottom - cardY) + 6f;
                Bounds = new RectangleF(cardX, cardY, cardW, totalH);
            }

            Pivot = new PointF(cardX, cardY);
        }

        protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
        {
            if (channel != GH_CanvasChannel.Objects)
            {
                base.Render(canvas, graphics, channel);
                return;
            }

            float zoom = canvas?.Viewport?.Zoom ?? 1.0f;
            LastRenderedZoom = zoom;

            var gs = graphics.Save();
            try
            {
                RenderNodeBody(graphics, zoom);
            }
            finally
            {
                graphics.Restore(gs);
            }
        }

        internal void RenderForTest(Graphics graphics, float zoom)
        {
            LastRenderedZoom = zoom;
            var gs = graphics.Save();
            try
            {
                RenderNodeBody(graphics, zoom);
            }
            finally
            {
                graphics.Restore(gs);
            }
        }

        private void RenderNodeBody(Graphics g, float zoom)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;

            bool isLocked = Owner.Locked;
            bool isSelected = Selected;
            var msgLevel = Owner.RuntimeMessageLevel;
            if (Owner is IMediaCanvasNode mediaNode && mediaNode.RuntimeState.Phase == Execution.MediaNodePhase.Error)
                msgLevel = GH_RuntimeMessageLevel.Error;

            Color cardFill = isLocked
                ? Color.FromArgb(240, 26, 29, 36)
                : Color.FromArgb(248, 26, 29, 36);
            Color headerFill = isLocked
                ? Color.FromArgb(245, 33, 37, 46)
                : Color.FromArgb(255, 34, 38, 48);

            Color borderColor = Color.FromArgb(220, 58, 66, 82);
            float borderWidth = 1.2f;

            if (isLocked)
            {
                borderColor = Color.FromArgb(200, 71, 85, 105);
                borderWidth = 1.2f;
            }
            else if (isSelected)
            {
                borderColor = Color.FromArgb(255, 52, 211, 153);
                borderWidth = 2.0f;
            }
            else if (msgLevel == GH_RuntimeMessageLevel.Error)
            {
                borderColor = Color.FromArgb(255, 248, 113, 113);
                borderWidth = 2.0f;
            }
            else if (msgLevel == GH_RuntimeMessageLevel.Warning)
            {
                borderColor = Color.FromArgb(255, 251, 191, 36);
                borderWidth = 1.8f;
            }

            using (var bodyPath = RoundedRect(Bounds, OuterCornerRadius))
            {
                using (var bodyBrush = new SolidBrush(cardFill))
                    g.FillPath(bodyBrush, bodyPath);

                // Header band clipped cleanly inside top corners
                var clipState = g.Save();
                try
                {
                    g.SetClip(bodyPath, CombineMode.Intersect);
                    using (var hdrBrush = new SolidBrush(headerFill))
                        g.FillRectangle(hdrBrush, _headerRect);
                    using (var hdrSepPen = new Pen(Color.FromArgb(140, 52, 60, 76), 1f))
                        g.DrawLine(hdrSepPen, _headerRect.Left, _headerRect.Bottom, _headerRect.Right, _headerRect.Bottom);

                    if (isLocked)
                    {
                        using var hatchBrush = new HatchBrush(
                            HatchStyle.BackwardDiagonal,
                            Color.FromArgb(28, 148, 163, 184),
                            Color.Transparent);
                        g.FillPath(hatchBrush, bodyPath);
                    }
                }
                finally
                {
                    g.Restore(clipState);
                }

                if (isSelected)
                {
                    var glowRect = Bounds;
                    glowRect.Inflate(1.5f, 1.5f);
                    using var glowPath = RoundedRect(glowRect, OuterCornerRadius + 1.5f);
                    using var glowPen = new Pen(Color.FromArgb(75, 52, 211, 153), 3f);
                    g.DrawPath(glowPen, glowPath);
                }

                using (var borderPen = new Pen(borderColor, borderWidth))
                    g.DrawPath(borderPen, bodyPath);
            }

            RenderHeader(g, zoom, isLocked);
            RenderPins(g, zoom);
            RenderBelowPins(g, zoom);
        }

        private void RenderHeader(Graphics g, float zoom, bool isLocked)
        {
            var icon = Owner.Icon_24x24;
            if (icon != null)
            {
                var iconRect = new RectangleF(_headerRect.X + 8f, _headerRect.Y + (_headerRect.Height - 16f) * 0.5f, 16f, 16f);
                g.DrawImage(icon, iconRect);
            }

            if (zoom < SimplifiedCardZoomThreshold)
            {
                // Simplified LOD header (< 35%): phase indicator dot only, omit header text and collapse chevron.
                var simplifiedColor = isLocked
                    ? Color.FromArgb(148, 163, 184)
                    : (Owner is IMediaCanvasNode mn
                        ? GetPhaseColorForHeaderDot(mn.RuntimeState.Phase)
                        : Color.FromArgb(129, 140, 248));
                var dotRect = new RectangleF(_headerRect.Right - 18f, _headerRect.Y + (_headerRect.Height - 8f) * 0.5f, 8f, 8f);
                using var dotBrush = new SolidBrush(simplifiedColor);
                g.FillEllipse(dotBrush, dotRect);
                return;
            }

            RenderHeaderExtras(g, _headerRect, zoom);

            bool drawFullNames = false;
            try { drawFullNames = CentralSettings.CanvasFullNames; } catch { }
            string title = drawFullNames ? Owner.Name : Owner.NickName;
            if (isLocked)
                title += " · Locked";

            float rightReserve = HasHeaderCollapseButton ? 28f : 10f;
            var titleRect = new RectangleF(
                _headerRect.X + 29f,
                _headerRect.Y + 1f,
                Math.Max(12f, _headerRect.Width - 29f - rightReserve),
                _headerRect.Height - 2f);

            var titleColor = isLocked
                ? Color.FromArgb(170, 148, 163, 184)
                : Color.FromArgb(245, 241, 245, 249);
            using var titleFont = new Font("Segoe UI", 8.0f, FontStyle.Bold);
            using var titleBrush = new SolidBrush(titleColor);
            using var sf = new StringFormat
            {
                Trimming = StringTrimming.EllipsisCharacter,
                FormatFlags = StringFormatFlags.NoWrap,
                LineAlignment = StringAlignment.Center,
            };
            g.DrawString(title, titleFont, titleBrush, titleRect, sf);
        }

        private static Color GetPhaseColorForHeaderDot(Execution.MediaNodePhase phase) => phase switch
        {
            Execution.MediaNodePhase.Cached => Color.FromArgb(52, 211, 153),
            Execution.MediaNodePhase.Stale => Color.FromArgb(251, 191, 36),
            Execution.MediaNodePhase.Estimating or Execution.MediaNodePhase.Queued or Execution.MediaNodePhase.Running => Color.FromArgb(96, 165, 250),
            Execution.MediaNodePhase.Frozen => Color.FromArgb(34, 211, 238),
            Execution.MediaNodePhase.Error => Color.FromArgb(248, 113, 113),
            _ => Color.FromArgb(148, 163, 184),
        };

        private void RenderPins(Graphics g, float zoom)
        {
            if (zoom < SimplifiedCardZoomThreshold)
                return;

            bool showLabelsAndTags = CanShowPinLabelsAndTagTooltips(zoom);
            bool drawFullNames = false;
            if (showLabelsAndTags)
            {
                try { drawFullNames = CentralSettings.CanvasFullNames; } catch { }
            }

            if (_hasInputDivider && showLabelsAndTags)
            {
                using var divPen = new Pen(Color.FromArgb(120, 71, 85, 105), 1f);
                g.DrawLine(divPen, Bounds.Left + 8f, _inputDividerY, Bounds.Left + 92f, _inputDividerY);
            }

            using var pinFont = new Font("Segoe UI", 7.3f, FontStyle.Regular);
            using var leftSf = new StringFormat
            {
                Alignment = StringAlignment.Near,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap,
                Trimming = StringTrimming.EllipsisCharacter,
            };
            using var rightSf = new StringFormat
            {
                Alignment = StringAlignment.Far,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap,
                Trimming = StringTrimming.EllipsisCharacter,
            };

            for (int d = 0; d < _visualInputOrder.Length; d++)
            {
                int regIdx = _visualInputOrder[d];
                var p = Owner.Params.Input[regIdx];
                if (p.Attributes == null) continue;

                var (dotColor, labelColor) = RookPinPalette.ResolvePinColor(Owner.ComponentGuid, p, isInput: true, regIdx);
                var grip = p.Attributes.InputGrip;
                DrawPinDot(g, grip.X, grip.Y, dotColor);

                if (showLabelsAndTags)
                {
                    var pBounds = p.Attributes.Bounds;
                    int tagW = p.Attributes is RookLinkedParamAttributes lpa ? lpa.RequiredTagWidth : 0;
                    var textRect = new RectangleF(
                        Bounds.Left + DotRadius + 5f,
                        pBounds.Top,
                        Math.Max(8f, pBounds.Width - (DotRadius + 6f) - tagW),
                        pBounds.Height);
                    string label = RookPinPalette.ResolvePinLabel(Owner.ComponentGuid, p, isInput: true, regIdx, drawFullNames);
                    using var brush = new SolidBrush(labelColor);
                    g.DrawString(label, pinFont, brush, textRect, leftSf);

                    if (p.Attributes is RookLinkedParamAttributes linked)
                        linked.RenderStateTags(g);
                }
            }

            for (int d = 0; d < _visualOutputOrder.Length; d++)
            {
                int regIdx = _visualOutputOrder[d];
                var p = Owner.Params.Output[regIdx];
                if (p.Attributes == null) continue;

                var (dotColor, labelColor) = RookPinPalette.ResolvePinColor(Owner.ComponentGuid, p, isInput: false, regIdx);
                var grip = p.Attributes.OutputGrip;
                DrawPinDot(g, grip.X, grip.Y, dotColor);

                if (showLabelsAndTags)
                {
                    var pBounds = p.Attributes.Bounds;
                    int tagW = p.Attributes is RookLinkedParamAttributes lpa ? lpa.RequiredTagWidth : 0;
                    var textRect = new RectangleF(
                        pBounds.Left + tagW,
                        pBounds.Top,
                        Math.Max(8f, (Bounds.Right - DotRadius - 5f) - (pBounds.Left + tagW)),
                        pBounds.Height);
                    string label = RookPinPalette.ResolvePinLabel(Owner.ComponentGuid, p, isInput: false, regIdx, drawFullNames);
                    using var brush = new SolidBrush(labelColor);
                    g.DrawString(label, pinFont, brush, textRect, rightSf);

                    if (p.Attributes is RookLinkedParamAttributes linked)
                        linked.RenderStateTags(g);
                }
            }
        }

        private static void DrawPinDot(Graphics g, float x, float y, Color fillColor)
        {
            var rect = new RectangleF(x - DotRadius, y - DotRadius, DotRadius * 2f, DotRadius * 2f);
            using var fill = new SolidBrush(fillColor);
            using var ring = new Pen(Color.FromArgb(255, 17, 19, 25), 1.2f);
            g.FillEllipse(fill, rect);
            g.DrawEllipse(ring, rect);
        }

        protected static GraphicsPath RoundedRect(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            float r = Math.Min(radius, Math.Min(rect.Width, rect.Height) * 0.5f);
            if (r <= 0.1f)
            {
                path.AddRectangle(rect);
                return path;
            }

            float d = r * 2f;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }
    }
}
