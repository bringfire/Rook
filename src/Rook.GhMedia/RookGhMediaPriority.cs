using Grasshopper;
using Grasshopper.Kernel;
using Rook.GhMedia.UI;

namespace Rook.GhMedia
{
    /// <summary>
    /// Registers Rook tab metadata (icon, short name, symbol) with Grasshopper's component server.
    /// </summary>
    public sealed class RookGhMediaPriority : GH_AssemblyPriority
    {
        public override GH_LoadingInstruction PriorityLoad()
        {
            Instances.ComponentServer.AddCategoryShortName("Rook", "Rook");
            Instances.ComponentServer.AddCategorySymbolName("Rook", 'R');
            Instances.ComponentServer.AddCategoryIcon("Rook", RookMediaIcons.CategoryIcon16());
            return GH_LoadingInstruction.Proceed;
        }
    }
}
