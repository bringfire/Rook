using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Threading;

namespace Rook.GhMedia.Imaging
{
    public readonly record struct ContactSheetLayout(
        int Columns,
        int Rows,
        int Padding,
        int CellWidth,
        int CellHeight,
        int CaptionHeight,
        int TotalWidth,
        int TotalHeight);

    /// <summary>
    /// Deterministic grid contact-sheet builder enforcing the 4096 px max dimension
    /// (including padding and caption bars) BEFORE allocating any bitmap.
    /// </summary>
    public static class ContactSheetBuilder
    {
        public static readonly Color SheetBackground = Color.FromArgb(255, 20, 22, 27); // #14161B
        public static readonly Color CellBackground = Color.FromArgb(255, 28, 31, 38);
        public static readonly Color CaptionTextColor = Color.FromArgb(235, 228, 232, 240);

        public static ContactSheetLayout ComputeLayout(
            int imageCount,
            int columns,
            int padding,
            int cellWidth,
            int firstImageWidth,
            int firstImageHeight,
            bool hasAnyLabel)
        {
            if (imageCount <= 0)
                throw new ArgumentException("At least one input image is required.", nameof(imageCount));
            if (columns < 1)
                throw new ArgumentOutOfRangeException(nameof(columns), "Columns must be >= 1.");
            if (padding < 0)
                throw new ArgumentOutOfRangeException(nameof(padding), "Padding must be >= 0.");
            if (cellWidth < 32)
                throw new ArgumentOutOfRangeException(nameof(cellWidth), "CellWidth must be >= 32 px.");
            if (firstImageWidth <= 0 || firstImageHeight <= 0)
                throw new ArgumentOutOfRangeException(nameof(firstImageWidth), "Input image dimensions must be positive.");

            int effectiveCols = Math.Min(columns, imageCount);
            int rows = (imageCount + effectiveCols - 1) / effectiveCols;
            double aspect = firstImageHeight / (double)firstImageWidth;
            int cellHeight = Math.Max(32, (int)Math.Round(cellWidth * aspect));
            int captionHeight = hasAnyLabel ? Math.Clamp((int)Math.Round(cellWidth * 0.08), 18, 36) : 0;

            long totalWidth = (long)padding + (long)effectiveCols * cellWidth + (long)effectiveCols * padding;
            long rowUnit = (long)cellHeight + captionHeight + padding;
            long totalHeight = (long)padding + (long)rows * rowUnit;

            if (totalWidth <= 0 || totalWidth > ImageCodecHelper.MaxCanvasEdgePx)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(cellWidth),
                    $"Contact sheet width ({totalWidth} px with {effectiveCols} cols x {cellWidth}px + {padding}px padding) exceeds {ImageCodecHelper.MaxCanvasEdgePx} px ceiling.");
            }
            if (totalHeight <= 0 || totalHeight > ImageCodecHelper.MaxCanvasEdgePx)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(cellWidth),
                    $"Contact sheet height ({totalHeight} px across {rows} rows with captions/padding) exceeds {ImageCodecHelper.MaxCanvasEdgePx} px ceiling.");
            }

            return new ContactSheetLayout(
                effectiveCols,
                rows,
                padding,
                cellWidth,
                cellHeight,
                captionHeight,
                checked((int)totalWidth),
                checked((int)totalHeight));
        }

        public static Bitmap BuildFromPaths(
            IReadOnlyList<string> imagePaths,
            IReadOnlyList<string?>? labels,
            int columns = 3,
            int padding = 12,
            int cellWidth = 512,
            CancellationToken ct = default)
        {
            if (imagePaths == null || imagePaths.Count == 0)
                throw new ArgumentException("At least one input image path is required.", nameof(imagePaths));

            bool hasAnyLabel = HasAnyLabel(imagePaths.Count, labels);
            var (firstW, firstH) = ImageCodecHelper.ReadImageDimensions(imagePaths[0]);
            var layout = ComputeLayout(
                imagePaths.Count,
                columns,
                padding,
                cellWidth,
                firstW,
                firstH,
                hasAnyLabel);

            ct.ThrowIfCancellationRequested();

            var sheet = new Bitmap(layout.TotalWidth, layout.TotalHeight, PixelFormat.Format32bppArgb);
            var cellCache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var g = Graphics.FromImage(sheet);
                InitializeGraphics(g);

                using var cellBrush = new SolidBrush(CellBackground);
                using var textBrush = new SolidBrush(CaptionTextColor);
                using var font = CreateCaptionFont(Math.Max(11f, layout.CaptionHeight * 0.55f));
                using var format = new StringFormat(StringFormatFlags.NoWrap)
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                };

                for (int i = 0; i < imagePaths.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();

                    var path = imagePaths[i];
                    if (!cellCache.TryGetValue(path, out var thumbCell))
                    {
                        using var decoded = ImageCodecHelper.DecodeScaledFileTo32bppArgbBitmap(
                            path, Math.Max(layout.CellWidth, layout.CellHeight));
                        thumbCell = ScaleContainToCell(decoded, layout.CellWidth, layout.CellHeight);
                        cellCache[path] = thumbCell;
                    }

                    DrawCell(g, layout, i, thumbCell, labels, cellBrush, textBrush, font, format);
                }

                return sheet;
            }
            catch
            {
                sheet.Dispose();
                throw;
            }
            finally
            {
                foreach (var cached in cellCache.Values)
                    cached.Dispose();
            }
        }

        public static Bitmap Build(
            IReadOnlyList<Bitmap> images,
            IReadOnlyList<string?>? labels,
            int columns = 3,
            int padding = 12,
            int cellWidth = 512,
            CancellationToken ct = default)
        {
            if (images == null || images.Count == 0)
                throw new ArgumentException("At least one input image is required.", nameof(images));

            bool hasAnyLabel = HasAnyLabel(images.Count, labels);
            var layout = ComputeLayout(
                images.Count,
                columns,
                padding,
                cellWidth,
                images[0].Width,
                images[0].Height,
                hasAnyLabel);

            ct.ThrowIfCancellationRequested();

            var sheet = new Bitmap(layout.TotalWidth, layout.TotalHeight, PixelFormat.Format32bppArgb);
            try
            {
                using var g = Graphics.FromImage(sheet);
                InitializeGraphics(g);

                using var cellBrush = new SolidBrush(CellBackground);
                using var textBrush = new SolidBrush(CaptionTextColor);
                using var font = CreateCaptionFont(Math.Max(11f, layout.CaptionHeight * 0.55f));
                using var format = new StringFormat(StringFormatFlags.NoWrap)
                {
                    Alignment = StringAlignment.Center,
                    LineAlignment = StringAlignment.Center,
                    Trimming = StringTrimming.EllipsisCharacter,
                };

                for (int i = 0; i < images.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    DrawCell(g, layout, i, images[i], labels, cellBrush, textBrush, font, format);
                }

                return sheet;
            }
            catch
            {
                sheet.Dispose();
                throw;
            }
        }

        private static bool HasAnyLabel(int count, IReadOnlyList<string?>? labels)
        {
            if (labels == null) return false;
            for (int i = 0; i < count && i < labels.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(labels[i]))
                    return true;
            }
            return false;
        }

        private static void InitializeGraphics(Graphics g)
        {
            g.Clear(SheetBackground);
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.SmoothingMode = SmoothingMode.HighQuality;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        }

        private static Bitmap ScaleContainToCell(Bitmap src, int cellWidth, int cellHeight)
        {
            double scale = Math.Min(cellWidth / (double)src.Width, cellHeight / (double)src.Height);
            int drawW = Math.Max(1, (int)Math.Round(src.Width * scale));
            int drawH = Math.Max(1, (int)Math.Round(src.Height * scale));
            var scaled = new Bitmap(drawW, drawH, PixelFormat.Format32bppArgb);
            try
            {
                using var g = Graphics.FromImage(scaled);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingMode = CompositingMode.SourceCopy;
                g.DrawImage(src, 0, 0, drawW, drawH);
                return scaled;
            }
            catch
            {
                scaled.Dispose();
                throw;
            }
        }

        private static void DrawCell(
            Graphics g,
            ContactSheetLayout layout,
            int index,
            Bitmap? img,
            IReadOnlyList<string?>? labels,
            Brush cellBrush,
            Brush textBrush,
            Font font,
            StringFormat format)
        {
            int col = index % layout.Columns;
            int row = index / layout.Columns;
            int x = layout.Padding + col * (layout.CellWidth + layout.Padding);
            int y = layout.Padding + row * (layout.CellHeight + layout.CaptionHeight + layout.Padding);

            g.FillRectangle(cellBrush, new Rectangle(x, y, layout.CellWidth, layout.CellHeight));

            if (img != null && img.Width > 0 && img.Height > 0)
            {
                double scale = Math.Min(layout.CellWidth / (double)img.Width, layout.CellHeight / (double)img.Height);
                int drawW = Math.Max(1, (int)Math.Round(img.Width * scale));
                int drawH = Math.Max(1, (int)Math.Round(img.Height * scale));
                int drawX = x + (layout.CellWidth - drawW) / 2;
                int drawY = y + (layout.CellHeight - drawH) / 2;
                g.DrawImage(img, new Rectangle(drawX, drawY, drawW, drawH));
            }

            if (layout.CaptionHeight > 0 && labels != null && index < labels.Count && !string.IsNullOrWhiteSpace(labels[index]))
            {
                var capRect = new RectangleF(x, y + layout.CellHeight + 2, layout.CellWidth, layout.CaptionHeight - 2);
                g.DrawString(labels[index]!.Trim(), font, textBrush, capRect, format);
            }
        }

        private static Font CreateCaptionFont(float pixelSize)
        {
            foreach (var familyName in new[] { "Segoe UI", "Arial" })
            {
                try
                {
                    return new Font(familyName, pixelSize, FontStyle.Regular, GraphicsUnit.Pixel);
                }
                catch
                {
                }
            }
            return new Font(FontFamily.GenericSansSerif, pixelSize, FontStyle.Regular, GraphicsUnit.Pixel);
        }
    }
}
