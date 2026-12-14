using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;
using Rhino;
using Rook.GhMedia.Execution;

namespace Rook.GhMedia.UI
{
    public interface IMediaCanvasNode
    {
        MediaNodeRuntimeState RuntimeState { get; }
        bool SupportsRunAndFreeze { get; }
        void OnRunOrCancelClicked();
        void OnFreezeToggled();
        void OnStudioHandOffRequested();
        void OnPageChanged(int clampedPage) { }
    }

    /// <summary>
    /// Custom GH_ComponentAttributes rendering an xFigura-style visual card
    /// directly beneath the standard Grasshopper parameter capsule:
    /// inline thumbnail, status/cost badge, Run/Cancel & Freeze buttons,
    /// Data Tree pager, drag-resize grip, optional custom bottom strip, and Studio hand-off.
    /// </summary>
    public class MediaComponentAttributes : GH_ComponentAttributes
    {
        protected const float MinCardWidth = 190f;
        protected const float MinCardHeight = 148f;
        protected const float MaxCardWidth = 720f;
        protected const float MaxCardHeight = 720f;
        protected const float CardPadding = 6f;
        protected const float HeaderBarHeight = 22f;
        protected const float FooterBarHeight = 24f;

        private float _cardWidth = 220f;
        private float _cardHeight = 185f;

        protected RectangleF _cardRect;
        protected RectangleF _thumbRect;
        protected RectangleF _runBtnRect;
        protected RectangleF _freezeBtnRect;
        protected RectangleF _prevPageRect;
        protected RectangleF _nextPageRect;
        protected RectangleF _resizeGripRect;

        private bool _resizing;
        private PointF _resizeStartCanvasPt;
        private SizeF _resizeStartSize;

        public MediaComponentAttributes(IGH_Component owner) : base(owner)
        {
        }

        public float CardWidth
        {
            get => _cardWidth;
            set => _cardWidth = Math.Clamp(value, MinCardWidth, MaxCardWidth);
        }

        public float CardHeight
        {
            get => _cardHeight;
            set => _cardHeight = Math.Clamp(value, MinCardHeight, MaxCardHeight);
        }

        protected virtual float ExtraBottomContentHeight => 0f;
        protected virtual void LayoutExtraContent(RectangleF extraRect) { }
        protected virtual void RenderExtraContent(Graphics g, IMediaCanvasNode node, MediaNodeRuntimeState state) { }
        protected virtual GH_ObjectResponse HandleExtraMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e, IMediaCanvasNode node) => GH_ObjectResponse.Ignore;
        protected virtual GH_ObjectResponse HandleExtraMouseMove(GH_Canvas sender, GH_CanvasMouseEvent e, IMediaCanvasNode node) => GH_ObjectResponse.Ignore;
        protected virtual GH_ObjectResponse HandleExtraMouseUp(GH_Canvas sender, GH_CanvasMouseEvent e, IMediaCanvasNode node) => GH_ObjectResponse.Ignore;

        protected override void Layout()
        {
            base.Layout();

            float baseWidth = Bounds.Width;
            float targetWidth = Math.Max(baseWidth, _cardWidth + CardPadding * 2f);
            float deltaX = targetWidth - baseWidth;

            if (deltaX > 0.5f)
            {
                Bounds = new RectangleF(Bounds.X, Bounds.Y, targetWidth, Bounds.Height);
                m_innerBounds = new RectangleF(m_innerBounds.X + deltaX * 0.5f, m_innerBounds.Y, m_innerBounds.Width, m_innerBounds.Height);
                foreach (var output in Owner.Params.Output)
                {
                    if (output.Attributes == null) continue;
                    var p = output.Attributes.Pivot;
                    output.Attributes.Pivot = new PointF(p.X + deltaX, p.Y);
                    var b = output.Attributes.Bounds;
                    output.Attributes.Bounds = new RectangleF(b.X + deltaX, b.Y, b.Width, b.Height);
                }
            }

            float extraH = Math.Max(0f, ExtraBottomContentHeight);
            float totalCardH = _cardHeight + extraH;
            float cardTop = Bounds.Bottom + 4f;
            float actualCardW = Bounds.Width - CardPadding * 2f;
            _cardRect = new RectangleF(Bounds.X + CardPadding, cardTop, actualCardW, totalCardH);

            Bounds = new RectangleF(Bounds.X, Bounds.Y, Bounds.Width, Bounds.Height + totalCardH + CardPadding + 4f);

            float thumbHeight = Math.Max(32f, _cardRect.Height - HeaderBarHeight - FooterBarHeight - extraH - 8f);
            _thumbRect = new RectangleF(
                _cardRect.X + 4f,
                _cardRect.Y + HeaderBarHeight + 2f,
                _cardRect.Width - 8f,
                thumbHeight);

            if (extraH > 0f)
            {
                var extraRect = new RectangleF(_cardRect.X + 4f, _thumbRect.Bottom + 3f, _cardRect.Width - 8f, extraH - 3f);
                LayoutExtraContent(extraRect);
            }

            float btnY = _cardRect.Bottom - FooterBarHeight + 2f;
            float btnH = FooterBarHeight - 5f;
            float cursorX = _cardRect.X + 4f;

            var node = Owner as IMediaCanvasNode;
            if (node?.SupportsRunAndFreeze == true)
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

            _resizeGripRect = new RectangleF(_cardRect.Right - 14f, _cardRect.Bottom - 14f, 14f, 14f);

            float pagerRight = _resizeGripRect.Left - 4f;
            _nextPageRect = new RectangleF(pagerRight - 18f, btnY, 18f, btnH);
            _prevPageRect = new RectangleF(_nextPageRect.Left - 44f, btnY, 18f, btnH);
        }

        protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
        {
            base.Render(canvas, graphics, channel);

            if (channel != GH_CanvasChannel.Objects)
                return;

            var node = Owner as IMediaCanvasNode;
            if (node == null)
                return;

            var state = node.RuntimeState;
            var oldClip = graphics.Clip;
            var oldInterp = graphics.InterpolationMode;
            var oldSmooth = graphics.SmoothingMode;

            try
            {
                graphics.SmoothingMode = SmoothingMode.AntiAlias;

                // Card background
                using (var bgPath = RoundedRect(_cardRect, 6f))
                using (var bgBrush = new SolidBrush(Color.FromArgb(245, 24, 27, 34)))
                using (var borderPen = new Pen(Color.FromArgb(180, 72, 82, 102), 1f))
                {
                    graphics.FillPath(bgBrush, bgPath);
                    graphics.DrawPath(borderPen, bgPath);
                }

                RenderHeader(graphics, state);
                RenderThumbnail(graphics, state);
                RenderExtraContent(graphics, node, state);
                RenderFooter(graphics, node, state);
                RenderResizeGrip(graphics);
            }
            finally
            {
                graphics.Clip = oldClip;
                graphics.InterpolationMode = oldInterp;
                graphics.SmoothingMode = oldSmooth;
            }
        }

        private void RenderHeader(Graphics g, MediaNodeRuntimeState state)
        {
            var pillColor = GetPhaseColor(state.Phase);
            var pillRect = new RectangleF(_cardRect.X + 5f, _cardRect.Y + 4f, 8f, 8f);
            using (var pillBrush = new SolidBrush(pillColor))
            {
                g.FillEllipse(pillBrush, pillRect);
            }

            string badge = state.StatusText ?? state.Phase.ToString();
            if (state.SelectedToken?.Provider is { Length: > 0 } provider)
                badge += $" · {provider}";
            if (!string.IsNullOrWhiteSpace(state.ModelBadge))
                badge += $" · {state.ModelBadge}";
            if (state.EstimatedCostUsd is > 0m)
                badge += $" · ~${state.EstimatedCostUsd.Value:0.000}";

            var textRect = new RectangleF(_cardRect.X + 17f, _cardRect.Y + 2f, _cardRect.Width - 22f, HeaderBarHeight - 2f);
            using var font = new Font("Segoe UI", 7.2f, FontStyle.Regular);
            using var brush = new SolidBrush(Color.FromArgb(230, 224, 230, 242));
            using var sf = new StringFormat { Trimming = StringTrimming.EllipsisCharacter, FormatFlags = StringFormatFlags.NoWrap, LineAlignment = StringAlignment.Center };
            g.DrawString(badge, font, brush, textRect, sf);
        }

        private void RenderThumbnail(Graphics g, MediaNodeRuntimeState state)
        {
            using (var thumbBg = new SolidBrush(Color.FromArgb(255, 14, 16, 21)))
            using (var thumbBorder = new Pen(Color.FromArgb(120, 56, 64, 80), 1f))
            {
                g.FillRectangle(thumbBg, _thumbRect);
                g.DrawRectangle(thumbBorder, _thumbRect.X, _thumbRect.Y, _thumbRect.Width, _thumbRect.Height);
            }

            var bmp = state.GetThumbnailForUiThread();
            if (bmp != null)
            {
                var fit = FitAspect(_thumbRect, bmp.Width, bmp.Height);
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(bmp, fit);
                return;
            }

            var token = state.SelectedToken;
            string placeholder = state.Phase switch
            {
                MediaNodePhase.Running or MediaNodePhase.Queued => "Generating...",
                MediaNodePhase.Error => "Error (hover / Status out)",
                _ when token is { IsMaterialized: false } => "Unmaterialized\nClick Run to execute",
                _ => "No media yet",
            };

            using var font = new Font("Segoe UI", 7.5f, FontStyle.Italic);
            using var brush = new SolidBrush(Color.FromArgb(170, 150, 162, 184));
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(placeholder, font, brush, _thumbRect, sf);
        }

        private void RenderFooter(Graphics g, IMediaCanvasNode node, MediaNodeRuntimeState state)
        {
            using var font = new Font("Segoe UI", 7.0f, FontStyle.Bold);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

            if (node.SupportsRunAndFreeze)
            {
                bool running = state.Phase is MediaNodePhase.Running or MediaNodePhase.Queued;
                var runBg = running ? Color.FromArgb(220, 184, 58, 58) : Color.FromArgb(230, 56, 130, 246);
                DrawButton(g, _runBtnRect, running ? "Cancel" : "Run", runBg, Color.White, font, sf);

                var freezeBg = state.IsFrozen ? Color.FromArgb(230, 20, 160, 185) : Color.FromArgb(210, 52, 58, 72);
                DrawButton(g, _freezeBtnRect, state.IsFrozen ? "Frozen" : "Freeze", freezeBg, Color.White, font, sf);
            }

            int total = state.OutputTokens.Count;
            if (total > 1)
            {
                var btnColor = Color.FromArgb(210, 52, 58, 72);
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
            using var pen = new Pen(Color.FromArgb(180, 130, 145, 170), 1.2f);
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

        protected static GraphicsPath RoundedRect(RectangleF rect, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2f;
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        public override GH_ObjectResponse RespondToMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (e.Button == System.Windows.Forms.MouseButtons.Left && Owner is IMediaCanvasNode node)
            {
                if (_resizeGripRect.Contains(e.CanvasLocation))
                {
                    _resizing = true;
                    _resizeStartCanvasPt = e.CanvasLocation;
                    _resizeStartSize = new SizeF(_cardWidth, _cardHeight);
                    return GH_ObjectResponse.Capture;
                }

                if (!_runBtnRect.IsEmpty && _runBtnRect.Contains(e.CanvasLocation))
                {
                    node.OnRunOrCancelClicked();
                    sender.Refresh();
                    return GH_ObjectResponse.Handled;
                }

                if (!_freezeBtnRect.IsEmpty && _freezeBtnRect.Contains(e.CanvasLocation))
                {
                    node.OnFreezeToggled();
                    sender.Refresh();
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

                var extra = HandleExtraMouseDown(sender, e, node);
                if (extra != GH_ObjectResponse.Ignore)
                    return extra;
            }

            return base.RespondToMouseDown(sender, e);
        }

        public override GH_ObjectResponse RespondToMouseMove(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (_resizing)
            {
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
                var extra = HandleExtraMouseMove(sender, e, node);
                if (extra != GH_ObjectResponse.Ignore)
                    return extra;
            }
            return base.RespondToMouseMove(sender, e);
        }

        public override GH_ObjectResponse RespondToMouseUp(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (_resizing)
            {
                _resizing = false;
                return GH_ObjectResponse.Release;
            }
            if (Owner is IMediaCanvasNode node)
            {
                var extra = HandleExtraMouseUp(sender, e, node);
                if (extra != GH_ObjectResponse.Ignore)
                    return extra;
            }
            return base.RespondToMouseUp(sender, e);
        }

        internal RectangleF PrevPageRect => _prevPageRect;
        internal RectangleF NextPageRect => _nextPageRect;

        public override GH_ObjectResponse RespondToMouseDoubleClick(GH_Canvas sender, GH_CanvasMouseEvent e)
        {
            if (_cardRect.Contains(e.CanvasLocation) && Owner is IMediaCanvasNode node)
            {
                node.OnStudioHandOffRequested();
                return GH_ObjectResponse.Handled;
            }
            return base.RespondToMouseDoubleClick(sender, e);
        }
    }
}
