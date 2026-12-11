using System;
using System.Drawing;
using Grasshopper.Kernel;
using Rook.GhMedia.UI;

namespace Rook.GhMedia
{
    public sealed class RookGhMediaInfo : GH_AssemblyInfo
    {
        public override string Name => "Rook Media";
        public override Bitmap Icon => RookMediaIcons.RookLogo24();
        public override string Description => "Node-based generative image, mask, and video workflows on the Grasshopper canvas powered by Rook.";
        public override Guid Id => new("8E47C2D1-6E78-4E6D-9E6A-2A77D9D5F301");
        public override string AuthorName => "Bringfire";
        public override string AuthorContact => "https://github.com/Bringfire/Rook";
        public override string Version => typeof(RookGhMediaInfo).Assembly.GetName().Version?.ToString(3) ?? "0.1.0";
    }
}
