using System;
using System.IO;
using System.Text;
using System.Text.Json;
using Rook.Gh2.Reader.Cli;
using Xunit;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>contract/cli.md: the two commands, the three exit codes, and what is printed where.</summary>
    public class CliTests : IDisposable
    {
        private readonly string _dir;

        public CliTests()
        {
            // Under the test project's own output folder: the tests write nothing outside gh2/reader-cs.
            _dir = Path.Combine(AppContext.BaseDirectory, "cli-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private string Write(string name, byte[] bytes)
        {
            string path = Path.Combine(_dir, name);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        private static (int Exit, byte[] Out, string Err) Run(params string[] args)
        {
            var stdout = new MemoryStream();
            var stderr = new StringWriter();
            int exit = CliProgram.Run(args, stdout, stderr);
            return (exit, stdout.ToArray(), stderr.ToString());
        }

        private string LimitsFile() => Write("limits.json", Encoding.UTF8.GetBytes(TestLimits.Json(TestLimits.DefaultValues(), "2")));
        private string TableFile() => Write("table.json", Encoding.UTF8.GetBytes(Ghz.TableJson));

        [Fact]
        public void Inspect_of_a_file_that_is_read_exits_0_and_prints_the_result_only()
        {
            byte[] file = Ghz.File(Ghz.Document());
            (int exit, byte[] stdout, string stderr) = Run("inspect", Write("a.ghz", file), "--table", TableFile(), "--limits", LimitsFile());
            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, stderr);
            Assert.Equal(Hex.Of(Ghz.Inspect(file).CanonicalJson!), Hex.Of(stdout));
            Assert.NotEqual((byte)'\n', stdout[stdout.Length - 1]);
            Assert.Equal((byte)'{', stdout[0]);
        }

        [Fact]
        public void Tree_of_a_file_that_is_read_exits_0()
        {
            byte[] file = Ghz.File(Ghz.Document());
            (int exit, byte[] stdout, string stderr) = Run("tree", Write("a.ghz", file), "--limits", LimitsFile());
            Assert.Equal(0, exit);
            Assert.Equal(string.Empty, stderr);
            Assert.Equal(Hex.Of(Ghz.Tree(file).CanonicalJson!), Hex.Of(stdout));
        }

        [Fact]
        public void A_refusal_exits_3_and_prints_the_refusal_only()
        {
            (int exit, byte[] stdout, string stderr) = Run("inspect", Write("a.ghz", Encoding.ASCII.GetBytes("a text file")), "--table", TableFile(), "--limits", LimitsFile());
            Assert.Equal(3, exit);
            Assert.Equal(string.Empty, stderr);
            Assert.Equal("{\"refused\":{\"cause\":\"no zip end record was found\",\"code\":\"not_a_zip\"}}", Encoding.UTF8.GetString(stdout));

            (exit, stdout, stderr) = Run("tree", Write("b.ghz", new byte[0]), "--limits", LimitsFile());
            Assert.Equal(3, exit);
            Assert.Equal(string.Empty, stderr);
            Assert.Equal("{\"refused\":{\"cause\":\"no zip end record was found\",\"code\":\"not_a_zip\"}}", Encoding.UTF8.GetString(stdout));
        }

        [Fact]
        public void The_output_does_not_depend_on_the_name_or_place_of_the_file()
        {
            byte[] file = Ghz.File(Ghz.Document());
            Directory.CreateDirectory(Path.Combine(_dir, "sub dir"));
            (int exitA, byte[] outA, _) = Run("inspect", Write("a.ghz", file), "--table", TableFile(), "--limits", LimitsFile());
            (int exitB, byte[] outB, _) = Run("inspect", Write(Path.Combine("sub dir", "other name.bin"), file), "--table", TableFile(), "--limits", LimitsFile());
            Assert.Equal(exitA, exitB);
            Assert.Equal(Hex.Of(outA), Hex.Of(outB));
        }

        [Fact]
        public void Wrong_arguments_exit_2_with_one_line_on_stderr_and_nothing_on_stdout()
        {
            string file = Write("a.ghz", Ghz.File(Ghz.Document()));
            string table = TableFile();
            string limits = LimitsFile();
            string[][] wrong =
            {
                new string[0],
                new[] { "inspect" },
                new[] { "inspect", file },
                new[] { "inspect", file, "--table", table },
                new[] { "inspect", file, "--limits", limits },
                new[] { "inspect", file, "--limits", limits, "--table", table },
                new[] { "inspect", file, "--table", table, "--limits", limits, "extra" },
                new[] { "tree", file },
                new[] { "tree", file, "--table", table, "--limits", limits },
                new[] { "tree", file, "--limits" },
                new[] { "list", file, "--limits", limits },
                new[] { "INSPECT", file, "--table", table, "--limits", limits },
            };
            foreach (string[] args in wrong)
            {
                (int exit, byte[] stdout, string stderr) = Run(args);
                Assert.Equal(2, exit);
                Assert.Empty(stdout);
                Assert.Equal(1, stderr.Split('\n').Length - 1);
                Assert.EndsWith("\n", stderr);
            }
        }

        [Fact]
        public void Files_that_are_missing_or_not_valid_exit_2()
        {
            string file = Write("a.ghz", Ghz.File(Ghz.Document()));
            string table = TableFile();
            string limits = LimitsFile();
            string missing = Path.Combine(_dir, "missing.json");
            string notJson = Write("bad.json", Encoding.ASCII.GetBytes("{"));
            string wrongShape = Write("shape.json", Encoding.ASCII.GetBytes("{\"revision\":\"1\"}"));
            string[][] wrong =
            {
                new[] { "inspect", Path.Combine(_dir, "missing.ghz"), "--table", table, "--limits", limits },
                new[] { "inspect", _dir, "--table", table, "--limits", limits },
                new[] { "inspect", file, "--table", missing, "--limits", limits },
                new[] { "inspect", file, "--table", notJson, "--limits", limits },
                new[] { "inspect", file, "--table", wrongShape, "--limits", limits },
                new[] { "inspect", file, "--table", table, "--limits", missing },
                new[] { "inspect", file, "--table", table, "--limits", notJson },
                new[] { "inspect", file, "--table", table, "--limits", wrongShape },
                new[] { "tree", Path.Combine(_dir, "missing.ghz"), "--limits", limits },
                new[] { "tree", file, "--limits", missing },
                new[] { "tree", file, "--limits", wrongShape },
            };
            foreach (string[] args in wrong)
            {
                (int exit, byte[] stdout, string stderr) = Run(args);
                Assert.Equal(2, exit);
                Assert.Empty(stdout);
                Assert.Equal(1, stderr.Split('\n').Length - 1);
            }
        }

        [BundleFact]
        public void Bundle_fixture_through_the_command_line_gives_the_expected_bytes_and_exit_codes()
        {
            string table = Bundle.PathOf("contract/examined-types-table.json");
            string limits = Bundle.PathOf("contract/limits.json");
            int read = 0, refused = 0;
            foreach (JsonElement entry in Bundle.Index.GetProperty("fixtures").EnumerateArray())
            {
                bool isRead = entry.GetProperty("disposition").GetString() == "read";
                if (isRead && read >= 12) continue;
                if (!isRead && refused >= 4) continue;
                (int exit, byte[] stdout, string stderr) = Run("inspect", Bundle.PathOf(entry.GetProperty("file").GetString()!), "--table", table, "--limits", limits);
                Assert.Equal(isRead ? 0 : 3, exit);
                Assert.Equal(string.Empty, stderr);
                Assert.Equal(Hex.Of(Bundle.Read(entry.GetProperty("expected").GetString()!)), Hex.Of(stdout));
                if (isRead) read++; else refused++;
            }
            Assert.Equal(12, read);
            Assert.Equal(4, refused);
        }
    }
}
