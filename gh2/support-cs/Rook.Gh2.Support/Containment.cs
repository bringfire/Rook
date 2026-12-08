// Is a path inside a root? (Windows.)
//
// The rule: for a path that exists, its final path — taken from an open handle on it, so that every junction and link on
// the way has been followed by the operating system — lies inside the root's final path, segment by segment. For a path
// that does not exist, its deepest existing ancestor is resolved the same way and the remaining segments are appended. A
// segment that exists as a link but cannot be followed, or that exists but cannot be opened, gives false with its own
// reason: nothing is assumed about where it leads. A drive-relative path (C:name) is rejected, not interpreted, and so
// is anything that is not an absolute path.
//
// What an answer is: true at the moment it was computed. A folder on the path can be exchanged for a junction afterwards
// (the tests do exactly that), so an answer does not license a later open by name.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Rook.Gh2.Support
{
    /// <summary>Reason is one of: inside, is-root, outside, drive-relative, not-absolute, root-unresolved,
    /// ancestor-not-openable, unresolvable-link. ResolvedAncestor is the deepest part of the path that exists, as the
    /// operating system names it through an open handle; ResolvedPath is that plus the segments that do not exist yet.</summary>
    public sealed record ContainmentResult(bool Contained, string Reason, string? ResolvedPath, string? ResolvedRoot, string? ResolvedAncestor);

    /// <summary>Containment result across every materialized candidate form of a Listen slot.</summary>
    public sealed record SlotContainmentResult(bool Contained, string Reason, MaterializedSlot Materialized, ContainmentResult? Relative, ContainmentResult? Absolute);

    public static class Containment
    {
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern uint GetFinalPathNameByHandleW(IntPtr handle, StringBuilder path, uint size, uint flags);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern uint GetFullPathNameW(string name, uint size, StringBuilder buffer, IntPtr filePart);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr handle);

        static readonly IntPtr Invalid = new IntPtr(-1);
        const uint ShareAll = 0x7, OpenExisting = 3, BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        static readonly int[] NotFound = { 2, 3, 53, 67, 123, 161 };   // file / path / network path / network name not found, invalid name, bad path name

        // A handle that asks for no access at all (enough to ask for the final name), or the Windows error code.
        static IntPtr Open(string path, uint flags, out int error)
        {
            IntPtr h = CreateFileW(path, 0, ShareAll, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
            error = h == Invalid || h == IntPtr.Zero ? Marshal.GetLastWin32Error() : 0;
            return error == 0 ? h : Invalid;
        }

        // The final path of something that exists and can be opened, following links; else null with the error code.
        static string? Final(string path, out int error)
        {
            IntPtr h = Open(path, BackupSemantics, out error);
            if (h == Invalid) return null;
            try
            {
                uint size = 512;
                while (true)
                {
                    var sb = new StringBuilder((int)size);
                    uint n = GetFinalPathNameByHandleW(h, sb, size, 0);      // normalised name, DOS volume
                    if (n == 0) { error = Marshal.GetLastWin32Error(); return null; }
                    if (n < size) return sb.ToString();
                    size = n + 1;
                }
            }
            finally { CloseHandle(h); }
        }

        static string Strip(string p)
        {
            if (p.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + p.Substring(8);
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) return p.Substring(4);
            return p;
        }

        // The path made absolute and normalised lexically by Windows (".." collapsed, separators unified).
        static string? Full(string path)
        {
            uint size = 512;
            while (true)
            {
                var sb = new StringBuilder((int)size);
                uint n = GetFullPathNameW(path, size, sb, IntPtr.Zero);
                if (n == 0) return null;
                if (n < size) return sb.ToString();
                size = n + 1;
            }
        }

        static string? Kind(string path)
        {
            string p = path.Replace('/', '\\');
            if (Regex.IsMatch(p, @"^[A-Za-z]:(?!\\)")) return "drive-relative";
            if (Regex.IsMatch(p, @"^[A-Za-z]:\\") || Regex.IsMatch(p, @"^\\\\[^\\?.][^\\]*\\[^\\]+") || Regex.IsMatch(p, @"^\\\\\?\\([A-Za-z]:\\|UNC\\[^\\]+\\[^\\]+)")) return null;
            return "not-absolute";
        }

        static List<string> Segments(string p)
        {
            p = Strip(p).TrimEnd('\\');
            if (p.StartsWith(@"\\", StringComparison.Ordinal))
            {
                string[] parts = p.Substring(2).Split('\\');
                var unc = new List<string> { @"\\" + parts[0] + @"\" + parts[1] };
                unc.AddRange(parts.Skip(2));
                return unc;
            }
            return p.Split('\\').ToList();
        }

        public static ContainmentResult IsContained(string path, string root)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (root == null) throw new ArgumentNullException(nameof(root));
            foreach (string p in new[] { path, root })
            {
                string? k = Kind(p);
                if (k != null) return new ContainmentResult(false, k, null, null, null);
            }
            string? resolvedRoot = Final(root.Replace('/', '\\'), out _);
            if (resolvedRoot == null) return new ContainmentResult(false, "root-unresolved", null, null, null);
            resolvedRoot = Strip(resolvedRoot);

            string? full = path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path.Replace('/', '\\') : Full(path.Replace('/', '\\'));
            if (full == null) return new ContainmentResult(false, "not-absolute", null, resolvedRoot, null);
            string current = full.TrimEnd('\\').Length > 2 ? full.TrimEnd('\\') : full;
            var missing = new List<string>();
            string? final;
            while (true)
            {
                final = Final(current, out _);
                if (final != null) break;
                // it could not be opened by following links: does the name itself exist?
                IntPtr h = Open(current, BackupSemantics | OpenReparsePoint, out int err2);
                if (h != Invalid)
                {
                    CloseHandle(h);
                    return new ContainmentResult(false, "unresolvable-link", null, resolvedRoot, null);       // a link that leads nowhere we can see
                }
                if (Array.IndexOf(NotFound, err2) < 0) return new ContainmentResult(false, "ancestor-not-openable", null, resolvedRoot, null);   // it exists and refuses
                string trimmed = current.TrimEnd('\\');
                int cut = trimmed.LastIndexOf('\\');
                bool uncRoot = current.StartsWith(@"\\", StringComparison.Ordinal) && current.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length <= 2;
                if (cut <= 0 || trimmed.EndsWith(":", StringComparison.Ordinal) || uncRoot)
                    return new ContainmentResult(false, "ancestor-not-openable", null, resolvedRoot, null);   // not even the volume can be opened
                missing.Insert(0, current.Substring(cut + 1));
                current = cut > 2 || current.StartsWith(@"\\", StringComparison.Ordinal) ? current.Substring(0, cut) : current.Substring(0, cut + 1);
            }
            string ancestor = Strip(final);
            string resolved = missing.Count > 0 ? ancestor.TrimEnd('\\') + string.Concat(missing.Select(m => @"\" + m)) : ancestor;
            // Names are compared as the operating system reported them through the handles, exactly: lower-casing them
            // would take `trusted` for `Trusted` where a folder is case-sensitive and both exist. Only the volume (a drive
            // letter, or a server and share) is compared without regard to case. A segment that does not exist yet is
            // compared as given: it cannot lie on the way to the root, because the root exists and would have been the
            // resolved ancestor.
            var a = Segments(resolved).ToList();
            var b = Segments(resolvedRoot).ToList();
            a[0] = a[0].ToLowerInvariant();
            b[0] = b[0].ToLowerInvariant();
            if (a.SequenceEqual(b)) return new ContainmentResult(true, "is-root", resolved, resolvedRoot, ancestor);
            if (a.Count > b.Count && a.Take(b.Count).SequenceEqual(b)) return new ContainmentResult(true, "inside", resolved, resolvedRoot, ancestor);
            return new ContainmentResult(false, "outside", resolved, resolvedRoot, ancestor);
        }

        static int FailureRank(string reason) => reason switch
        {
            "drive-relative" => 0,
            "not-absolute" => 0,
            "unresolvable-link" => 1,
            "ancestor-not-openable" => 2,
            "outside" => 3,
            "root-unresolved" => 4,
            _ => 5,
        };

        static ContainmentResult CheckAgainstRoots(string path, IReadOnlyList<string> roots)
        {
            ContainmentResult? bestFailure = null;
            int bestRank = 99;
            foreach (string root in roots)
            {
                ContainmentResult res = IsContained(path, root);
                if (res.Contained) return res;
                int rank = FailureRank(res.Reason);
                if (bestFailure == null || rank < bestRank)
                {
                    bestFailure = res;
                    bestRank = rank;
                }
            }
            return bestFailure!;
        }

        /// <summary>Evaluate containment for every materialized candidate form of a Listen slot against trusted roots.
        /// Missing N1 relative paths are checked via <see cref="IsContained"/> (deepest existing ancestor). If <paramref name="slot"/>
        /// has a relative form and <paramref name="context"/> is inner-document or no-path, fails closed with
        /// <c>relative-unmaterializable</c>. Every non-null materialized form must be contained.</summary>
        public static SlotContainmentResult CheckSlot(ListenSlot slot, PredictionContext context, IReadOnlyList<string> roots)
        {
            if (slot == null) throw new ArgumentNullException(nameof(slot));
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (roots == null) throw new ArgumentNullException(nameof(roots));
            MaterializedSlot materialized = ProviderPrediction.Materialize(slot, context);
            if (slot.Relative != null && (materialized.Context == "inner-document" || materialized.Context == "no-path"))
            {
                ContainmentResult? absPartial = materialized.Absolute != null && roots.Count > 0
                    ? CheckAgainstRoots(materialized.Absolute, roots)
                    : null;
                return new SlotContainmentResult(false, "relative-unmaterializable", materialized, null, absPartial);
            }
            if (materialized.Relative == null && materialized.Absolute == null)
                return new SlotContainmentResult(true, "no-paths", materialized, null, null);
            if (roots.Count == 0)
                return new SlotContainmentResult(false, "no-trusted-roots", materialized, null, null);

            ContainmentResult? relRes = materialized.Relative != null ? CheckAgainstRoots(materialized.Relative, roots) : null;
            ContainmentResult? absRes = materialized.Absolute != null ? CheckAgainstRoots(materialized.Absolute, roots) : null;
            if (relRes != null && !relRes.Contained)
                return new SlotContainmentResult(false, relRes.Reason, materialized, relRes, absRes);
            if (absRes != null && !absRes.Contained)
                return new SlotContainmentResult(false, absRes.Reason, materialized, relRes, absRes);
            return new SlotContainmentResult(true, "contained", materialized, relRes, absRes);
        }
    }
}
