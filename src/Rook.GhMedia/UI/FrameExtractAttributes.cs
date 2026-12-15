using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Rook.GhMedia.Components;
using Rook.GhMedia.Execution;

namespace Rook.GhMedia.UI
{
    /// <summary>
    /// Custom attributes for <see cref="FrameExtractComponent"/> extending the standard
    /// Rook media card with an 8-thumbnail filmstrip scrubber track, draggable playhead needle,
    /// &lt;/&gt; frame-step controls, and live timestamp readout.
    /// </summary>
    public sealed class FrameExtractAttributes : MediaComponentAttributes
    {
        private const float ScrubRowHeight = 36f;
        private const float StepBtnWidth = 18f;

        private RectangleF _stepPrevRect;
        private RectangleF _scrubTrackRect;
        private RectangleF _stepNextRect;
        private bool _isScrubbing;
        private double _dragStartPlayheadT;
        private Bitmap? _dragStartBitmapClone;
        private string? _dragStartBitmapIdentity;

        public FrameExtractAttributes(IGH_Component owner) : base(owner)
        {
        }

        internal bool IsScrubbing => _isScrubbing;
        internal RectangleF ScrubTrackRect => _scrubTrackRect;
        internal RectangleF StepPrevRect => _stepPrevRect;
        internal RectangleF StepNextRect => _stepNextRect;

        protected override float ExtraBottomContentHeight => ScrubRowHeight;

        protected override void LayoutExtraContent(RectangleF extraRect)
        {
            float btnH = Math.Min(22f, extraRect.Height - 10f);
            float trackH = Math.Min(22f, extraRect.Height - 10f);
            float rowY = extraRect.Y + 1f;

            _stepPrevRect = new RectangleF(extraRect.X, rowY, StepBtnWidth, btnH);
            _stepNextRect = new RectangleF(extraRect.Right - StepBtnWidth, rowY, StepBtnWidth, btnH);
            float trackLeft = _stepPrevRect.Right + 3f;
            float trackWidth = Math.Max(20f, _stepNextRect.Left - 3f - trackLeft);
            _scrubTrackRect = new RectangleF(trackLeft, rowY, trackWidth, trackH);
        }

        protected override void ClearExtraContentLayout()
        {
            _stepPrevRect = RectangleF.Empty;
            _scrubTrackRect = RectangleF.Empty;
            _stepNextRect = RectangleF.Empty;
        }

        public override void CancelActiveInteraction(GH_Canvas? canvas)
        {
            if (_isScrubbing)
            {
                _isScrubbing = false;
                var restoreBmp = _dragStartBitmapClone;
                var restoreIdentity = _dragStartBitmapIdentity;
                _dragStartBitmapClone = null;
                _dragStartBitmapIdentity = null;

                if (Owner is FrameExtractComponent fe)
                    fe.CancelScrubRestore(_dragStartPlayheadT, restoreBmp, restoreIdentity);
                else
                    restoreBmp?.Dispose();
            }
            else
            {
                DisposePreDragSnapshot();
            }

            base.CancelActiveInteraction(canvas);
        }

        private void DisposePreDragSnapshot()
        {
            _dragStartBitmapClone?.Dispose();
            _dragStartBitmapClone = null;
            _dragStartBitmapIdentity = null;
        }

        protected override void RenderExtraContent(Graphics g, IMediaCanvasNode node, MediaNodeRuntimeState state)
        {
            if (Owner is not FrameExtractComponent fe || _scrubTrackRect.IsEmpty)
                return;

            using var font = new Font("Segoe UI", 6.8f, FontStyle.Bold);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };

            bool disabled = fe.IsParametricControlled || Owner.Locked;
            var btnBg = disabled ? Color.FromArgb(140, 42, 46, 58) : Color.FromArgb(220, 58, 66, 84);
            var btnFg = disabled ? Color.FromArgb(150, 170, 180, 198) : Color.White;

            DrawButton(g, _stepPrevRect, "<", btnBg, btnFg, font, sf);
            DrawButton(g, _stepNextRect, ">", btnBg, btnFg, font, sf);

            // Filmstrip track background + 8 slices
            using (var trackPath = RoundedRect(_scrubTrackRect, 3.5f))
            using (var trackBg = new SolidBrush(Color.FromArgb(255, 16, 19, 27)))
            using (var trackBorder = new Pen(Color.FromArgb(160, 72, 82, 102), 1f))
            {
                g.FillPath(trackBg, trackPath);
                var thumbs = fe.GetFilmstripThumbsForUiThread();
                float cellW = _scrubTrackRect.Width / 8f;
                var gs = g.Save();
                try
                {
                    g.SetClip(trackPath, CombineMode.Intersect);
                    for (int i = 0; i < 8; i++)
                    {
                        var cell = new RectangleF(_scrubTrackRect.X + i * cellW, _scrubTrackRect.Y, cellW, _scrubTrackRect.Height);
                        if (i < thumbs.Count && thumbs[i] != null)
                        {
                            g.DrawImage(thumbs[i]!, cell);
                        }
                        else
                        {
                            using var cellBorder = new Pen(Color.FromArgb(50, 120, 130, 150), 1f);
                            g.DrawRectangle(cellBorder, cell.X, cell.Y, cell.Width, cell.Height);
                        }
                    }
                }
                finally
                {
                    g.Restore(gs);
                }
                g.DrawPath(trackBorder, trackPath);
            }

            // Playhead needle
            double norm = Math.Clamp(fe.EffectiveDisplayPlayheadNormalized, 0.0, 1.0);
            float markerX = _scrubTrackRect.X + (float)(norm * _scrubTrackRect.Width);
            var needleColor = disabled ? Color.FromArgb(200, 148, 163, 184) : Color.FromArgb(255, 244, 63, 94);
            using (var needlePen = new Pen(needleColor, 2.0f))
            {
                g.DrawLine(needlePen, markerX, _scrubTrackRect.Top - 1f, markerX, _scrubTrackRect.Bottom + 1f);
            }

            // Bottom readout (position / duration)
            var readoutRect = new RectangleF(_scrubTrackRect.X, _scrubTrackRect.Bottom + 1f, _scrubTrackRect.Width, 11f);
            using var metaFont = new Font("Segoe UI", 6.3f, FontStyle.Regular);
            using var metaBrush = new SolidBrush(Color.FromArgb(215, 200, 212, 232));
            g.DrawString(fe.BuildScrubReadoutText(), metaFont, metaBrush, readoutRect, sf);
        }

        protected override GH_ObjectResponse HandleExtraMouseDown(GH_Canvas sender, GH_CanvasMouseEvent e, IMediaCanvasNode node)
        {
            if (e.Button != MouseButtons.Left || Owner is not FrameExtractComponent fe)
                return GH_ObjectResponse.Ignore;

            float zoom = sender?.Viewport?.Zoom ?? LastRenderedZoom;
            if (node.IsPreviewCollapsed || !CanInteractWithCardControls(zoom))
                return GH_ObjectResponse.Ignore;

            if (fe.IsParametricControlled || Owner.Locked)
                return GH_ObjectResponse.Ignore;

            if (!_scrubTrackRect.IsEmpty && _scrubTrackRect.Contains(e.CanvasLocation))
            {
                _isScrubbing = true;
                _dragStartPlayheadT = fe.InteractivePlayheadT;
                DisposePreDragSnapshot();
                (_dragStartBitmapClone, _dragStartBitmapIdentity) = fe.CaptureCurrentThumbnailSnapshotForScrub();
                RecordCapturingCanvas(sender);
                double t = ComputeNormalizedFromX(e.CanvasLocation.X);
                fe.OnScrubPreviewMove(t);
                sender?.Refresh();
                return GH_ObjectResponse.Capture;
            }

            if (!_stepPrevRect.IsEmpty && _stepPrevRect.Contains(e.CanvasLocation))
            {
                fe.OnScrubStep(-1);
                sender?.Refresh();
                return GH_ObjectResponse.Handled;
            }

            if (!_stepNextRect.IsEmpty && _stepNextRect.Contains(e.CanvasLocation))
            {
                fe.OnScrubStep(1);
                sender?.Refresh();
                return GH_ObjectResponse.Handled;
            }

            return GH_ObjectResponse.Ignore;
        }

        protected override GH_ObjectResponse HandleExtraMouseMove(GH_Canvas sender, GH_CanvasMouseEvent e, IMediaCanvasNode node)
        {
            if (!_isScrubbing || Owner is not FrameExtractComponent fe)
                return GH_ObjectResponse.Ignore;

            float zoom = sender?.Viewport?.Zoom ?? LastRenderedZoom;
            if (node.IsPreviewCollapsed || Owner.Locked || !CanInteractWithCardControls(zoom))
            {
                CancelActiveInteraction(sender);
                return GH_ObjectResponse.Release;
            }

            double t = ComputeNormalizedFromX(e.CanvasLocation.X);
            fe.OnScrubPreviewMove(t);
            sender?.Refresh();
            return GH_ObjectResponse.Handled;
        }

        protected override GH_ObjectResponse HandleExtraMouseUp(GH_Canvas sender, GH_CanvasMouseEvent e, IMediaCanvasNode node)
        {
            if (!_isScrubbing || Owner is not FrameExtractComponent fe)
                return GH_ObjectResponse.Ignore;

            float zoom = sender?.Viewport?.Zoom ?? LastRenderedZoom;
            if (node.IsPreviewCollapsed || Owner.Locked || !CanInteractWithCardControls(zoom))
            {
                CancelActiveInteraction(sender);
                return GH_ObjectResponse.Release;
            }

            _isScrubbing = false;
            DisposePreDragSnapshot();
            double t = ComputeNormalizedFromX(e.CanvasLocation.X);
            fe.OnScrubCommit(t, _dragStartPlayheadT);
            ClearCapturingCanvas();
            sender?.Refresh();
            return GH_ObjectResponse.Release;
        }

        internal void StartScrubForTest(double initialNorm, GH_Canvas? canvas = null)
        {
            if (Owner is not FrameExtractComponent fe || fe.IsParametricControlled || Owner.Locked)
                return;

            _isScrubbing = true;
            _dragStartPlayheadT = fe.InteractivePlayheadT;
            DisposePreDragSnapshot();
            (_dragStartBitmapClone, _dragStartBitmapIdentity) = fe.CaptureCurrentThumbnailSnapshotForScrub();
            RecordCapturingCanvas(canvas);
            fe.OnScrubPreviewMove(initialNorm);
        }

        internal void SimulateDragGestureForTest(double startNorm, IEnumerable<double> moveNorms, double endNorm)
        {
            if (Owner is not FrameExtractComponent fe || fe.IsParametricControlled || Owner.Locked)
                return;

            _isScrubbing = true;
            _dragStartPlayheadT = fe.InteractivePlayheadT;
            fe.OnScrubPreviewMove(startNorm);
            foreach (var m in moveNorms)
                fe.OnScrubPreviewMove(m);
            _isScrubbing = false;
            fe.OnScrubCommit(endNorm, _dragStartPlayheadT);
        }

        private double ComputeNormalizedFromX(float x)
        {
            if (_scrubTrackRect.Width <= 0.001f)
                return 0.0;
            return Math.Clamp((x - _scrubTrackRect.X) / _scrubTrackRect.Width, 0.0, 1.0);
        }
    }
}
