using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace Rook.GhMedia.UI
{
    /// <summary>
    /// Dependency-free 4x supersampled GDI+ vector icon factory for Rook.GhMedia
    /// Grasshopper components, parameters, category tab, and assembly info.
    /// Returns an independent Bitmap clone per call so callers can safely dispose icons.
    /// </summary>
    internal static class RookMediaIcons
    {
        private static readonly ConcurrentDictionary<string, Bitmap> Cache = new(StringComparer.Ordinal);
        private static readonly object CloneLock = new();

        private static readonly Color TileFill = Color.FromArgb(255, 24, 29, 41);
        private static readonly Color RookBlue = Color.FromArgb(255, 59, 130, 246);
        private static readonly Color CameraSky = Color.FromArgb(255, 56, 189, 248);
        private static readonly Color CaptureEmerald = Color.FromArgb(255, 16, 185, 129);
        private static readonly Color GenerateViolet = Color.FromArgb(255, 168, 85, 247);
        private static readonly Color EditCoral = Color.FromArgb(255, 244, 63, 94);
        private static readonly Color ComposeAmber = Color.FromArgb(255, 245, 158, 11);
        private static readonly Color ParamSlate = Color.FromArgb(255, 148, 163, 184);

        public static Bitmap RookLogo24() => GetOrRender24("rook_logo_24", DrawRookLogo);
        public static Bitmap CategoryIcon16() => GetOrRender16("rook_cat_16", DrawCategoryRookLogo);

        // Camera panel
        public static Bitmap Camera() => GetOrRender24("camera", DrawCamera);
        public static Bitmap GetCamera() => GetOrRender24("get_camera", DrawGetCamera);

        // Capture panel
        public static Bitmap ViewportCapture() => GetOrRender24("viewport_capture", DrawViewportCapture);
        public static Bitmap GeometricMask() => GetOrRender24("geometric_mask", DrawGeometricMask);
        public static Bitmap LoadImage() => GetOrRender24("load_image", DrawLoadImage);
        public static Bitmap LoadVideo() => GetOrRender24("load_video", DrawLoadVideo);

        // Generate panel
        public static Bitmap ImageGenerate() => GetOrRender24("image_generate", DrawImageGenerate);
        public static Bitmap VideoGenerate() => GetOrRender24("video_generate", DrawVideoGenerate);

        // Edit panel
        public static Bitmap FrameExtract() => GetOrRender24("frame_extract", DrawFrameExtract);

        // Compose panel
        public static Bitmap Composite() => GetOrRender24("composite", DrawComposite);
        public static Bitmap ContactSheet() => GetOrRender24("contact_sheet", DrawContactSheet);
        public static Bitmap MediaPreview() => GetOrRender24("media_preview", DrawMediaPreview);

        // Presets panel
        public static Bitmap ImageModelPicker() => GetOrRender24("picker_image_model", DrawImageModelPicker);
        public static Bitmap VideoModelPicker() => GetOrRender24("picker_video_model", DrawVideoModelPicker);
        public static Bitmap DisplayModePicker() => GetOrRender24("picker_display_mode", DrawDisplayModePicker);
        public static Bitmap FormatPicker() => GetOrRender24("picker_format", DrawFormatPicker);

        // Hidden parameter icons
        public static Bitmap MediaParam() => GetOrRender24("param_media", DrawMediaParam);
        public static Bitmap ImageParam() => GetOrRender24("param_image", DrawImageParam);
        public static Bitmap VideoParam() => GetOrRender24("param_video", DrawVideoParam);
        public static Bitmap CameraParam() => GetOrRender24("param_camera", DrawCameraParam);

        private static Bitmap GetOrRender24(string key, Action<Graphics> painter96)
        {
            var master = Cache.GetOrAdd(key, _ => RenderSupersampled(24, 96, painter96));
            return CloneBitmap(master);
        }

        private static Bitmap GetOrRender16(string key, Action<Graphics> painter64)
        {
            var master = Cache.GetOrAdd(key, _ => RenderSupersampled(16, 64, painter64));
            return CloneBitmap(master);
        }

        internal static Bitmap RenderSupersampled(int targetSize, int hiResSize, Action<Graphics> painter)
        {
            using var hiRes = new Bitmap(hiResSize, hiResSize, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(hiRes))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Transparent);
                painter(g);
            }

            var output = new Bitmap(targetSize, targetSize, PixelFormat.Format32bppArgb);
            using (var gOut = Graphics.FromImage(output))
            {
                gOut.SmoothingMode = SmoothingMode.AntiAlias;
                gOut.PixelOffsetMode = PixelOffsetMode.HighQuality;
                gOut.CompositingQuality = CompositingQuality.HighQuality;
                gOut.InterpolationMode = InterpolationMode.HighQualityBicubic;
                gOut.Clear(Color.Transparent);
                gOut.DrawImage(hiRes, new Rectangle(0, 0, targetSize, targetSize));
            }
            return output;
        }

        private static Bitmap CloneBitmap(Bitmap master)
        {
            lock (CloneLock)
            {
                return master.Clone(new Rectangle(0, 0, master.Width, master.Height), PixelFormat.Format32bppArgb);
            }
        }

        private static void DrawTile96(Graphics g, Color accent)
        {
            var rect = new RectangleF(4f, 4f, 88f, 88f);
            using var path = RoundedRect(rect, 18f);
            using var fill = new LinearGradientBrush(
                rect,
                Color.FromArgb(255, 30, 36, 52),
                TileFill,
                LinearGradientMode.Vertical);
            g.FillPath(fill, path);

            using var accentRim = new Pen(Color.FromArgb(190, accent.R, accent.G, accent.B), 4.5f);
            g.DrawPath(accentRim, path);
        }

        private static void DrawRookLogo(Graphics g)
        {
            DrawTile96(g, RookBlue);
            DrawRookSilhouette(g, 96f, Color.White, RookBlue);
        }

        private static void DrawCategoryRookLogo(Graphics g)
        {
            // Bold castle turret centered directly on transparent background for the Grasshopper tab icon (64->16).
            var badgeRect = new RectangleF(2f, 2f, 60f, 60f);
            using var path = RoundedRect(badgeRect, 14f);
            using var fill = new SolidBrush(Color.FromArgb(255, 28, 36, 56));
            using var border = new Pen(RookBlue, 4f);
            g.FillPath(fill, path);
            g.DrawPath(border, path);

            DrawRookSilhouette(g, 64f, Color.White, RookBlue);
        }

        private static void DrawRookSilhouette(Graphics g, float size, Color bodyColor, Color accentColor)
        {
            float s = size / 96f;
            using var white = new SolidBrush(bodyColor);
            using var accent = new SolidBrush(accentColor);

            // Crenellations + crown band
            g.FillRectangle(white, 24f * s, 18f * s, 12f * s, 14f * s);
            g.FillRectangle(white, 42f * s, 18f * s, 12f * s, 14f * s);
            g.FillRectangle(white, 60f * s, 18f * s, 12f * s, 14f * s);
            g.FillRectangle(white, 24f * s, 28f * s, 48f * s, 10f * s);

            // Tapered shaft
            var shaft = new[]
            {
                new PointF(30f * s, 38f * s),
                new PointF(66f * s, 38f * s),
                new PointF(62f * s, 66f * s),
                new PointF(34f * s, 66f * s),
            };
            g.FillPolygon(white, shaft);

            // Accent slit window + base plinth
            g.FillRectangle(accent, 44f * s, 45f * s, 8f * s, 13f * s);
            g.FillRectangle(white, 23f * s, 68f * s, 50f * s, 11f * s);
        }

        private static void DrawCamera(Graphics g)
        {
            DrawTile96(g, CameraSky);

            using var white = new SolidBrush(Color.White);
            using var camBodyPath = RoundedRect(new RectangleF(16f, 34f, 34f, 28f), 6f);
            g.FillPath(white, camBodyPath);

            // Camera top reel bump
            using var topBump = RoundedRect(new RectangleF(22f, 26f, 16f, 10f), 4f);
            g.FillPath(white, topBump);

            // Lens barrel + sky frustum rays
            var barrel = new[]
            {
                new PointF(49f, 41f),
                new PointF(58f, 35f),
                new PointF(58f, 61f),
                new PointF(49f, 55f),
            };
            g.FillPolygon(white, barrel);

            var cone = new[]
            {
                new PointF(59f, 37f),
                new PointF(80f, 22f),
                new PointF(80f, 74f),
                new PointF(59f, 59f),
            };
            using var coneBrush = new SolidBrush(Color.FromArgb(120, CameraSky.R, CameraSky.G, CameraSky.B));
            using var conePen = new Pen(CameraSky, 4f) { LineJoin = LineJoin.Round };
            g.FillPolygon(coneBrush, cone);
            g.DrawPolygon(conePen, cone);

            using var dot = new SolidBrush(TileFill);
            g.FillEllipse(dot, 28f, 43f, 10f, 10f);
        }

        private static void DrawGetCamera(Graphics g)
        {
            DrawTile96(g, CameraSky);

            // Outer lens ring
            using var whitePen = new Pen(Color.White, 6f);
            g.DrawEllipse(whitePen, 22f, 22f, 52f, 52f);

            // Inner reticle ring
            using var skyPen = new Pen(CameraSky, 4.5f);
            g.DrawEllipse(skyPen, 34f, 34f, 28f, 28f);

            // Capture arrow pointing into center
            using var arrowFill = new SolidBrush(CameraSky);
            using var arrowOutline = new Pen(TileFill, 4f) { LineJoin = LineJoin.Round };
            var arrow = new[]
            {
                new PointF(68f, 16f),
                new PointF(78f, 26f),
                new PointF(61f, 43f),
                new PointF(67f, 49f),
                new PointF(46f, 50f),
                new PointF(47f, 29f),
                new PointF(53f, 35f),
            };
            g.DrawPolygon(arrowOutline, arrow);
            g.FillPolygon(arrowFill, arrow);
        }

        private static void DrawViewportCapture(Graphics g)
        {
            DrawTile96(g, CaptureEmerald);

            using var bracketPen = new Pen(Color.White, 6f)
            {
                StartCap = LineCap.Square,
                EndCap = LineCap.Square,
                LineJoin = LineJoin.Miter,
            };

            // 4 corner viewfinder brackets
            g.DrawLines(bracketPen, new[] { new PointF(20f, 34f), new PointF(20f, 20f), new PointF(34f, 20f) });
            g.DrawLines(bracketPen, new[] { new PointF(62f, 20f), new PointF(76f, 20f), new PointF(76f, 34f) });
            g.DrawLines(bracketPen, new[] { new PointF(20f, 62f), new PointF(20f, 76f), new PointF(34f, 76f) });
            g.DrawLines(bracketPen, new[] { new PointF(62f, 76f), new PointF(76f, 76f), new PointF(76f, 62f) });

            // Inner captured viewport rectangle + focus dot
            using var innerRect = RoundedRect(new RectangleF(32f, 32f, 32f, 32f), 5f);
            using var innerFill = new SolidBrush(Color.FromArgb(140, CaptureEmerald.R, CaptureEmerald.G, CaptureEmerald.B));
            using var innerBorder = new Pen(CaptureEmerald, 4f);
            g.FillPath(innerFill, innerRect);
            g.DrawPath(innerBorder, innerRect);

            using var whiteDot = new SolidBrush(Color.White);
            g.FillEllipse(whiteDot, 43f, 43f, 10f, 10f);
        }

        private static void DrawGeometricMask(Graphics g)
        {
            DrawTile96(g, CaptureEmerald);

            var frameRect = new RectangleF(20f, 20f, 56f, 56f);
            using var framePath = RoundedRect(frameRect, 10f);

            // Split left/right mask matte + crisp circular cutout
            var oldClip = g.Clip;
            g.SetClip(framePath);
            using (var darkHalf = new SolidBrush(Color.FromArgb(255, 18, 22, 32)))
            using (var emeraldHalf = new SolidBrush(Color.FromArgb(180, CaptureEmerald.R, CaptureEmerald.G, CaptureEmerald.B)))
            {
                g.FillRectangle(darkHalf, 20f, 20f, 28f, 56f);
                g.FillRectangle(emeraldHalf, 48f, 20f, 28f, 56f);
            }
            using (var circleWhite = new SolidBrush(Color.White))
            {
                g.FillEllipse(circleWhite, 31f, 31f, 34f, 34f);
            }
            g.Clip = oldClip;

            using var borderPen = new Pen(Color.White, 5f);
            g.DrawPath(borderPen, framePath);
        }

        private static void DrawLoadImage(Graphics g)
        {
            DrawTile96(g, CaptureEmerald);

            // Image card frame (slightly lowered so arrow stands tall above right)
            var picRect = new RectangleF(18f, 26f, 52f, 50f);
            using var picPath = RoundedRect(picRect, 8f);
            using var picFill = new SolidBrush(Color.FromArgb(255, 38, 46, 66));
            using var picPen = new Pen(Color.White, 5f);
            g.FillPath(picFill, picPath);

            // Crisp mountain + sun inside picture
            using (var mountain = new SolidBrush(Color.White))
            {
                g.FillPolygon(mountain, new[]
                {
                    new PointF(23f, 70f),
                    new PointF(38f, 46f),
                    new PointF(51f, 62f),
                    new PointF(58f, 54f),
                    new PointF(65f, 70f),
                });
            }
            g.DrawPath(picPen, picPath);

            // Bold Emerald upward import arrow badge
            using var badgeBg = new SolidBrush(TileFill);
            g.FillEllipse(badgeBg, 51f, 13f, 34f, 34f);
            using var arrowFill = new SolidBrush(CaptureEmerald);
            var upArrow = new[]
            {
                new PointF(68f, 17f),
                new PointF(81f, 31f),
                new PointF(73f, 31f),
                new PointF(73f, 43f),
                new PointF(63f, 43f),
                new PointF(63f, 31f),
                new PointF(55f, 31f),
            };
            g.FillPolygon(arrowFill, upArrow);
        }

        private static void DrawLoadVideo(Graphics g)
        {
            DrawTile96(g, CaptureEmerald);

            // Clapper/film frame card with sprocket notches
            var vidRect = new RectangleF(16f, 27f, 56f, 48f);
            using var vidPath = RoundedRect(vidRect, 8f);
            using var vidFill = new SolidBrush(Color.FromArgb(255, 34, 42, 62));
            using var vidPen = new Pen(Color.White, 5f);
            g.FillPath(vidFill, vidPath);
            g.DrawPath(vidPen, vidPath);

            using (var notch = new SolidBrush(Color.FromArgb(210, 224, 234, 248)))
            {
                g.FillRectangle(notch, 22f, 32f, 8f, 5f);
                g.FillRectangle(notch, 35f, 32f, 8f, 5f);
                g.FillRectangle(notch, 22f, 64f, 8f, 5f);
                g.FillRectangle(notch, 35f, 64f, 8f, 5f);
            }

            // Crisp white play triangle
            using (var play = new SolidBrush(Color.White))
            {
                g.FillPolygon(play, new[]
                {
                    new PointF(34f, 42f),
                    new PointF(52f, 51f),
                    new PointF(34f, 60f),
                });
            }

            // Emerald upward import arrow badge
            using var badgeBg = new SolidBrush(TileFill);
            g.FillEllipse(badgeBg, 51f, 13f, 34f, 34f);
            using var arrowFill = new SolidBrush(CaptureEmerald);
            g.FillPolygon(arrowFill, new[]
            {
                new PointF(68f, 17f),
                new PointF(81f, 31f),
                new PointF(73f, 31f),
                new PointF(73f, 43f),
                new PointF(63f, 43f),
                new PointF(63f, 31f),
                new PointF(55f, 31f),
            });
        }

        private static void DrawFrameExtract(Graphics g)
        {
            DrawTile96(g, EditCoral);

            // Upper extracted single frame preview box with coral highlight
            var topBox = new RectangleF(28f, 17f, 40f, 30f);
            using var topPath = RoundedRect(topBox, 5f);
            using var topFill = new SolidBrush(Color.FromArgb(220, EditCoral.R, EditCoral.G, EditCoral.B));
            using var topPen = new Pen(Color.White, 4.5f);
            g.FillPath(topFill, topPath);
            g.DrawPath(topPen, topPath);

            // Upward extraction caret from strip into frame box
            using (var whiteBrush = new SolidBrush(Color.White))
            {
                g.FillPolygon(whiteBrush, new[]
                {
                    new PointF(48f, 23f),
                    new PointF(57f, 35f),
                    new PointF(39f, 35f),
                });
            }

            // Bottom filmstrip track (3 cells) + glowing scrubber playhead line
            var stripRect = new RectangleF(15f, 54f, 66f, 24f);
            using var stripPath = RoundedRect(stripRect, 5f);
            using var stripFill = new SolidBrush(Color.FromArgb(255, 34, 39, 56));
            using var stripPen = new Pen(Color.White, 4f);
            g.FillPath(stripFill, stripPath);
            g.DrawPath(stripPen, stripPath);

            using (var cellBrush = new SolidBrush(Color.FromArgb(170, 180, 196, 220)))
            {
                g.FillRectangle(cellBrush, 20f, 59f, 14f, 14f);
                g.FillRectangle(cellBrush, 39f, 59f, 18f, 14f);
                g.FillRectangle(cellBrush, 62f, 59f, 14f, 14f);
            }

            // Playhead vertical scrub cursor needle + cap
            using var needlePen = new Pen(EditCoral, 5f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(needlePen, 48f, 49f, 48f, 82f);
            using var needleCore = new Pen(Color.White, 2.2f);
            g.DrawLine(needleCore, 48f, 50f, 48f, 81f);
        }

        private static void DrawImageGenerate(Graphics g)
        {
            DrawTile96(g, GenerateViolet);

            var frameRect = new RectangleF(18f, 24f, 54f, 52f);
            using var framePath = RoundedRect(frameRect, 8f);
            using var frameFill = new SolidBrush(Color.FromArgb(255, 38, 42, 62));
            using var framePen = new Pen(Color.White, 5f);
            g.FillPath(frameFill, framePath);

            using (var mountain = new SolidBrush(Color.White))
            {
                g.FillPolygon(mountain, new[]
                {
                    new PointF(23f, 70f),
                    new PointF(38f, 48f),
                    new PointF(50f, 61f),
                    new PointF(58f, 51f),
                    new PointF(67f, 70f),
                });
            }
            g.DrawPath(framePen, framePath);

            DrawSparkle(g, new PointF(68f, 26f), 17f, GenerateViolet, Color.White);
        }

        private static void DrawVideoGenerate(Graphics g)
        {
            DrawTile96(g, GenerateViolet);

            var frameRect = new RectangleF(17f, 24f, 58f, 50f);
            using var framePath = RoundedRect(frameRect, 9f);
            using var frameFill = new SolidBrush(Color.FromArgb(255, 38, 42, 62));
            using var framePen = new Pen(Color.White, 5f);
            g.FillPath(frameFill, framePath);
            g.DrawPath(framePen, framePath);

            // Play triangle inside film frame
            using var playBrush = new SolidBrush(Color.White);
            g.FillPolygon(playBrush, new[]
            {
                new PointF(37f, 36f),
                new PointF(58f, 49f),
                new PointF(37f, 62f),
            });

            DrawSparkle(g, new PointF(70f, 25f), 17f, GenerateViolet, Color.White);
        }

        private static void DrawComposite(Graphics g)
        {
            DrawTile96(g, ComposeAmber);

            // Back layer card (upper-left)
            using var backPath = RoundedRect(new RectangleF(19f, 19f, 38f, 38f), 7f);
            using var backFill = new SolidBrush(Color.FromArgb(230, 255, 255, 255));
            g.FillPath(backFill, backPath);

            // Front overlapping layer card (lower-right, Amber accent with dark cutout halo)
            using var haloPath = RoundedRect(new RectangleF(35f, 35f, 46f, 46f), 9f);
            using var haloBrush = new SolidBrush(TileFill);
            g.FillPath(haloBrush, haloPath);

            using var frontPath = RoundedRect(new RectangleF(39f, 39f, 38f, 38f), 7f);
            using var frontFill = new SolidBrush(Color.FromArgb(225, ComposeAmber.R, ComposeAmber.G, ComposeAmber.B));
            using var frontPen = new Pen(Color.White, 4.5f);
            g.FillPath(frontFill, frontPath);
            g.DrawPath(frontPen, frontPath);
        }

        private static void DrawContactSheet(Graphics g)
        {
            DrawTile96(g, ComposeAmber);

            using var cellBrush = new SolidBrush(Color.White);
            using var captionBrush = new SolidBrush(ComposeAmber);

            float[] xs = { 20f, 52f };
            float[] ys = { 20f, 52f };
            foreach (float y in ys)
            {
                foreach (float x in xs)
                {
                    using var cell = RoundedRect(new RectangleF(x, y, 24f, 18f), 3.5f);
                    g.FillPath(cellBrush, cell);
                    g.FillRectangle(captionBrush, x, y + 20f, 24f, 4.5f);
                }
            }
        }

        private static void DrawMediaPreview(Graphics g)
        {
            DrawTile96(g, ComposeAmber);

            // Stylized eye / viewer outline
            using var eyePath = new GraphicsPath();
            eyePath.AddBezier(15f, 48f, 30f, 24f, 66f, 24f, 81f, 48f);
            eyePath.AddBezier(81f, 48f, 66f, 72f, 30f, 72f, 15f, 48f);
            eyePath.CloseFigure();

            using var eyeFill = new SolidBrush(Color.FromArgb(255, 36, 40, 56));
            using var eyePen = new Pen(Color.White, 5.5f) { LineJoin = LineJoin.Round };
            g.FillPath(eyeFill, eyePath);
            g.DrawPath(eyePen, eyePath);

            using var iris = new SolidBrush(ComposeAmber);
            using var pupil = new SolidBrush(Color.White);
            g.FillEllipse(iris, 35f, 35f, 26f, 26f);
            g.FillEllipse(pupil, 43f, 43f, 10f, 10f);
        }

        private static void DrawImageModelPicker(Graphics g)
        {
            DrawTile96(g, GenerateViolet);
            using var pill = RoundedRect(new RectangleF(14f, 16f, 68f, 22f), 5f);
            using var pillFill = new SolidBrush(Color.FromArgb(60, 168, 85, 247));
            using var pillPen = new Pen(GenerateViolet, 3.5f);
            g.FillPath(pillFill, pill);
            g.DrawPath(pillPen, pill);

            using var drop = RoundedRect(new RectangleF(14f, 44f, 68f, 36f), 5f);
            using var dropPen = new Pen(Color.White, 3.5f);
            g.DrawPath(dropPen, drop);
            using var chev = new Pen(Color.White, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLines(chev, new[] { new PointF(63f, 24f), new PointF(69f, 30f), new PointF(75f, 24f) });
            DrawSparkle(g, new PointF(37f, 62f), 11f, GenerateViolet, Color.White);
        }

        private static void DrawVideoModelPicker(Graphics g)
        {
            DrawTile96(g, EditCoral);
            using var pill = RoundedRect(new RectangleF(14f, 16f, 68f, 22f), 5f);
            using var pillFill = new SolidBrush(Color.FromArgb(60, 244, 63, 94));
            using var pillPen = new Pen(EditCoral, 3.5f);
            g.FillPath(pillFill, pill);
            g.DrawPath(pillPen, pill);

            using var drop = RoundedRect(new RectangleF(14f, 44f, 68f, 36f), 5f);
            using var dropPen = new Pen(Color.White, 3.5f);
            g.DrawPath(dropPen, drop);
            using var chev = new Pen(Color.White, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLines(chev, new[] { new PointF(63f, 24f), new PointF(69f, 30f), new PointF(75f, 24f) });
            using var play = new SolidBrush(EditCoral);
            g.FillPolygon(play, new[] { new PointF(34f, 52f), new PointF(56f, 62f), new PointF(34f, 72f) });
        }

        private static void DrawDisplayModePicker(Graphics g)
        {
            DrawTile96(g, CaptureEmerald);
            using var box1 = RoundedRect(new RectangleF(16f, 18f, 64f, 26f), 5f);
            using var box2 = RoundedRect(new RectangleF(16f, 50f, 64f, 26f), 5f);
            using var fill1 = new SolidBrush(Color.FromArgb(65, 16, 185, 129));
            using var pen1 = new Pen(CaptureEmerald, 3.8f);
            using var pen2 = new Pen(Color.White, 3.8f);
            g.FillPath(fill1, box1);
            g.DrawPath(pen1, box1);
            g.DrawPath(pen2, box2);

            using var white = new SolidBrush(Color.White);
            g.FillEllipse(white, 24f, 25f, 12f, 12f);
            g.FillEllipse(white, 24f, 57f, 12f, 12f);
            using var linePen = new Pen(Color.White, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(linePen, 44f, 31f, 70f, 31f);
            g.DrawLine(linePen, 44f, 63f, 66f, 63f);
        }

        private static void DrawFormatPicker(Graphics g)
        {
            DrawTile96(g, CameraSky);
            using var wide = RoundedRect(new RectangleF(14f, 24f, 68f, 40f), 5f);
            using var wideFill = new SolidBrush(Color.FromArgb(45, 56, 189, 248));
            using var widePen = new Pen(CameraSky, 4.2f);
            g.FillPath(wideFill, wide);
            g.DrawPath(widePen, wide);

            using var inner = RoundedRect(new RectangleF(24f, 32f, 28f, 24f), 3f);
            using var whitePen = new Pen(Color.White, 3.8f);
            g.DrawPath(whitePen, inner);

            using var tickPen = new Pen(Color.White, 4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(tickPen, 16f, 74f, 80f, 74f);
            g.DrawLine(tickPen, 38f, 69f, 38f, 79f);
            g.DrawLine(tickPen, 58f, 69f, 58f, 79f);
        }

        private static void DrawMediaParam(Graphics g)
        {
            DrawParamHexBadge(g, ParamSlate);
            using var diamond = new SolidBrush(Color.White);
            g.FillPolygon(diamond, new[]
            {
                new PointF(48f, 29f),
                new PointF(67f, 48f),
                new PointF(48f, 67f),
                new PointF(29f, 48f),
            });
            using var dot = new SolidBrush(ParamSlate);
            g.FillEllipse(dot, 42f, 42f, 12f, 12f);
        }

        private static void DrawImageParam(Graphics g)
        {
            DrawParamHexBadge(g, CaptureEmerald);
            using var rect = RoundedRect(new RectangleF(26f, 28f, 44f, 40f), 6f);
            using var pen = new Pen(Color.White, 4.5f);
            g.DrawPath(pen, rect);
            using var white = new SolidBrush(Color.White);
            g.FillPolygon(white, new[]
            {
                new PointF(31f, 63f),
                new PointF(44f, 45f),
                new PointF(54f, 56f),
                new PointF(60f, 49f),
                new PointF(66f, 63f),
            });
        }

        private static void DrawVideoParam(Graphics g)
        {
            DrawParamHexBadge(g, GenerateViolet);
            using var rect = RoundedRect(new RectangleF(25f, 29f, 46f, 38f), 6f);
            using var pen = new Pen(Color.White, 4.5f);
            g.DrawPath(pen, rect);
            using var play = new SolidBrush(Color.White);
            g.FillPolygon(play, new[]
            {
                new PointF(42f, 38f),
                new PointF(59f, 48f),
                new PointF(42f, 58f),
            });
        }

        private static void DrawCameraParam(Graphics g)
        {
            DrawParamHexBadge(g, CameraSky);
            using var pen = new Pen(Color.White, 5f);
            g.DrawEllipse(pen, 28f, 28f, 40f, 40f);
            using var dot = new SolidBrush(Color.White);
            g.FillEllipse(dot, 41f, 41f, 14f, 14f);
        }

        private static void DrawParamHexBadge(Graphics g, Color accent)
        {
            var hex = new PointF[6];
            for (int i = 0; i < 6; i++)
            {
                double ang = (Math.PI / 180.0) * (60 * i - 30);
                hex[i] = new PointF(48f + (float)(42.0 * Math.Cos(ang)), 48f + (float)(42.0 * Math.Sin(ang)));
            }
            using var fill = new SolidBrush(TileFill);
            using var border = new Pen(accent, 5f) { LineJoin = LineJoin.Round };
            g.FillPolygon(fill, hex);
            g.DrawPolygon(border, hex);
        }

        private static void DrawSparkle(Graphics g, PointF center, float radius, Color outerColor, Color innerColor)
        {
            float rOuter = radius;
            float rInner = radius * 0.34f;
            var pts = new PointF[8];
            for (int i = 0; i < 8; i++)
            {
                double ang = i * Math.PI / 4.0;
                float r = (i % 2 == 0) ? rOuter : rInner;
                pts[i] = new PointF(center.X + (float)(r * Math.Cos(ang)), center.Y + (float)(r * Math.Sin(ang)));
            }

            using var haloPen = new Pen(TileFill, 5.5f) { LineJoin = LineJoin.Round };
            using var outerFill = new SolidBrush(outerColor);
            using var innerFill = new SolidBrush(innerColor);
            g.DrawPolygon(haloPen, pts);
            g.FillPolygon(outerFill, pts);

            var corePts = new PointF[8];
            for (int i = 0; i < 8; i++)
            {
                double ang = i * Math.PI / 4.0;
                float r = (i % 2 == 0) ? rOuter * 0.58f : rInner * 0.58f;
                corePts[i] = new PointF(center.X + (float)(r * Math.Cos(ang)), center.Y + (float)(r * Math.Sin(ang)));
            }
            g.FillPolygon(innerFill, corePts);
        }

        private static GraphicsPath RoundedRect(RectangleF r, float radius)
        {
            var path = new GraphicsPath();
            float d = radius * 2f;
            path.AddArc(r.X, r.Y, d, d, 180f, 90f);
            path.AddArc(r.Right - d, r.Y, d, d, 270f, 90f);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0f, 90f);
            path.AddArc(r.X, r.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }
    }
}
