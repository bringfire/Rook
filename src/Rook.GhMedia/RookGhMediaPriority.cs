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
        internal const string CategoryFullName = "Rook";
        internal const string CategoryShortName = "Rk";
        internal const char CategorySymbol = 'R';

        public override GH_LoadingInstruction PriorityLoad()
        {
            Instances.ComponentServer.AddCategoryShortName(CategoryFullName, CategoryShortName);
            Instances.ComponentServer.AddCategorySymbolName(CategoryFullName, CategorySymbol);
            Instances.ComponentServer.AddCategoryIcon(CategoryFullName, RookMediaIcons.CategoryIcon16());
            return GH_LoadingInstruction.Proceed;
        }
    }
}
