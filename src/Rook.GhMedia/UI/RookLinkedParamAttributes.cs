using System;
using System.Drawing;
using Grasshopper.GUI;
using Grasshopper.GUI.Canvas;
using Grasshopper.Kernel;
using Grasshopper.Kernel.Attributes;

namespace Rook.GhMedia.UI
{
    /// <summary>
    /// Parameter attributes hosted inside <see cref="RookNodeAttributes"/>.
    /// Implements two-pass <see cref="GH_StateTagList"/> measurement &amp; integer bounding box unioning,
    /// delegates wire/halo channels to Grasshopper native <see cref="GH_LinkedParamAttributes"/>,
    /// and resolves tooltips dynamically from the active <see cref="RookNodeAttributes"/> parent.
    /// </summary>
    internal sealed class RookLinkedParamAttributes : GH_LinkedParamAttributes
    {
        private GH_StateTagList? _laidOutTags;

        public RookLinkedParamAttributes(IGH_Param param, IGH_Attributes parent)
            : base(param, parent)
        {
        }

        internal int RequiredTagWidth { get; private set; }
        internal GH_StateTagList? LaidOutTagsForTest => _laidOutTags;

        internal void PrepareTags()
        {
            var tags = Owner?.StateTags;
            if (tags != null && tags.Count > 0)
            {
                _laidOutTags = tags;
                RequiredTagWidth = tags.Count * 20 + 4;
            }
            else
            {
                _laidOutTags = null;
                RequiredTagWidth = 0;
            }
        }

        internal void PositionTags(Rectangle paramIntBounds, bool isInput)
        {
            float centerY = (float)Math.Floor((paramIntBounds.Top + paramIntBounds.Bottom) * 0.5);
            Pivot = new PointF(isInput ? paramIntBounds.Left : paramIntBounds.Right, centerY);

            var combinedBounds = paramIntBounds;
            if (_laidOutTags != null && _laidOutTags.Count > 0)
            {
                int tagH = Math.Max(12, paramIntBounds.Height - 4);
                var anchor = isInput
                    ? new Rectangle(paramIntBounds.Right - 2, paramIntBounds.Top + 2, 0, tagH)
                    : new Rectangle(paramIntBounds.Left + 2, paramIntBounds.Top + 2, 0, tagH);

                var dir = isInput
                    ? GH_StateTagLayoutDirection.Left
                    : GH_StateTagLayoutDirection.Right;

                _laidOutTags.Layout(anchor, dir);

                var tagBox = _laidOutTags.BoundingBox;
                if (!tagBox.IsEmpty && tagBox.Width > 0 && tagBox.Height > 0)
                {
                    // Keep Left/Right unioned to cover all tags while keeping vertical integer alignment
                    // so InputGrip/OutputGrip Floor((Top+Bottom)/2) matches the pin dot row center.
                    int unionLeft = Math.Min(paramIntBounds.Left, tagBox.Left);
                    int unionRight = Math.Max(paramIntBounds.Right, tagBox.Right);
                    combinedBounds = new Rectangle(
                        unionLeft,
                        paramIntBounds.Top,
                        Math.Max(paramIntBounds.Width, unionRight - unionLeft),
                        paramIntBounds.Height);
                }
            }

            Bounds = combinedBounds;
        }

        internal void RenderStateTags(Graphics graphics)
        {
            _laidOutTags?.RenderStateTags(graphics);
        }

        protected override void Layout()
        {
            // Layout is driven coherently by RookNodeAttributes two-pass pin row layout.
        }

        protected override void Render(GH_Canvas canvas, Graphics graphics, GH_CanvasChannel channel)
        {
            if (channel != GH_CanvasChannel.Objects)
                base.Render(canvas, graphics, channel);
        }

        public override void SetupTooltip(PointF canvasPoint, GH_TooltipDisplayEventArgs e)
        {
            // Read Parent dynamically so reparented/retained linked attributes always consult the live parent.
            var parentNode = Parent as RookNodeAttributes;
            if (parentNode != null
                && parentNode.CanShowPinLabelsAndTagTooltips(parentNode.LastRenderedZoom)
                && _laidOutTags != null
                && _laidOutTags.IsTtipPoint(canvasPoint))
            {
                _laidOutTags.TooltipSetup(canvasPoint, e);
                return;
            }

            base.SetupTooltip(canvasPoint, e);
        }
    }
}
