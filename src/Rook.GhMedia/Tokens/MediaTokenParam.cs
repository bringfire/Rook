using System;
using System.Collections.Generic;
using System.Drawing;
using Grasshopper.Kernel;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Tokens
{
    public class MediaTokenParam : GH_PersistentParam<MediaTokenGoo>
    {
        public MediaTokenParam()
            : base(new GH_InstanceDescription(
                "Media",
                "M",
                "Rook MediaToken (Image, Mask, Video, or 3D asset).",
                "Rook",
                "Media"))
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-100000000001");
        public override GH_Exposure Exposure => GH_Exposure.hidden;
        protected override Bitmap Icon => RookMediaIcons.MediaParam();

        protected override GH_GetterResult Prompt_Singular(ref MediaTokenGoo value)
            => GH_GetterResult.cancel;

        protected override GH_GetterResult Prompt_Plural(ref List<MediaTokenGoo> values)
            => GH_GetterResult.cancel;
    }

    public sealed class ImageTokenParam : GH_PersistentParam<ImageTokenGoo>
    {
        public ImageTokenParam()
            : base(new GH_InstanceDescription(
                "Image",
                "Img",
                "Rook ImageToken.",
                "Rook",
                "Media"))
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-100000000002");
        public override GH_Exposure Exposure => GH_Exposure.hidden;
        protected override Bitmap Icon => RookMediaIcons.ImageParam();

        protected override GH_GetterResult Prompt_Singular(ref ImageTokenGoo value)
            => GH_GetterResult.cancel;

        protected override GH_GetterResult Prompt_Plural(ref List<ImageTokenGoo> values)
            => GH_GetterResult.cancel;
    }

    public sealed class VideoTokenParam : GH_PersistentParam<VideoTokenGoo>
    {
        public VideoTokenParam()
            : base(new GH_InstanceDescription(
                "Video",
                "Vid",
                "Rook VideoToken.",
                "Rook",
                "Media"))
        {
        }

        public override Guid ComponentGuid => new("3E7C8F92-45C4-4A84-9F1A-100000000003");
        public override GH_Exposure Exposure => GH_Exposure.hidden;
        protected override Bitmap Icon => RookMediaIcons.VideoParam();

        protected override GH_GetterResult Prompt_Singular(ref VideoTokenGoo value)
            => GH_GetterResult.cancel;

        protected override GH_GetterResult Prompt_Plural(ref List<VideoTokenGoo> values)
            => GH_GetterResult.cancel;
    }
}
