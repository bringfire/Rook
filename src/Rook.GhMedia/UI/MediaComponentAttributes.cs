using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Rook.GhMedia.Execution;

namespace Rook.GhMedia.UI
{
    public interface IMediaCanvasNode
    {
        MediaNodeRuntimeState RuntimeState { get; }
        bool SupportsRunAndFreeze { get; }
        bool HasActiveExecution => false;
        float ExpandedCardWidth { get; set; }
        float ExpandedCardHeight { get; set; }
        bool IsPreviewCollapsed { get; set; }
        bool IsVerifyingLocalClip => false;
        string UnmaterializedPlaceholderText => "Ready\nClick Run to execute";
        void OnRunOrCancelClicked();
        void OnFreezeToggled();
        void OnStudioHandOffRequested();
        void OnPageChanged(int clampedPage) { }
        void CommitLayoutChange(
            string undoName,
            float oldWidth,
            float oldHeight,
            bool oldCollapsed,
            float newWidth,
            float newHeight,
            bool newCollapsed)
        { }
    }

    /// <summary>
    /// Unified dark-mode attributes for all Rook Media components, inheriting the shared
    /// <see cref="RookNodeAttributes"/> pin chrome and adding an adaptive 1↔2-row status/cost strip,
    /// collapsible thumbnail viewport, footer Run/Freeze/Pager controls, resize grip, and Studio double-click.
    /// </summary>
    public class MediaComponentAttributes : RookNodeAttributes
    {
        public const float DefaultCardWidth = 220f;
        public const float DefaultCardHeight = 185f;
        public const float MinCardWidth = 190f;
        public const float MinCardHeight = 148f;
        public const float MaxCardWidth = 720f;
        public const float MaxCardHeight = 720f;

        protected const float StatusRowHeight = 20f;
        protected const float StatusTwoRowHeight = 36f;
        protected const float StatusWrappedTwoRowHeight = 48f;
        protected const float FooterBarHeight = 24f;
        protected const float CollapseBtnSize = 18f;

        private float _fallbackWidth = DefaultCardWidth;
        private float _fallbackHeight = DefaultCardHeight;

        protected RectangleF _cardRect;
        protected RectangleF _collapseBtnRect;
        protected RectangleF _statusStripRect;
        protected RectangleF _thumbRect;
        protected RectangleF _runBtnRect;
        protected RectangleF _freezeBtnRect;
        protected RectangleF _prevPageRect;
        protected RectangleF _nextPageRect;
        protected RectangleF _resizeGripRect;

        private bool _resizing;
        private PointF _resizeStartCanvasPt;
        private SizeF _resizeStartSize;
        private WeakReference<GH_Canvas>? _capturingCanvas;

        private string _statusLineText = "Idle";
        private string? _routeCostBadgeText;
        private int _statusRowCount = 1;
        private bool _statusFirstRowWraps;
        private float _statusRow1Height = 16f;

        internal bool HasInputDividerForTest => typeof(RookNodeAttributes).GetField("_hasInputDivider", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)?.GetValue(this) is true;

        public MediaComponentAttributes(IGH_Component owner) : base(owner)
        {
        }

        public float CardWidth
        {
            get => Owner is IMediaCanvasNode node ? node.ExpandedCardWidth : _fallbackWidth;
            set
            {
                float clamped = Math.Clamp(value, MinCardWidth, MaxCardWidth);
                if (Owner is IMediaCanvasNode node)
                    node.ExpandedCardWidth = clamped;
                else
                    _fallbackWidth = clamped;
            }
        }

        public float CardHeight
        {
            get => Owner is IMediaCanvasNode node ? node.ExpandedCardHeight : _fallbackHeight;
            set
            {
                float clamped = Math.Clamp(value, MinCardHeight, MaxCardHeight);
                if (Owner is IMediaCanvasNode node)
                    node.ExpandedCardHeight = clamped;
                else
                    _fallbackHeight = clamped;
            }
        }

        protected virtual float ExtraBottomContentHeight => 0f;
        protected virtual void LayoutExtraContent(RectangleF extraRect) { }
        protected virtual void ClearExtraContentLayout() { }
        protected virtual void RenderExtraContent(Graphics g, IMediaCanvasNode node, MediaNodeRuntimeState state) { }
        protected virtual GH_ObjectResponse HandleExtraMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e, IMediaCanvasNode node) => GH_ObjectResponse.Ignore;
        protected virtual GH_ObjectResponse HandleExtraMouseMove(GH_Canvas sender, GH_CanvasMouseEvent e, IMediaCanvasNode node) => GH_ObjectResponse.Ignore;
        protected virtual GH_ObjectResponse HandleExtraMouseUp(GH_Canvas sender, GH_CanvasMouseEvent e, IMediaCanvasNode node) => GH_ObjectResponse.Ignore;

        protected override bool HasHeaderCollapseButton => Owner is IMediaCanvasNode;
        protected override float GetDesiredCardWidth() => CardWidth;

        protected override float ComputeMinimumContentWidth()
        {
            var node = Owner as IMediaCanvasNode;
            if (node == null)
                return MinCardWidth;

            bool hasRun = node.SupportsRunAndFreeze;
            bool hasPager = node.RuntimeState.OutputTokens.Count > 1;
            float footerMinW;
            if (hasRun && hasPager)
                footerMinW = 228f + BodyPaddingX * 2f;
            else if (hasRun)
                footerMinW = 140f + BodyPaddingX * 2f;
            else if (hasPager)
                footerMinW = 112f + BodyPaddingX * 2f;
            else
                footerMinW = MinCardWidth;

            var (_, routeCost) = BuildStatusAndBadgeStrings(node, node.RuntimeState);
            if (!string.IsNullOrWhiteSpace(routeCost))
            {
                using var statusFont = new Font("Segoe UI", 7.1f, FontStyle.Regular);
                float badgeW = MeasureTextWidth(routeCost, statusFont, SingleLineEllipsisFormat) + 27f + BodyPaddingX * 2f;
                footerMinW = Math.Max(footerMinW, badgeW);
            }

            return Math.Max(MinCardWidth, footerMinW);
        }

        protected override float ComputeBelowPinsHeight(float cardWidth)
        {
            var node = Owner as IMediaCanvasNode;
            if (node == null)
                return 0f;

            float innerW = Math.Max(120f, cardWidth - BodyPaddingX * 2f);
            var statusInfo = ComputeStatusStripLayout(innerW, node, node.RuntimeState);
            _statusLineText = statusInfo.StatusLine;
            _routeCostBadgeText = statusInfo.RouteCostLine;
            _statusRowCount = statusInfo.RowCount;
            _statusFirstRowWraps = statusInfo.FirstRowWraps;
            _statusRow1Height = statusInfo.Row1Height;

            if (node.IsPreviewCollapsed)
                return statusInfo.Height + 4f + FooterBarHeight;

            float extraH = Math.Max(0f, ExtraBottomContentHeight);
            float expandedThumbH = Math.Max(48f, CardHeight - FooterBarHeight - StatusRowHeight - 10f);
            return statusInfo.Height + 4f + expandedThumbH + (extraH > 0f ? extraH + 3f : 0f) + 4f + FooterBarHeight;
        }

        protected override void LayoutBelowPins(RectangleF belowRect, RectangleF headerRect)
        {
            _cardRect = belowRect;
            _collapseBtnRect = new RectangleF(
                headerRect.Right - CollapseBtnSize - 6f,
                headerRect.Y + (headerRect.Height - CollapseBtnSize) * 0.5f,
                CollapseBtnSize,
                CollapseBtnSize);

            var node = Owner as IMediaCanvasNode;
            if (node == null)
                return;

            var statusInfo = ComputeStatusStripLayout(belowRect.Width, node, node.RuntimeState);
            _statusLineText = statusInfo.StatusLine;
            _routeCostBadgeText = statusInfo.RouteCostLine;
            _statusRowCount = statusInfo.RowCount;
            _statusFirstRowWraps = statusInfo.FirstRowWraps;
            _statusRow1Height = statusInfo.Row1Height;

            _statusStripRect = new RectangleF(belowRect.X, belowRect.Y, belowRect.Width, statusInfo.Height);

            float btnY = belowRect.Bottom - FooterBarHeight + 2f;
            float btnH = FooterBarHeight - 4f;
            float cursorX = belowRect.X;

            if (node.SupportsRunAndFreeze)
            {
                _runBtnRect = new RectangleF(cursorX, btnY, 54f, btnH);
                cursorX += 58f;
                _freezeBtnRect = new RectangleF(cursorX, btnY, 52f, btnH);
                cursorX += 56f;
            }
            else
            {
                _runBtnRect = RectangleF.Empty;
                _freezeBtnRect = RectangleF.Empty;
            }

            int pagerTotal = Math.Max(1, node.RuntimeState.OutputTokens.Count);
            float pagerLabelW;
            using (var pageFont = new Font("Segoe UI", 6.8f, FontStyle.Regular))
                pagerLabelW = Math.Max(30f, MeasureTextWidth($"{pagerTotal}/{pagerTotal}", pageFont, SingleLineEllipsisFormat) + 6f);

            if (node.IsPreviewCollapsed)
            {
                _thumbRect = RectangleF.Empty;
                _resizeGripRect = RectangleF.Empty;
                ClearExtraContentLayout();

                float pagerRight = belowRect.Right;
                _nextPageRect = new RectangleF(pagerRight - 18f, btnY, 18f, btnH);
                _prevPageRect = new RectangleF(_nextPageRect.Left - (18f + pagerLabelW), btnY, 18f, btnH);
                return;
            }

            _resizeGripRect = new RectangleF(belowRect.Right - 14f, belowRect.Bottom - 14f, 14f, 14f);
            float expandedPagerRight = _resizeGripRect.Left - 4f;
            _nextPageRect = new RectangleF(expandedPagerRight - 18f, btnY, 18f, btnH);
            _prevPageRect = new RectangleF(_nextPageRect.Left - (18f + pagerLabelW), btnY, 18f, btnH);

            float extraH = Math.Max(0f, ExtraBottomContentHeight);
            float thumbTop = _statusStripRect.Bottom + 4f;
            float reservedBottom = FooterBarHeight + 4f + (extraH > 0f ? extraH + 3f : 0f);
            float thumbH = Math.Max(48f, belowRect.Bottom - thumbTop - reservedBottom);
            _thumbRect = new RectangleF(belowRect.X, thumbTop, belowRect.Width, thumbH);

            if (extraH > 0f)
            {
                var extraRect = new RectangleF(belowRect.X, _thumbRect.Bottom + 3f, belowRect.Width, extraH);
                LayoutExtraContent(extraRect);
            }
            else
            {
                ClearExtraContentLayout();
            }
        }

        protected override void RenderHeaderExtras(Graphics g, RectangleF headerRect, float zoom)
        {
            if (zoom < SimplifiedCardZoomThreshold || Owner is not IMediaCanvasNode node || _collapseBtnRect.IsEmpty)
                return;

            using var bgBrush = new SolidBrush(Color.FromArgb(140, 48, 56, 72));
            using var path = RoundedRect(_collapseBtnRect, 3.5f);
            g.FillPath(bgBrush, path);

            using var pen = new Pen(Color.FromArgb(220, 203, 213, 225), 1.5f);
            float cx = _collapseBtnRect.X + _collapseBtnRect.Width * 0.5f;
            float cy = _collapseBtnRect.Y + _collapseBtnRect.Height * 0.5f;
            if (node.IsPreviewCollapsed)
            {
                // Right chevron >
                g.DrawLines(pen, new[]
                {
                    new PointF(cx - 2.5f, cy - 4f),
                    new PointF(cx + 2.5f, cy),
                    new PointF(cx - 2.5f, cy + 4f),
                });
            }
            else
            {
                // Down chevron v
                g.DrawLines(pen, new[]
                {
                    new PointF(cx - 4f, cy - 2f),
                    new PointF(cx, cy + 2.5f),
                    new PointF(cx + 4f, cy - 2f),
                });
            }
        }

        protected override void RenderBelowPins(Graphics g, float zoom)
        {
            if (Owner is not IMediaCanvasNode node)
                return;

            var state = node.RuntimeState;
            var gs = g.Save();
            try
            {
                if (zoom < SimplifiedCardZoomThreshold)
                {
                    if (!node.IsPreviewCollapsed && !_thumbRect.IsEmpty)
                        RenderThumbnail(g, node, state, drawOverlayText: false);
                    return;
                }

                RenderStatusStrip(g, state);

                if (!node.IsPreviewCollapsed && !_thumbRect.IsEmpty)
                {
                    RenderThumbnail(g, node, state, drawOverlayText: true);
                    RenderExtraContent(g, node, state);
                }

                RenderFooter(g, node, state);

                if (!node.IsPreviewCollapsed && !_resizeGripRect.IsEmpty)
                    RenderResizeGrip(g);
            }
            finally
            {
                g.Restore(gs);
            }
        }

        private static (string StatusLine, string? RouteCostLine) BuildStatusAndBadgeStrings(
            IMediaCanvasNode node,
            MediaNodeRuntimeState state)
        {
            var readiness = RookTokenReadinessClassifier.Classify(state.SelectedToken);
            bool selectedIsVerifying = readiness == RookTokenReadiness.VerifyingLocal
                || (state.SelectedToken == null && node.IsVerifyingLocalClip);
            string statusLine = selectedIsVerifying
                ? "Verifying..."
                : (string.IsNullOrWhiteSpace(state.StatusText) ? state.Phase.ToString() : state.StatusText);

            var badgeParts = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(state.SelectedToken?.Provider))
                badgeParts.Add(state.SelectedToken!.Provider!);
            if (!string.IsNullOrWhiteSpace(state.ModelBadge))
                badgeParts.Add(state.ModelBadge!);
            if (state.EstimatedCostUsd is > 0m)
                badgeParts.Add($"~${state.EstimatedCostUsd.Value:0.000}");

            string? routeCostLine = badgeParts.Count > 0 ? string.Join(" · ", badgeParts) : null;
            return (statusLine, routeCostLine);
        }

        private static (string StatusLine, string? RouteCostLine, int RowCount, bool FirstRowWraps, float Row1Height, float Height) ComputeStatusStripLayout(
            float availableWidth,
            IMediaCanvasNode node,
            MediaNodeRuntimeState state)
        {
            var (statusLine, routeCostLine) = BuildStatusAndBadgeStrings(node, state);
            using var font = new Font("Segoe UI", 7.1f, FontStyle.Regular);

            // Actual text draw rect starts at +19f and leaves 6f right margin (25f total inset).
            float textBudget = Math.Max(40f, availableWidth - 25f);
            float statusW = MeasureTextWidth(statusLine, font, SingleLineEllipsisFormat);
            float routeW = string.IsNullOrEmpty(routeCostLine) ? 0f : MeasureTextWidth(routeCostLine, font, SingleLineEllipsisFormat);

            if (string.IsNullOrEmpty(routeCostLine))
            {
                if (statusW <= textBudget)
                    return (statusLine, null, 1, false, 16f, StatusRowHeight);

                float wrappedH = Math.Max(StatusTwoRowHeight - 4f, MeasureWrappedTextHeight(statusLine, font, textBudget, WrappedEllipsisFormat));
                float totalH = (float)Math.Ceiling(wrappedH + 4f);
                return (statusLine, null, 2, true, wrappedH, totalH);
            }

            float combinedW = MeasureTextWidth($"{statusLine} · {routeCostLine}", font, SingleLineEllipsisFormat);
            if (combinedW <= textBudget && statusW <= textBudget && routeW <= textBudget)
                return (statusLine, routeCostLine, 1, false, 16f, StatusRowHeight);

            bool row1Wraps = statusW > textBudget;
            float row1H = row1Wraps
                ? Math.Max(28f, (float)Math.Ceiling(MeasureWrappedTextHeight(statusLine, font, textBudget, WrappedEllipsisFormat) + 2f))
                : 16f;
            float row2H = 16f;
            return (statusLine, routeCostLine, 2, row1Wraps, row1H, row1H + row2H + 4f);
        }

        private void RenderStatusStrip(Graphics g, MediaNodeRuntimeState state)
        {
            if (_statusStripRect.IsEmpty)
                return;

            using (var stripBg = new SolidBrush(Color.FromArgb(215, 20, 23, 30)))
            using (var stripPath = RoundedRect(_statusStripRect, 4f))
                g.FillPath(stripBg, stripPath);

            var pillColor = GetPhaseColor(state.Phase);
            var pillRect = new RectangleF(_statusStripRect.X + 6f, _statusStripRect.Y + 6f, 8f, 8f);
            using (var pillBrush = new SolidBrush(pillColor))
                g.FillEllipse(pillBrush, pillRect);

            using var statusFont = new Font("Segoe UI", 7.1f, FontStyle.Regular);
            using var statusBrush = new SolidBrush(Color.FromArgb(238, 226, 232, 240));
            using var routeBrush = new SolidBrush(Color.FromArgb(230, 148, 163, 184));

            float textLeft = _statusStripRect.X + 19f;
            float textWidth = Math.Max(20f, _statusStripRect.Right - textLeft - 6f);

            if (_statusRowCount == 1 && !_statusFirstRowWraps)
            {
                string line = string.IsNullOrEmpty(_routeCostBadgeText)
                    ? _statusLineText
                    : $"{_statusLineText} · {_routeCostBadgeText}";
                var singleRect = new RectangleF(textLeft, _statusStripRect.Y + 1f, textWidth, _statusStripRect.Height - 2f);
                g.DrawString(line, statusFont, statusBrush, singleRect, SingleLineEllipsisFormat);
                return;
            }

            if (string.IsNullOrEmpty(_routeCostBadgeText))
            {
                var wrapRect = new RectangleF(textLeft, _statusStripRect.Y + 2f, textWidth, _statusStripRect.Height - 4f);
                g.DrawString(_statusLineText, statusFont, statusBrush, wrapRect, WrappedEllipsisFormat);
                return;
            }

            var row1Rect = new RectangleF(textLeft, _statusStripRect.Y + 2f, textWidth, _statusRow1Height);
            g.DrawString(_statusLineText, statusFont, statusBrush, row1Rect, _statusFirstRowWraps ? WrappedEllipsisFormat : SingleLineEllipsisFormat);

            var row2Rect = new RectangleF(textLeft, row1Rect.Bottom, textWidth, Math.Max(12f, _statusStripRect.Bottom - row1Rect.Bottom - 2f));
            g.DrawString(_routeCostBadgeText, statusFont, routeBrush, row2Rect, SingleLineEllipsisFormat);
        }

        private void RenderThumbnail(Graphics g, IMediaCanvasNode node, MediaNodeRuntimeState state, bool drawOverlayText)
        {
            using (var thumbBg = new SolidBrush(Color.FromArgb(255, 13, 15, 20)))
            using (var thumbBorder = new Pen(Color.FromArgb(140, 56, 64, 80), 1f))
            {
                g.FillRectangle(thumbBg, _thumbRect);
                g.DrawRectangle(thumbBorder, _thumbRect.X, _thumbRect.Y, _thumbRect.Width, _thumbRect.Height);
            }

            var readiness = RookTokenReadinessClassifier.Classify(state.SelectedToken);
            var bmp = state.GetThumbnailForUiThread();
            if (bmp != null)
            {
                var fit = FitAspect(_thumbRect, bmp.Width, bmp.Height);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(bmp, fit);

                if (drawOverlayText && readiness == RookTokenReadiness.Pending)
                {
                    string pillText = node.SupportsRunAndFreeze ? "Preview · Click Run" : "Preview · Run upstream";
                    DrawThumbnailOverlayPill(g, _thumbRect, pillText);
                }
                return;
            }

            if (!drawOverlayText)
                return;

            string placeholder;
            if (readiness == RookTokenReadiness.VerifyingLocal || (state.SelectedToken == null && node.IsVerifyingLocalClip))
                placeholder = state.SelectedToken == null ? "Verifying clip..." : "Verifying local video...";
            else if (state.Phase is MediaNodePhase.Running or MediaNodePhase.Queued)
                placeholder = "Working...";
            else if (state.Phase == MediaNodePhase.Error)
                placeholder = node.SupportsRunAndFreeze ? "Error — check Status output" : "Upstream error";
            else if (readiness == RookTokenReadiness.VerifiedLocal)
                placeholder = "Verified local video\nNo poster available";
            else if (readiness == RookTokenReadiness.Pending && state.SelectedToken != null)
                placeholder = node.UnmaterializedPlaceholderText;
            else
                placeholder = "No media yet";

            using var font = new Font("Segoe UI", 7.4f, FontStyle.Italic);
            using var brush = new SolidBrush(Color.FromArgb(180, 150, 162, 184));
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(placeholder, font, brush, _thumbRect, sf);
        }

        private static void DrawThumbnailOverlayPill(Graphics g, RectangleF thumbRect, string pillText)
        {
            using var pillFont = new Font("Segoe UI", 6.8f, FontStyle.Bold);
            float w = Math.Min(thumbRect.Width - 12f, MeasureTextWidth(pillText, pillFont) + 16f);
            float h = 18f;
            var pillRect = new RectangleF(
                thumbRect.X + (thumbRect.Width - w) * 0.5f,
                thumbRect.Bottom - h - 6f,
                Math.Max(24f, w),
                h);

            using var pillPath = RoundedRect(pillRect, 9f);
            using var pillBg = new SolidBrush(Color.FromArgb(200, 15, 23, 42));
            using var pillBorder = new Pen(Color.FromArgb(180, 251, 191, 36), 1f);
            using var txtBrush = new SolidBrush(Color.FromArgb(250, 253, 224, 71));
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, FormatFlags = StringFormatFlags.NoWrap };
            g.FillPath(pillBg, pillPath);
            g.DrawPath(pillBorder, pillPath);
            g.DrawString(pillText, pillFont, txtBrush, pillRect, sf);
        }

        private void RenderFooter(Graphics g, IMediaCanvasNode node, MediaNodeRuntimeState state)
        {
            using var font = new Font("Segoe UI", 7.0f, FontStyle.Bold);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

            if (node.SupportsRunAndFreeze)
            {
                bool canCancel = node.HasActiveExecution;
                bool busyNonCancellable = !canCancel && state.Phase is MediaNodePhase.Running or MediaNodePhase.Queued;
                bool runDisabled = !canCancel && (Owner.Locked || busyNonCancellable);
                var runBg = canCancel
                    ? Color.FromArgb(225, 184, 58, 58)
                    : (runDisabled ? Color.FromArgb(150, 56, 64, 80) : Color.FromArgb(235, 56, 130, 246));
                var runFg = runDisabled ? Color.FromArgb(160, 200, 210, 225) : Color.White;
                DrawButton(g, _runBtnRect, canCancel ? "Cancel" : "Run", runBg, runFg, font, sf);

                bool freezeDisabled = Owner.Locked;
                var freezeBg = state.IsFrozen
                    ? Color.FromArgb(230, 20, 160, 185)
                    : Color.FromArgb(215, 52, 58, 72);
                var freezeFg = freezeDisabled ? Color.FromArgb(160, 200, 210, 225) : Color.White;
                DrawButton(g, _freezeBtnRect, state.IsFrozen ? "Frozen" : "Freeze", freezeBg, freezeFg, font, sf);
            }

            int total = state.OutputTokens.Count;
            if (total > 1)
            {
                var btnColor = Color.FromArgb(215, 52, 58, 72);
                DrawButton(g, _prevPageRect, "<", btnColor, Color.White, font, sf);
                DrawButton(g, _nextPageRect, ">", btnColor, Color.White, font, sf);

                var labelRect = new RectangleF(_prevPageRect.Right, _prevPageRect.Y, _nextPageRect.Left - _prevPageRect.Right, _prevPageRect.Height);
                using var pageFont = new Font("Segoe UI", 6.8f, FontStyle.Regular);
                using var txtBrush = new SolidBrush(Color.FromArgb(225, 210, 220, 235));
                int idx = Math.Clamp(state.CurrentPageIndex, 0, total - 1) + 1;
                g.DrawString($"{idx}/{total}", pageFont, txtBrush, labelRect, sf);
            }
        }

        private void RenderResizeGrip(Graphics g)
        {
            using var pen = new Pen(Color.FromArgb(190, 130, 145, 170), 1.2f);
            g.DrawLine(pen, _resizeGripRect.Right - 4f, _resizeGripRect.Bottom - 2f, _resizeGripRect.Right - 2f, _resizeGripRect.Bottom - 4f);
            g.DrawLine(pen, _resizeGripRect.Right - 8f, _resizeGripRect.Bottom - 2f, _resizeGripRect.Right - 2f, _resizeGripRect.Bottom - 8f);
        }

        protected static void DrawButton(Graphics g, RectangleF rect, string label, Color bg, Color fg, Font font, StringFormat sf)
        {
            if (rect.IsEmpty) return;
            using var path = RoundedRect(rect, 3.5f);
            using var bgBrush = new SolidBrush(bg);
            using var fgBrush = new SolidBrush(fg);
            g.FillPath(bgBrush, path);
            g.DrawString(label, font, fgBrush, rect, sf);
        }

        private static Color GetPhaseColor(MediaNodePhase phase) => phase switch
        {
            MediaNodePhase.Cached => Color.FromArgb(52, 211, 153),
            MediaNodePhase.Stale => Color.FromArgb(251, 191, 36),
            MediaNodePhase.Estimating or MediaNodePhase.Queued or MediaNodePhase.Running => Color.FromArgb(96, 165, 250),
            MediaNodePhase.Frozen => Color.FromArgb(34, 211, 238),
            MediaNodePhase.Error => Color.FromArgb(248, 113, 113),
            _ => Color.FromArgb(148, 163, 184),
        };

        private static RectangleF FitAspect(RectangleF bounds, int width, int height)
        {
            if (width <= 0 || height <= 0) return bounds;
            float scale = Math.Min(bounds.Width / width, bounds.Height / height);
            float w = width * scale;
            float h = height * scale;
            return new RectangleF(
                bounds.X + (bounds.Width - w) * 0.5f,
                bounds.Y + (bounds.Height - h) * 0.5f,
                w,
                h);
        }

        protected void RecordCapturingCanvas(GH_Canvas? canvas)
        {
            _capturingCanvas = canvas != null ? new WeakReference<GH_Canvas>(canvas) : null;
        }

        protected void ClearCapturingCanvas()
        {
            _capturingCanvas = null;
        }

        public virtual void CancelActiveInteraction(GH_Canvas? canvas)
        {
            GH_Canvas? targetCanvas = canvas;
            if (targetCanvas == null && _capturingCanvas != null && _capturingCanvas.TryGetTarget(out var weakCanvas))
                targetCanvas = weakCanvas;

            if (_resizing)
            {
                _resizing = false;
                if (Owner is IMediaCanvasNode node)
                {
                    node.ExpandedCardWidth = _resizeStartSize.Width;
                    node.ExpandedCardHeight = _resizeStartSize.Height;
                }
                ExpireLayout();
                targetCanvas?.Refresh();
            }

            if (targetCanvas != null && ReferenceEquals(targetCanvas.ActiveObject, Owner))
                targetCanvas.ActiveObject = null;

            _capturingCanvas = null;
        }

        public override GH_ObjectResponse RespondToMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (e.Button == MouseButtons.Left && Owner is IMediaCanvasNode node)
            {
                float zoom = sender?.Viewport?.Zoom ?? LastRenderedZoom;
                if (!CanInteractWithCardControls(zoom))
                    return base.RespondToMouseDown(sender, e);

                if (!_collapseBtnRect.IsEmpty && _collapseBtnRect.Contains(e.CanvasLocation))
                {
                    CancelActiveInteraction(sender);
                    node.CommitLayoutChange(
                        "Toggle Rook Preview",
                        node.ExpandedCardWidth,
                        node.ExpandedCardHeight,
                        node.IsPreviewCollapsed,
                        node.ExpandedCardWidth,
                        node.ExpandedCardHeight,
                        !node.IsPreviewCollapsed);
                    sender?.Refresh();
                    return GH_ObjectResponse.Handled;
                }

                if (!node.IsPreviewCollapsed && !_resizeGripRect.IsEmpty && _resizeGripRect.Contains(e.CanvasLocation))
                {
                    _resizing = true;
                    _resizeStartCanvasPt = e.CanvasLocation;
                    _resizeStartSize = new SizeF(node.ExpandedCardWidth, node.ExpandedCardHeight);
                    RecordCapturingCanvas(sender);
                    return GH_ObjectResponse.Capture;
                }

                if (!_runBtnRect.IsEmpty && _runBtnRect.Contains(e.CanvasLocation))
                {
                    bool canCancel = node.HasActiveExecution;
                    bool busyNonCancellable = !canCancel && node.RuntimeState.Phase is MediaNodePhase.Running or MediaNodePhase.Queued;
                    if (!canCancel && (Owner.Locked || busyNonCancellable))
                        return GH_ObjectResponse.Handled;

                    node.OnRunOrCancelClicked();
                    sender?.Refresh();
                    return GH_ObjectResponse.Handled;
                }

                if (!_freezeBtnRect.IsEmpty && _freezeBtnRect.Contains(e.CanvasLocation))
                {
                    if (Owner.Locked)
                        return GH_ObjectResponse.Handled;

                    node.OnFreezeToggled();
                    sender?.Refresh();
                    return GH_ObjectResponse.Handled;
                }

                if (node.RuntimeState.OutputTokens.Count > 1)
                {
                    if (_prevPageRect.Contains(e.CanvasLocation))
                    {
                        node.RuntimeState.StepPage(-1);
                        node.OnPageChanged(node.RuntimeState.CurrentPageIndex);
                        sender?.Refresh();
                        return GH_ObjectResponse.Handled;
                    }
                    if (_nextPageRect.Contains(e.CanvasLocation))
                    {
                        node.RuntimeState.StepPage(1);
                        node.OnPageChanged(node.RuntimeState.CurrentPageIndex);
                        sender?.Refresh();
                        return GH_ObjectResponse.Handled;
                    }
                }

                if (!node.IsPreviewCollapsed)
                {
                    var extra = HandleExtraMouseDown(sender!, e, node);
                    if (extra != GH_ObjectResponse.Ignore)
                        return extra;
                }
            }

            return base.RespondToMouseDown(sender, e);
        }

        public override GH_ObjectResponse RespondToMouseMove(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            float zoom = sender?.Viewport?.Zoom ?? LastRenderedZoom;
            if (_resizing)
            {
                if (!CanInteractWithCardControls(zoom) || (Owner is IMediaCanvasNode n && n.IsPreviewCollapsed))
                {
                    CancelActiveInteraction(sender);
                    return GH_ObjectResponse.Release;
                }

                float dx = e.CanvasLocation.X - _resizeStartCanvasPt.X;
                float dy = e.CanvasLocation.Y - _resizeStartCanvasPt.Y;
                CardWidth = _resizeStartSize.Width + dx;
                CardHeight = _resizeStartSize.Height + dy;
                ExpireLayout();
                sender?.Refresh();
                return GH_ObjectResponse.Handled;
            }
            if (Owner is IMediaCanvasNode node)
            {
                var extra = HandleExtraMouseMove(sender!, e, node);
                if (extra != GH_ObjectResponse.Ignore)
                    return extra;
            }
            return base.RespondToMouseMove(sender, e);
        }

        public override GH_ObjectResponse RespondToMouseUp(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            float zoom = sender?.Viewport?.Zoom ?? LastRenderedZoom;
            if (_resizing)
            {
                if (!CanInteractWithCardControls(zoom))
                {
                    CancelActiveInteraction(sender);
                    return GH_ObjectResponse.Release;
                }

                _resizing = false;
                _capturingCanvas = null;
                if (Owner is IMediaCanvasNode n)
                {
                    if (n.IsPreviewCollapsed)
                    {
                        n.ExpandedCardWidth = _resizeStartSize.Width;
                        n.ExpandedCardHeight = _resizeStartSize.Height;
                        ExpireLayout();
                        sender?.Refresh();
                        return GH_ObjectResponse.Release;
                    }

                    float newW = n.ExpandedCardWidth;
                    float newH = n.ExpandedCardHeight;
                    if (Math.Abs(newW - _resizeStartSize.Width) > 0.5f || Math.Abs(newH - _resizeStartSize.Height) > 0.5f)
                    {
                        n.CommitLayoutChange(
                            "Resize Rook Media Card",
                            _resizeStartSize.Width,
                            _resizeStartSize.Height,
                            n.IsPreviewCollapsed,
                            newW,
                            newH,
                            n.IsPreviewCollapsed);
                    }
                }
                return GH_ObjectResponse.Release;
            }
            if (Owner is IMediaCanvasNode node)
            {
                var extra = HandleExtraMouseUp(sender!, e, node);
                if (extra != GH_ObjectResponse.Ignore)
                    return extra;
            }
            return base.RespondToMouseUp(sender, e);
        }

        internal bool IsResizingForTest => _resizing;
        internal RectangleF CollapseBtnRect => _collapseBtnRect;
        internal RectangleF StatusStripRect => _statusStripRect;
        internal RectangleF ThumbRect => _thumbRect;
        internal RectangleF RunBtnRect => _runBtnRect;
        internal RectangleF FreezeBtnRect => _freezeBtnRect;
        internal RectangleF PrevPageRect => _prevPageRect;
        internal RectangleF NextPageRect => _nextPageRect;
        internal RectangleF ResizeGripRect => _resizeGripRect;
        internal int StatusStripRowCount => _statusRowCount;
        internal bool StatusStripFirstRowWraps => _statusFirstRowWraps;
        internal string StatusStripPrimaryText => _statusLineText;
        internal string? StatusStripRouteCostText => _routeCostBadgeText;

        public override GH_ObjectResponse RespondToMouseDoubleClick(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (Owner is IMediaCanvasNode node
                && !node.IsPreviewCollapsed
                && !_thumbRect.IsEmpty
                && _thumbRect.Contains(e.CanvasLocation))
            {
                node.OnStudioHandOffRequested();
                return GH_ObjectResponse.Handled;
            }
            return base.RespondToMouseDoubleClick(sender, e);
        }
    }
}
