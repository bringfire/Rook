using System;
using System.IO;
using System.Security;

namespace Rook.Gh2.Reader.Cli
{
    /// <summary>
    /// The command line of contract/cli.md:
    /// <c>inspect &lt;file&gt; --table &lt;table&gt; --limits &lt;limits&gt;</c> and <c>tree &lt;file&gt; --limits &lt;limits&gt;</c>.
    /// Exit 0: the file was read (the canonical JSON on stdout). Exit 3: it was read and refused (the refusal on stdout).
    /// Exit 2: the command could not run (one line on stderr, nothing on stdout).
    /// </summary>
    internal static class CliProgram
    {
        private const int ExitRead = 0;
        private const int ExitCannotRun = 2;
        private const int ExitRefused = 3;

        private static int Main(string[] args)
        {
            using Stream stdout = Console.OpenStandardOutput();
            int exit = Run(args, stdout, Console.Error);
            stdout.Flush();
            return exit;
        }

        internal static int Run(string[] args, Stream stdout, TextWriter stderr)
        {
            string mode;
            string filePath;
            string? tablePath;
            string limitsPath;
            if (args.Length == 6 && (args[0] == "inspect" || args[0] == "topology") && args[2] == "--table" && args[4] == "--limits")
            {
                mode = args[0];
                filePath = args[1];
                tablePath = args[3];
                limitsPath = args[5];
            }
            else if (args.Length == 4 && args[0] == "tree" && args[2] == "--limits")
            {
                mode = "tree";
                filePath = args[1];
                tablePath = null;
                limitsPath = args[3];
            }
            else
            {
                return CannotRun(stderr, "wrong arguments: inspect <file> --table <table.json> --limits <limits.json> | topology <file> --table <table.json> --limits <limits.json> | tree <file> --limits <limits.json>");
            }

            Limits limits;
            try
            {
                limits = Limits.Parse(File.ReadAllBytes(limitsPath));
            }
            catch (ContractFileException)
            {
                return CannotRun(stderr, "the limits file is not valid");
            }
            catch (Exception e) when (IsFileAccessFailure(e))
            {
                return CannotRun(stderr, "the limits file is missing or cannot be read");
            }

            ExaminedTypesTable? table = null;
            if (tablePath != null)
            {
                try
                {
                    table = ExaminedTypesTable.Parse(File.ReadAllBytes(tablePath));
                }
                catch (ContractFileException)
                {
                    return CannotRun(stderr, "the table file is not valid");
                }
                catch (Exception e) when (IsFileAccessFailure(e))
                {
                    return CannotRun(stderr, "the table file is missing or cannot be read");
                }
            }

            FileStream stream;
            try
            {
                stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            }
            catch (Exception e) when (IsFileAccessFailure(e))
            {
                return CannotRun(stderr, "the file cannot be opened");
            }

            try
            {
                Refusal? refusal;
                using (stream)
                {
                    // The result goes to stdout as it is produced; nothing is written before every check has passed.
                    refusal = mode == "topology"
                        ? GhzReader.WriteTopologyTo(stream, table!, limits, stdout)
                        : GhzReader.WriteTo(stream, table, limits, stdout);
                }
                if (refusal == null) return ExitRead;
                byte[] refused = refusal.ToCanonicalJson();
                stdout.Write(refused, 0, refused.Length);
                return ExitRefused;
            }
            catch (IOException)
            {
                // The disk or the pipe failed, not the file's bytes: the command could not run.
                return CannotRun(stderr, "the file could not be read to its end, or the output could not be written");
            }
        }

        private static bool IsFileAccessFailure(Exception e) =>
            e is IOException || e is UnauthorizedAccessException || e is ArgumentException || e is NotSupportedException || e is SecurityException;

        private static int CannotRun(TextWriter stderr, string line)
        {
            stderr.Write(line + "\n");
            return ExitCannotRun;
        }
    }
}
