// Tests of Containment.IsContained (Windows). They build their own small trees under a temporary folder from
// gh2/contracts/containment-cases.json and need no other fixture.
//
// The independent answers they compare with:
//   - where a path really is: every file a case creates holds its own real location as text, so reading the file THROUGH
//     the given path says which real file was reached, without asking IsContained;
//   - for a missing leaf: after the answer, a sentinel file is created at the given path and the candidate real folders
//     are listed directly to see which one received it.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using Rook.Gh2.Support;
using Xunit;

namespace Rook.Gh2.Support.Tests
{
    public class ContainmentTests
    {
        static JsonDocument Spec()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "contracts", "containment-cases.json"))) dir = dir.Parent;
            Assert.True(dir != null, "gh2/contracts/containment-cases.json was not found above the test folder");
            return JsonDocument.Parse(File.ReadAllText(Path.Combine(dir!.FullName, "contracts", "containment-cases.json")));
        }

        public static IEnumerable<object[]> TreeCaseIds() => Spec().RootElement.GetProperty("cases").EnumerateArray().Select(c => new object[] { c.GetProperty("id").GetString()! }).ToList();
        public static IEnumerable<object[]> LiteralCaseIds() => Spec().RootElement.GetProperty("literal_cases").EnumerateArray().Select(c => new object[] { c.GetProperty("id").GetString()! }).ToList();

        static string Real(string b, string rel) => rel.Length == 0 ? b : Path.Combine(new[] { b }.Concat(rel.Split('/')).ToArray());
        static string Given(string b, string rel, string prefix) => prefix + b + "\\" + rel.Replace('/', '\\');

        static void Junction(string at, string to)
        {
            var p = Process.Start(new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + at + "\" \"" + to + "\"") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
            p.WaitForExit();
            Assert.True(p.ExitCode == 0, "mklink /J failed: " + p.StandardError.ReadToEnd());
        }

        static void Build(string b, JsonElement steps)
        {
            foreach (var s in steps.EnumerateArray())
            {
                if (s.TryGetProperty("dir", out var d)) Directory.CreateDirectory(Real(b, d.GetString()!));
                else if (s.TryGetProperty("file", out var f))
                {
                    string p = Real(b, f.GetString()!);
                    Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                    File.WriteAllText(p, f.GetString()!);                 // its own real location, relative to the base
                }
                else if (s.TryGetProperty("junction", out var j)) Junction(Real(b, j.GetProperty("at").GetString()!), Real(b, j.GetProperty("to").GetString()!));
                else if (s.TryGetProperty("remove", out var r)) Directory.Delete(Real(b, r.GetString()!), true);
                else throw new InvalidOperationException("unknown build step");
            }
        }

        static bool Same(string? a, string b) => a != null && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        static void AssertExpect(ContainmentResult got, JsonElement expect, string b, string id)
        {
            Assert.True(expect.GetProperty("contained").GetBoolean() == got.Contained, id + ": contained");
            Assert.Equal(expect.GetProperty("reason").GetString(), got.Reason);
            foreach (var (key, value) in new[] { ("resolved_path", got.ResolvedPath), ("resolved_ancestor", got.ResolvedAncestor) })
            {
                var e = expect.GetProperty(key);
                if (e.ValueKind == JsonValueKind.Null) { Assert.True(value == null, id + ": " + key + " should be null"); continue; }
                string want = Real(b, e.GetString()!);
                Assert.True(Same(value, want), id + ": " + key + " is " + value + ", the case says " + want);
                Assert.Equal(e.GetString()!.Split('/'), value!.Substring(b.Length).TrimStart('\\').Split('\\'));   // the real spelling of each segment
            }
            if (expect.TryGetProperty("resolved_root", out var rr)) Assert.True(Same(got.ResolvedRoot, Real(b, rr.GetString()!)), id + ": resolved_root");
        }

        static string NewBase()
        {
            string d = Path.Combine(Path.GetTempPath(), "rook-contain-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(d);
            // the temp folder as the operating system names it (no short names, no links)
            return new DirectoryInfo(d).FullName.TrimEnd('\\');
        }

        static void Cleanup(string b)
        {
            // remove junctions first so that nothing outside the folder is ever touched through one
            try
            {
                foreach (string d in Directory.EnumerateDirectories(b, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }).OrderByDescending(x => x.Length).ToList())
                    if ((File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0) Directory.Delete(d, false);
                Directory.Delete(b, true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        [Theory]
        [MemberData(nameof(TreeCaseIds))]
        public void Tree_case(string id)
        {
            using var spec = Spec();
            var c = spec.RootElement.GetProperty("cases").EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);
            string b = NewBase();
            try
            {
                Build(b, c.GetProperty("build"));
                string path = Given(b, c.GetProperty("path").GetString()!, c.TryGetProperty("path_prefix", out var pp) ? pp.GetString()! : "");
                string root = Given(b, c.GetProperty("root").GetString()!, c.TryGetProperty("root_prefix", out var rp) ? rp.GetString()! : "");
                var expect = c.GetProperty("expect");
                var got = Containment.IsContained(path, root);
                AssertExpect(got, expect, b, id);

                // independent answer 1: an existing file says where it really is
                if (expect.GetProperty("resolved_path").ValueKind != JsonValueKind.Null && File.Exists(path))
                    Assert.Equal(expect.GetProperty("resolved_path").GetString(), File.ReadAllText(path));

                // independent answer 2: for a missing leaf, create a sentinel there and see which real folder received it
                if (c.TryGetProperty("sentinel", out var sentinel))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    File.WriteAllText(path, "sentinel");
                    string leaf = Path.GetFileName(path);
                    var candidates = sentinel.GetProperty("candidates").EnumerateArray().Select(x => x.GetString()!).ToList();
                    var received = candidates.Where(x => File.Exists(Path.Combine(Real(b, x), leaf))).ToList();
                    Assert.Equal(new[] { candidates[0] }, received);
                    Assert.True(Same(Path.GetDirectoryName(got.ResolvedPath!), Real(b, received[0])), "resolved_path is not where the sentinel landed");
                }

                if (c.TryGetProperty("then", out var then))
                {
                    Build(b, then);
                    var again = Containment.IsContained(path, root);
                    AssertExpect(again, c.GetProperty("expect_after"), b, id + " (after the swap)");
                    Assert.Equal(c.GetProperty("expect_after").GetProperty("resolved_path").GetString(), File.ReadAllText(path));
                }
            }
            finally { Cleanup(b); }
        }

        static bool SystemVolumeInformationRefuses()
        {
            try { Directory.GetFileSystemEntries(@"C:\System Volume Information"); return false; }
            catch (UnauthorizedAccessException) { return true; }
            catch (IOException) { return false; }
        }

        [Theory]
        [MemberData(nameof(LiteralCaseIds))]
        public void Literal_case(string id)
        {
            using var spec = Spec();
            var c = spec.RootElement.GetProperty("literal_cases").EnumerateArray().Single(x => x.GetProperty("id").GetString() == id);
            // Where the machine cannot make the case, it is not run. xunit 2 has no runtime skip: the two cases that need
            // the machine's state return early, and The_two_ancestor_cases_differ says in its name what was covered.
            if (id == "ancestor-exists-but-cannot-be-opened" && !SystemVolumeInformationRefuses()) return;
            if (id == "ancestor-absent-not-refused" && Directory.Exists(@"C:\rook-no-such-folder-9f3a")) return;
            var got = Containment.IsContained(c.GetProperty("path").GetString()!, c.GetProperty("root").GetString()!);
            Assert.True(c.GetProperty("expect").GetProperty("contained").GetBoolean() == got.Contained, id + ": contained");
            Assert.Equal(c.GetProperty("expect").GetProperty("reason").GetString(), got.Reason);
        }

        [Fact]
        public void In_a_case_sensitive_folder_a_name_in_another_case_does_not_exist()
        {
            // Step 4. Where the machine cannot mark a folder case-sensitive this fails with that message rather than passing
            // silently (xunit 2 has no runtime skip); the report then lists case-sensitive folders as not covered.
            string b = NewBase();
            try
            {
                string root = Path.Combine(b, "root");
                Directory.CreateDirectory(root);
                var p = Process.Start(new ProcessStartInfo("fsutil.exe", "file setCaseSensitiveInfo \"" + root + "\" enable") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
                p.WaitForExit();
                Assert.True(p.ExitCode == 0, "case-sensitive folders cannot be set on this machine: " + p.StandardOutput.ReadToEnd());
                Directory.CreateDirectory(Path.Combine(root, "Sub"));
                File.WriteAllText(Path.Combine(root, "Sub", "f.txt"), "x");
                var hit = Containment.IsContained(Path.Combine(root, "Sub", "f.txt"), root);
                var miss = Containment.IsContained(Path.Combine(root, "sub", "f.txt"), root);
                Assert.True(hit.Contained);
                Assert.True(Same(hit.ResolvedAncestor, Path.Combine(root, "Sub", "f.txt")));
                Assert.True(miss.Contained);
                Assert.True(Same(miss.ResolvedAncestor, root), "in a case-sensitive folder `sub` does not exist: the ancestor is the root, got " + miss.ResolvedAncestor);
            }
            finally { Cleanup(b); }
        }

        [Fact]
        public void Two_folders_that_differ_only_by_case_are_two_folders()
        {
            // In a case-sensitive folder `Trusted` and `trusted` are different folders. Trusting one must not admit the
            // other. The file reached through each path says which real folder it is in.
            string b = NewBase();
            try
            {
                string parent = Path.Combine(b, "parent");
                Directory.CreateDirectory(parent);
                var p = Process.Start(new ProcessStartInfo("fsutil.exe", "file setCaseSensitiveInfo \"" + parent + "\" enable") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
                p.WaitForExit();
                Assert.True(p.ExitCode == 0, "case-sensitive folders cannot be set on this machine: " + p.StandardOutput.ReadToEnd());
                foreach (string name in new[] { "Trusted", "trusted" })
                {
                    Directory.CreateDirectory(Path.Combine(parent, name));
                    File.WriteAllText(Path.Combine(parent, name, "f.txt"), name);
                }
                Assert.Equal(2, Directory.GetDirectories(parent).Length);
                string root = Path.Combine(parent, "Trusted");
                var inside = Containment.IsContained(Path.Combine(parent, "Trusted", "f.txt"), root);
                var other = Containment.IsContained(Path.Combine(parent, "trusted", "f.txt"), root);
                var otherNew = Containment.IsContained(Path.Combine(parent, "trusted", "new.txt"), root);
                Assert.Equal("trusted", File.ReadAllText(Path.Combine(parent, "trusted", "f.txt")));
                Assert.True(inside.Contained);
                Assert.Equal("inside", inside.Reason);
                Assert.False(other.Contained, "a folder that differs only by case was taken for the trusted one");
                Assert.Equal("outside", other.Reason);
                Assert.False(otherNew.Contained);
                Assert.Equal("outside", otherNew.Reason);
            }
            finally { Cleanup(b); }
        }

        [Fact]
        public void The_two_ancestor_cases_differ_an_ancestor_that_refuses_is_not_treated_as_absent()
        {
            Assert.True(SystemVolumeInformationRefuses(), "this user can open C:\\System Volume Information, or it does not exist: the case cannot be made on this machine");
            var refused = Containment.IsContained(@"C:\System Volume Information\rook-test\f.txt", @"C:\");
            var absent = Containment.IsContained(@"C:\rook-no-such-folder-9f3a\f.txt", @"C:\");
            Assert.False(refused.Contained);
            Assert.Equal("ancestor-not-openable", refused.Reason);
            Assert.Null(refused.ResolvedAncestor);
            Assert.True(absent.Contained);
            Assert.Equal("inside", absent.Reason);
            Assert.True(Same(absent.ResolvedAncestor, @"C:\"));
        }

        [Fact]
        public void CheckSlot_handles_n1_missing_relative_escaping_relative_and_unmaterializable_contexts()
        {
            string b = NewBase();
            try
            {
                string trusted = Path.Combine(b, "trusted");
                string untrusted = Path.Combine(b, "untrusted");
                string docDir = Path.Combine(trusted, "models");
                Directory.CreateDirectory(docDir);
                Directory.CreateDirectory(untrusted);

                var relInside = new StoredPath(new[] { ".", "missing_sub" }, "p", ".ghz");
                var got = Containment.CheckSlot(new ListenSlot(null, relInside), PredictionContext.File(docDir), new[] { trusted });
                Assert.True(got.Contained);
                Assert.Equal("contained", got.Reason);
                Assert.Equal(Path.Combine(docDir, "missing_sub", "p.ghz"), got.Materialized.Relative);
                Assert.True(got.Relative!.Contained);

                var relEscape = new StoredPath(new[] { "..", "..", "untrusted" }, "evil", ".ghz");
                var absInside = new StoredPath(trusted.Split('\\'), "good", ".ghz");
                var gotEscape = Containment.CheckSlot(new ListenSlot(absInside, relEscape), PredictionContext.File(docDir), new[] { trusted });
                Assert.False(gotEscape.Contained);
                Assert.Equal("outside", gotEscape.Reason);
                Assert.False(gotEscape.Relative!.Contained);
                Assert.True(gotEscape.Absolute!.Contained);

                foreach (var ctx in new[] { PredictionContext.InnerDocument, PredictionContext.NoPath })
                {
                    var failClosed = Containment.CheckSlot(new ListenSlot(absInside, relInside), ctx, new[] { trusted });
                    Assert.False(failClosed.Contained);
                    Assert.Equal("relative-unmaterializable", failClosed.Reason);
                }

                var empty = Containment.CheckSlot(new ListenSlot(null, null), PredictionContext.File(docDir), new[] { trusted });
                Assert.True(empty.Contained);
                Assert.Equal("no-paths", empty.Reason);

                var noRoots = Containment.CheckSlot(new ListenSlot(null, relInside), PredictionContext.File(docDir), Array.Empty<string>());
                Assert.False(noRoots.Contained);
                Assert.Equal("no-trusted-roots", noRoots.Reason);

                string trusted2 = Path.Combine(b, "trusted2");
                Directory.CreateDirectory(trusted2);
                var absOther = new StoredPath(trusted2.Split('\\'), "good2", ".ghz");
                var twoRoots = Containment.CheckSlot(new ListenSlot(absOther, relInside), PredictionContext.File(docDir), new[] { trusted, trusted2 });
                Assert.True(twoRoots.Contained);
                Assert.Equal("contained", twoRoots.Reason);

                string missingRoot = Path.Combine(b, "no_such_root");
                var rA = Containment.CheckSlot(new ListenSlot(null, relEscape), PredictionContext.File(docDir), new[] { missingRoot, trusted });
                var rB = Containment.CheckSlot(new ListenSlot(null, relEscape), PredictionContext.File(docDir), new[] { trusted, missingRoot });
                Assert.Equal("outside", rA.Reason);
                Assert.Equal("outside", rB.Reason);
            }
            finally { Cleanup(b); }
        }
    }
}
