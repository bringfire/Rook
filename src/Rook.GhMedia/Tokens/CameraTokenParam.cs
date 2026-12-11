using System;
using System.Collections.Generic;
using System.Drawing;
using Grasshopper.Kernel;
using Rook.GhMedia.UI;

namespace Rook.GhMedia.Tokens
{
    public sealed class CameraTokenParam : GH_PersistentParam<CameraTokenGoo>
    {
        public CameraTokenParam()
            : base(new GH_InstanceDescription(
                "Rook Camera",
                "Cam",
                "Canonical Rook camera specification.",
                "Rook",
                "Media"))
        {
        }

        public override Guid ComponentGuid => new("A7F2C901-8D4B-4E12-9C3A-000000000020");
        public override GH_Exposure Exposure => GH_Exposure.hidden;
        protected override Bitmap Icon => RookMediaIcons.CameraParam();

        protected override GH_GetterResult Prompt_Singular(ref CameraTokenGoo value)
            => GH_GetterResult.cancel;

        protected override GH_GetterResult Prompt_Plural(ref List<CameraTokenGoo> values)
            => GH_GetterResult.cancel;
    }
}
