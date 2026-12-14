using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Grasshopper.Kernel;
using Rook.GhMedia.UI;
using Xunit;

namespace Rook.GhMedia.Tests
{
    public class ToolbarIconsAndMetadataTests
    {
        private static Bitmap GetProtectedIcon(IGH_DocumentObject obj)
        {
            var prop = obj.GetType().GetProperty(
                "Icon",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.NotNull(prop);
            var bmp = prop!.GetValue(obj) as Bitmap;
            Assert.NotNull(bmp);
            return bmp!;
        }

        private static byte[] ExtractRgbaAndCountOpaque(Bitmap bmp, out int nonTransparentPixels)
        {
            var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
            var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                var bytes = new byte[stride * bmp.Height];
                Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
                nonTransparentPixels = 0;
                for (int y = 0; y < bmp.Height; y++)
                {
                    int row = y * stride;
                    for (int x = 0; x < bmp.Width; x++)
                    {
                        byte a = bytes[row + x * 4 + 3];
                        if (a > 0)
                            nonTransparentPixels++;
                    }
                }
                return bytes;
            }
            finally
            {
                bmp.UnlockBits(data);
            }
        }

        [Fact]
        public void AllComponentsAndParameters_HaveUniqueIds_Metadata_AndNonBlank24x24Icons()
        {
            var asm = typeof(RookGhMediaInfo).Assembly;
            var docTypes = asm.GetTypes()
                .Where(t => t.IsPublic && !t.IsAbstract && typeof(IGH_DocumentObject).IsAssignableFrom(t))
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .ToList();

            Assert.True(docTypes.Count >= 16, $"Expected >= 16 components/params, found {docTypes.Count}");

            var seenGuids = new HashSet<Guid>();
            var visibleSubCategories = new HashSet<string>(StringComparer.Ordinal);
            var visiblePixelFingerprints = new HashSet<string>(StringComparer.Ordinal);
            int visibleCount = 0;

            foreach (var type in docTypes)
            {
                var obj = (IGH_DocumentObject)Activator.CreateInstance(type)!;
                Assert.NotEqual(Guid.Empty, obj.ComponentGuid);
                Assert.True(seenGuids.Add(obj.ComponentGuid), $"Duplicate ComponentGuid on {type.Name}");

                Assert.False(string.IsNullOrWhiteSpace(obj.Name), $"{type.Name} Name missing");
                Assert.False(string.IsNullOrWhiteSpace(obj.NickName), $"{type.Name} NickName missing");
                Assert.False(string.IsNullOrWhiteSpace(obj.Description), $"{type.Name} Description missing");
                Assert.Equal("Rook", obj.Category);
                Assert.False(string.IsNullOrWhiteSpace(obj.SubCategory), $"{type.Name} SubCategory missing");

                using var protectedIcon = GetProtectedIcon(obj);
                Assert.Equal(24, protectedIcon.Width);
                Assert.Equal(24, protectedIcon.Height);

                var bytes = ExtractRgbaAndCountOpaque(protectedIcon, out int opaque);
                Assert.True(opaque > 100, $"{type.Name} icon appears nearly blank ({opaque} opaque pixels)");

                // Verify Grasshopper's public Icon_24x24 accessor also resolves cleanly.
                var ghIcon = obj.Icon_24x24;
                Assert.NotNull(ghIcon);
                Assert.Equal(24, ghIcon.Width);
                Assert.Equal(24, ghIcon.Height);

                if (obj.Exposure != GH_Exposure.hidden)
                {
                    visibleCount++;
                    visibleSubCategories.Add(obj.SubCategory);
                    Assert.True(
                        visiblePixelFingerprints.Add(Convert.ToBase64String(bytes)),
                        $"Visible component {type.Name} shares an identical icon with another component.");
                }
            }

            Assert.Equal(12, visibleCount);
            Assert.Equal(
                new HashSet<string>(StringComparer.Ordinal) { "Camera", "Capture", "Generate", "Edit", "Compose" },
                visibleSubCategories);
        }

        [Fact]
        public void AssemblyInfoAndCategoryIcon_AreValidAndSafeAgainstCallerDispose()
        {
            var info = new RookGhMediaInfo();
            Assert.False(string.IsNullOrWhiteSpace(info.Name));
            Assert.DoesNotContain("spike", info.Version, StringComparison.OrdinalIgnoreCase);

            using (var logo1 = info.Icon)
            {
                Assert.NotNull(logo1);
                Assert.Equal(24, logo1.Width);
                Assert.Equal(24, logo1.Height);
                ExtractRgbaAndCountOpaque(logo1, out int opaque);
                Assert.True(opaque > 100);
            }

            // Subsequent call after caller disposes logo1 must still yield a valid 24x24 bitmap.
            using (var logo2 = info.Icon)
            {
                Assert.NotNull(logo2);
                Assert.Equal(24, logo2.Width);
                Assert.Equal(24, logo2.Height);
            }

            using var cat16 = RookMediaIcons.CategoryIcon16();
            Assert.Equal(16, cat16.Width);
            Assert.Equal(16, cat16.Height);
            ExtractRgbaAndCountOpaque(cat16, out int catOpaque);
            Assert.True(catOpaque > 40);

            Assert.False(string.IsNullOrWhiteSpace(RookGhMediaPriority.CategoryShortName));
            Assert.True(RookGhMediaPriority.CategoryShortName.Length < RookGhMediaPriority.CategoryFullName.Length);
        }
    }
}
