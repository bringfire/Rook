using System;
using System.Collections.Generic;

namespace Rook.Bim
{
    /// <summary>
    /// Muted architectural RGB palette for exported RookBIM Rhino layers.
    /// Pure helper with no Revit or RhinoCommon runtime dependencies.
    /// </summary>
    public static class BimExportLayerColorPalette
    {
        private static readonly (byte R, byte G, byte B) FallbackRgb = (128, 138, 148);

        private static readonly Dictionary<string, (byte R, byte G, byte B)> CategoryColors =
            new Dictionary<string, (byte R, byte G, byte B)>(StringComparer.OrdinalIgnoreCase)
            {
                ["Structural Columns"] = (59, 110, 156),
                ["Structural Framing"] = (92, 141, 137),
                ["Structural Foundations"] = (107, 101, 96),
                ["Columns"] = (74, 122, 166),
                ["Walls"] = (166, 159, 152),
                ["Curtain Walls"] = (166, 159, 152),
                ["Floors"] = (188, 184, 177),
                ["Roofs"] = (188, 184, 177),
                ["Ceilings"] = (188, 184, 177),
                ["Doors"] = (122, 153, 172),
                ["Windows"] = (122, 153, 172),
                ["Curtain Panels"] = (122, 153, 172),
                ["Curtain Wall Mullions"] = (122, 153, 172),
                ["Rooms"] = (176, 148, 120),
                ["Furniture"] = (158, 137, 118),
                ["Furniture Systems"] = (158, 137, 118),
                ["Casework"] = (158, 137, 118),
            };

        public static (byte R, byte G, byte B) ParentLayerRgb => (74, 82, 90);

        public static (byte R, byte G, byte B) CategoryRgb(string? category)
        {
            if (string.IsNullOrWhiteSpace(category))
            {
                return FallbackRgb;
            }

            return CategoryColors.TryGetValue(category!.Trim(), out var rgb)
                ? rgb
                : FallbackRgb;
        }
    }
}
