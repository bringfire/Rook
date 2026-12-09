using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace Rook.Gh2.Reader.Tests
{
    /// <summary>Runs only when ROOK_GH2_SCALE is 1: each case makes a file of up to 64 MiB and runs the command line on it.</summary>
    public sealed class ScaleFactAttribute : FactAttribute
    {
        public ScaleFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("ROOK_GH2_SCALE") != "1")
                Skip = "ROOK_GH2_SCALE is not 1: this test makes a file of up to 64 MiB and runs the command line on it under acceptance's ceilings.";
            else if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                Skip = "the memory ceiling is a Windows job object";
        }
    }

    /// <summary>
    /// The scale probe (contract/cli.md, "Bounded"): the command line, in a job with 268,435,456 bytes of memory,
    /// on files made to be the worst the default limits let through. Each run must end with a result or a refusal
    /// within 20 seconds and 33,554,432 bytes of output. The peaks are written to scale-report.txt beside the tests.
    /// </summary>
    public class ScaleTests
    {
        /// <summary>
        /// Acceptance's ceiling, 268,435,456 bytes. ROOK_GH2_SCALE_MEMORY sets a smaller one, to find out how far
        /// inside the ceiling the reader stays.
        /// </summary>
        private static readonly long MemoryCeiling =
            long.TryParse(Environment.GetEnvironmentVariable("ROOK_GH2_SCALE_MEMORY"), NumberStyles.None, CultureInfo.InvariantCulture, out long bytes) && bytes > 0 && bytes < 268435456
                ? bytes
                : 268435456;
        private const long OutputCeiling = 33554432;
        private const double SecondsCeiling = 20;
        private const int MiB = 1024 * 1024;
        private const int ArchiveLimit = 67108864;
        private const int EntryLimit = 67108864;
        private const long TotalLimit = 134217728;

        private readonly ITestOutputHelper _output;

        public ScaleTests(ITestOutputHelper output)
        {
            _output = output;
        }

        // ------------------------------------------------------------------ writing node trees quickly

        private sealed class Buf
        {
            public byte[] A;
            public int N;

            public Buf(int capacity)
            {
                A = new byte[capacity];
            }

            public void Byte(byte b) => A[N++] = b;

            public void Int(int v)
            {
                BitConverter.TryWriteBytes(A.AsSpan(N, 4), v);
                N += 4;
            }

            public void Length(int n)
            {
                uint u = (uint)n;
                while (u >= 0x80)
                {
                    A[N++] = (byte)(u | 0x80);
                    u >>= 7;
                }
                A[N++] = (byte)u;
            }

            public void Text(string ascii)
            {
                Length(ascii.Length);
                for (int i = 0; i < ascii.Length; i++) A[N++] = (byte)ascii[i];
            }

            public void Bytes(ReadOnlySpan<byte> bytes)
            {
                bytes.CopyTo(A.AsSpan(N));
                N += bytes.Length;
            }

            public void Node(string name, int index, int items, int children)
            {
                Byte(2);
                Text(name);
                Int(index);
                Byte(0);
                Int(items);
                Int(children);
            }

            public void Item(string name, int index, int code)
            {
                Text(name);
                Int(index);
                Int(code);
            }

            public void GuidItem(string name, Guid value)
            {
                Item(name, -1, 128);
                value.TryWriteBytes(A.AsSpan(N, 16));
                N += 16;
            }

            /// <summary>Bytes that deflate to somewhat under half their length: twelve values, evenly.</summary>
            public void Noise(int count, Random random, byte first)
            {
                Span<byte> span = A.AsSpan(N, count);
                random.NextBytes(span);
                for (int i = 0; i < span.Length; i++) span[i] = (byte)(first + span[i] % 12);
                N += count;
            }

            public byte[] ToArray() => A.AsSpan(0, N).ToArray();
        }

        private static readonly Guid PlainType = new Guid(Ghz.PlainType);

        private static Guid Serial(int a, int b = 0) => new Guid(a, 0, 0, 0, 0, 0, 0, (byte)(b >> 24), (byte)(b >> 16), (byte)(b >> 8), (byte)b);

        /// <summary>Document / Objects(No) with the head of blob 0 .. No-1 left to the caller.</summary>
        private static void DocumentHead(Buf b, int objects, int documentChildren = 1)
        {
            b.Node("Document", -1, 0, documentChildren);
            b.Node("Objects", -1, 1, objects);
            b.Item("No", -1, 4);
            b.Int(objects);
        }

        private static void PlainObjectHead(Buf b, int k, int children)
        {
            b.Node("blob", k, 0, 1);
            b.Node("obj", -1, 2, children);
            b.GuidItem("__ioid", PlainType);
            b.GuidItem("id", Serial(k + 1));
        }

        /// <summary>One object with a child that holds sixteen Byte arrays of 4,000,000 bytes: 64 MB that tree gives as hashes.</summary>
        private static byte[] DocumentOfByteArrays(Random random)
        {
            var b = new Buf(EntryLimit);
            DocumentHead(b, 1);
            PlainObjectHead(b, 0, 1);
            b.Node("pad", -1, 16, 0);
            for (int i = 0; i < 16; i++)
            {
                b.Item("b", i, -2);
                b.Int(4000000);
                b.Noise(4000000, random, 0);
            }
            return b.ToArray();
        }

        /// <summary>One object with a child that holds texts of 4 MiB, the longest a text may be.</summary>
        private static byte[] DocumentOfTexts(Random random, int texts)
        {
            var b = new Buf(EntryLimit);
            DocumentHead(b, 1);
            PlainObjectHead(b, 0, 1);
            b.Node("pad", -1, texts, 0);
            for (int i = 0; i < texts; i++)
            {
                b.Item("s", i, 16384);
                b.Length(4 * MiB);
                b.Noise(4 * MiB, random, (byte)'a');
            }
            return b.ToArray();
        }

        /// <summary>As many nodes as total_nodes allows: 99,999 objects of ten nodes each, and texts beside them.</summary>
        private static byte[] DocumentOfAMillionNodes(Random random)
        {
            const int objects = 99999;
            var b = new Buf(EntryLimit);
            DocumentHead(b, objects, documentChildren: 2);
            for (int k = 0; k < objects; k++)
            {
                PlainObjectHead(b, k, 8);
                for (int c = 0; c < 8; c++) b.Node("c", c, 0, 0);
            }
            b.Node("Pad", -1, 9, 0);
            for (int i = 0; i < 9; i++)
            {
                b.Item("s", i, 16384);
                b.Length(4 * MiB);
                b.Noise(4 * MiB, random, (byte)'a');
            }
            return b.ToArray();
        }

        /// <summary>249,999 objects that each carry an empty inner document: a million nodes, a quarter of a million stored documents.</summary>
        private static byte[] DocumentOfManyDocuments()
        {
            const int objects = 249999;
            var b = new Buf(EntryLimit);
            DocumentHead(b, objects);
            for (int k = 0; k < objects; k++)
            {
                b.Node("blob", k, 0, 1);
                b.Node("obj", -1, 3, 1);
                b.GuidItem("InnerDocumentHash", Serial(7, k));
                b.GuidItem("__ioid", PlainType);
                b.GuidItem("id", Serial(k + 1));
                b.Node("InnerDocument", -1, 0, 1);
                b.Node("Objects", -1, 1, 0);
                b.Item("No", -1, 4);
                b.Int(0);
            }
            return b.ToArray();
        }

        /// <summary>499,999 plain objects in the root document: a million nodes.</summary>
        private static byte[] DocumentOfManyObjects()
        {
            const int objects = 499999;
            var b = new Buf(EntryLimit);
            DocumentHead(b, objects);
            for (int k = 0; k < objects; k++) PlainObjectHead(b, k, 0);
            return b.ToArray();
        }

        /// <summary>One String array of 65 texts, fifteen of them 4 MiB of U+0001: its digest covers 360 MiB of canonical text.</summary>
        private static byte[] DocumentOfDigestedTexts()
        {
            var b = new Buf(EntryLimit);
            DocumentHead(b, 1);
            PlainObjectHead(b, 0, 1);
            b.Node("pad", -1, 1, 0);
            b.Item("s", -1, -16384);
            b.Int(65);
            for (int i = 0; i < 65; i++)
            {
                int length = i < 15 ? 4 * MiB : 0;
                b.Length(length);
                b.A.AsSpan(b.N, length).Fill(1);
                b.N += length;
            }
            return b.ToArray();
        }

        /// <summary>One plug-in with 4,000,000 object ids.</summary>
        private static byte[] RequirementsOfObjects(Random random)
        {
            var b = new Buf(EntryLimit);
            b.Node("Requirements", -1, 1, 1);
            b.Item("count", -1, 4);
            b.Int(1);
            b.Node("plugin", 0, 5, 0);
            b.Item("core", -1, 1);
            b.Byte(1);
            b.GuidItem("id", Serial(9));
            b.Item("name", -1, 16384);
            b.Text("p");
            b.Item("objects", -1, -128);
            b.Int(4000000);
            b.Noise(64000000, random, 0);
            b.Item("version", -1, 8192);
            for (int i = 0; i < 4; i++) b.Int(1);
            return b.ToArray();
        }

        /// <summary>Plug-ins whose names are 4 MiB each.</summary>
        private static byte[] RequirementsOfNames(Random random, int plugins)
        {
            var b = new Buf(EntryLimit);
            b.Node("Requirements", -1, 1, plugins);
            b.Item("count", -1, 4);
            b.Int(plugins);
            for (int k = 0; k < plugins; k++)
            {
                b.Node("plugin", k, 5, 0);
                b.Item("core", -1, 1);
                b.Byte(0);
                b.GuidItem("id", Serial(9, k));
                b.Item("name", -1, 16384);
                b.Length(4 * MiB);
                b.Noise(4 * MiB, random, (byte)'a');
                b.Item("objects", -1, -128);
                b.Int(0);
                b.Item("version", -1, 8192);
                for (int i = 0; i < 4; i++) b.Int(1);
            }
            return b.ToArray();
        }

        /// <summary>Plugins.txt of the shortest lines there are, up to the largest an entry may be.</summary>
        private static byte[] PluginsOfShortLines(int bytes)
        {
            const int line = 45;
            int lines = bytes / line;
            byte[] text = new byte[lines * line];
            byte[] template = Encoding.ASCII.GetBytes("00000000-0000-0000-0000-000000000000 (1) \"a\"\n");
            Assert.Equal(line, template.Length);
            const string hex = "0123456789abcdef";
            for (int i = 0; i < lines; i++)
            {
                Span<byte> at = text.AsSpan(i * line, line);
                template.CopyTo(at);
                for (int d = 0; d < 8; d++) at[7 - d] = (byte)hex[(i >> (4 * d)) & 15];
            }
            return text;
        }

        private static byte[] Random(Random random, int count)
        {
            byte[] bytes = new byte[count];
            random.NextBytes(bytes);
            return bytes;
        }

        // ------------------------------------------------------------------ deflate streams that are slow to expand

        private sealed class Bits
        {
            private readonly byte[] _a;
            private long _bit;

            public Bits(int capacityBytes)
            {
                _a = new byte[capacityBytes];
            }

            public long BitLength => _bit;

            /// <summary>The low <paramref name="count"/> bits of <paramref name="value"/>, lowest first.</summary>
            public void Put(ulong value, int count)
            {
                while (count > 0)
                {
                    int shift = (int)(_bit & 7);
                    int take = Math.Min(8 - shift, count);
                    _a[_bit >> 3] |= (byte)((value & ((1UL << take) - 1)) << shift);
                    value >>= take;
                    count -= take;
                    _bit += take;
                }
            }

            /// <summary>A Huffman code: its highest bit first.</summary>
            public void Code(uint code, int length)
            {
                for (int i = length - 1; i >= 0; i--) Put((code >> i) & 1, 1);
            }

            public byte[] ToArray() => _a.AsSpan(0, (int)((_bit + 7) >> 3)).ToArray();
        }

        /// <summary>
        /// A deflate stream of dynamic blocks of 92 bits, each of which expands to one byte 00: the codes are
        /// literal 0 and end-of-block, one bit each.
        /// </summary>
        private static byte[] SlowStreamOfZeros(int blocks)
        {
            var bits = new Bits((int)((92L * blocks + 7) / 8) + 8);
            for (int n = 0; n < blocks; n++)
            {
                bits.Put(n == blocks - 1 ? 1u : 0u, 1);   // BFINAL
                bits.Put(2, 2);                            // dynamic codes
                bits.Put(0, 5);                            // 257 literal/length codes
                bits.Put(0, 5);                            // 1 distance code
                bits.Put(14, 4);                           // 18 code length codes: 16 17 18 0 8 7 9 6 10 5 11 4 12 3 13 2 14 1
                for (int i = 0; i < 18; i++) bits.Put(i == 2 || i == 17 ? 1u : 0u, 3);   // 18 and 1 have one bit: 1 is 0, 18 is 1
                bits.Code(0, 1);                           // literal 0: length 1
                bits.Code(1, 1);
                bits.Put(127, 7);                          // 138 zeros
                bits.Code(1, 1);
                bits.Put(106, 7);                          // 117 zeros
                bits.Code(0, 1);                           // 256: length 1
                bits.Code(0, 1);                           // the distance code: length 1
                bits.Code(0, 1);                           // literal 0
                bits.Code(1, 1);                           // end of block
            }
            Assert.Equal(92L * blocks, bits.BitLength);
            return bits.ToArray();
        }

        /// <summary>
        /// A deflate stream of dynamic blocks of 186 bits, each of which expands to one byte of <paramref name="data"/>:
        /// every literal but FE has a code of eight bits. The data holds no byte FE.
        /// </summary>
        private static byte[] SlowStreamOf(byte[] data)
        {
            var head = new Bits(64);
            head.Put(2, 2);
            head.Put(0, 5);
            head.Put(0, 5);
            head.Put(1, 4);                                // 5 code length codes: 16 17 18 0 8
            head.Put(1, 3);                                // 16: one bit (code 0)
            head.Put(0, 3);
            head.Put(0, 3);
            head.Put(2, 3);                                // 0: two bits (code 10)
            head.Put(2, 3);                                // 8: two bits (code 11)
            head.Code(3, 2);                               // literal 0: 8
            for (int i = 0; i < 42; i++)
            {
                head.Code(0, 1);                           // repeat the length before
                head.Put(3, 2);                            // six times
            }
            head.Code(3, 2);                               // literal 253: 8
            head.Code(2, 2);                               // literal 254: none
            head.Code(3, 2);                               // literal 255: 8
            head.Code(3, 2);                               // 256: 8
            head.Code(2, 2);                               // the distance code: none
            Assert.Equal(169, head.BitLength);
            byte[] headBytes = new byte[24];
            head.ToArray().CopyTo(headBytes, 0);
            ulong h0 = BitConverter.ToUInt64(headBytes, 0), h1 = BitConverter.ToUInt64(headBytes, 8), h2 = BitConverter.ToUInt64(headBytes, 16);

            var bits = new Bits((int)((186L * data.Length + 7) / 8) + 8);
            for (int n = 0; n < data.Length; n++)
            {
                bits.Put(n == data.Length - 1 ? 1u : 0u, 1);
                bits.Put(h0, 64);
                bits.Put(h1, 64);
                bits.Put(h2, 41);
                byte v = data[n];
                Assert.NotEqual(0xFE, v);
                bits.Code(v == 0xFF ? 254u : v, 8);
                bits.Code(255, 8);
            }
            Assert.Equal(186L * data.Length, bits.BitLength);
            return bits.ToArray();
        }

        private static byte[] Inflate(byte[] deflated)
        {
            using var source = new DeflateStream(new MemoryStream(deflated), CompressionMode.Decompress);
            var result = new MemoryStream();
            source.CopyTo(result);
            return result.ToArray();
        }

        [Fact]
        public void The_slow_streams_of_the_probe_are_deflate_streams()
        {
            Assert.Equal(new byte[1000], Inflate(SlowStreamOfZeros(1000)));
            byte[] data = new byte[2000];
            for (int i = 0; i < data.Length; i++) data[i] = (byte)(i % 256 == 0xFE ? 0xFF : i % 256);
            Assert.Equal(data, Inflate(SlowStreamOf(data)));
        }

        // ------------------------------------------------------------------ the job

        [StructLayout(LayoutKind.Sequential)]
        private struct BasicLimits
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public UIntPtr MinimumWorkingSetSize;
            public UIntPtr MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public UIntPtr Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ExtendedLimits
        {
            public BasicLimits Basic;
            public IoCounters Io;
            public UIntPtr ProcessMemoryLimit;
            public UIntPtr JobMemoryLimit;
            public UIntPtr PeakProcessMemoryUsed;
            public UIntPtr PeakJobMemoryUsed;
        }

        private const int JobObjectExtendedLimitInformation = 9;
        private const uint LimitJobMemory = 0x200;
        private const uint LimitKillOnJobClose = 0x2000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateJobObjectW(IntPtr attributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int infoClass, ref ExtendedLimits info, int length);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool QueryInformationJobObject(IntPtr job, int infoClass, out ExtendedLimits info, int length, IntPtr returnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        private sealed class RunResult
        {
            public int Exit;
            public long OutputBytes;
            public string OutputStart = string.Empty;
            public string Error = string.Empty;
            public double Seconds;
            public long PeakJobMemory;
        }

        /// <summary>
        /// Runs the command line in a job whose memory is limited as acceptance limits it. The reader is started by a
        /// command interpreter that is already in the job and waits for a line, so the reader is in the job from its
        /// first instruction.
        /// </summary>
        private static RunResult RunInJob(string directory, string arguments)
        {
            string exe = Path.Combine(AppContext.BaseDirectory, "Rook.Gh2.Reader.Cli.exe");
            Assert.True(File.Exists(exe), "the command line is not beside the tests: " + exe);
            string outPath = Path.Combine(directory, "out.bin");
            string errPath = Path.Combine(directory, "err.txt");
            if (File.Exists(outPath)) File.Delete(outPath);
            if (File.Exists(errPath)) File.Delete(errPath);

            IntPtr job = CreateJobObjectW(IntPtr.Zero, null);
            Assert.NotEqual(IntPtr.Zero, job);
            try
            {
                var limits = default(ExtendedLimits);
                limits.Basic.LimitFlags = LimitJobMemory | LimitKillOnJobClose;
                limits.JobMemoryLimit = new UIntPtr((ulong)MemoryCeiling);
                Assert.True(SetInformationJobObject(job, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimits>()),
                    "the job's limit could not be set: " + Marshal.GetLastWin32Error());

                var start = new ProcessStartInfo
                {
                    FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe",
                    Arguments = "/d /q /c \"set /p go= & \"" + exe + "\" " + arguments + " > \"" + outPath + "\" 2> \"" + errPath + "\"\"",
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    CreateNoWindow = true,
                };
                using Process shell = Process.Start(start)!;
                Assert.True(AssignProcessToJobObject(job, shell.Handle), "the shell could not be put in the job: " + Marshal.GetLastWin32Error());
                var watch = Stopwatch.StartNew();
                shell.StandardInput.WriteLine("go");
                shell.StandardInput.Close();
                bool ended = shell.WaitForExit(120000);
                watch.Stop();
                if (!ended) shell.Kill(entireProcessTree: true);
                Assert.True(ended, "the command did not end within two minutes: " + arguments);

                Assert.True(QueryInformationJobObject(job, JobObjectExtendedLimitInformation, out ExtendedLimits used, Marshal.SizeOf<ExtendedLimits>(), IntPtr.Zero),
                    "the job's peak could not be read: " + Marshal.GetLastWin32Error());
                var result = new RunResult
                {
                    Exit = shell.ExitCode,
                    Seconds = watch.Elapsed.TotalSeconds,
                    PeakJobMemory = (long)used.PeakJobMemoryUsed.ToUInt64(),
                    OutputBytes = new FileInfo(outPath).Length,
                    Error = File.Exists(errPath) ? File.ReadAllText(errPath) : string.Empty,
                };
                using (FileStream stdout = File.OpenRead(outPath))
                {
                    byte[] first = new byte[(int)Math.Min(300, stdout.Length)];
                    stdout.ReadExactly(first);
                    result.OutputStart = Encoding.UTF8.GetString(first);
                }
                return result;
            }
            finally
            {
                CloseHandle(job);
            }
        }

        private static readonly object ReportLock = new object();

        private void Probe(string name, Func<List<ZipEntrySpec>> build, string inspectExpected, string treeExpected) =>
            Probe(name, () => ZipBuilder.Build(build()), inspectExpected, treeExpected);

        private void Probe(string name, Func<byte[]> make, string inspectExpected, string treeExpected)
        {
            string directory = Path.Combine(AppContext.BaseDirectory, "scale-" + name);
            Directory.CreateDirectory(directory);
            try
            {
                byte[] file = make();
                Assert.True(file.Length <= ArchiveLimit, "the probe's file is longer than archive_bytes: " + file.Length);
                string path = Path.Combine(directory, "file.ghz");
                File.WriteAllBytes(path, file);
                int fileLength = file.Length;
                file = Array.Empty<byte>();
                string limits = Path.Combine(directory, "limits.json");
                File.WriteAllText(limits, TestLimits.Json(TestLimits.DefaultValues(), "2"));
                string table = Path.Combine(directory, "table.json");
                File.WriteAllText(table, Ghz.TableJson);

                var failures = new List<string>();
                foreach ((string command, string arguments, string expected) in new[]
                {
                    ("inspect", "inspect file.ghz --table table.json --limits limits.json", inspectExpected),
                    ("tree", "tree file.ghz --limits limits.json", treeExpected),
                })
                {
                    RunResult run = RunInJob(directory, arguments);
                    string outcome = run.Exit == 0 ? "read" : run.Exit == 3 ? RefusalOf(run.OutputStart) : "exit " + run.Exit;
                    string line = string.Format(CultureInfo.InvariantCulture,
                        "{0,-28} {1,-7} file {2,9}  peak {3,10} ({4,5:F1} MiB)  {5,5:F1} s  out {6,9}  {7}{8}",
                        name, command, fileLength, run.PeakJobMemory, run.PeakJobMemory / (double)MiB, run.Seconds, run.OutputBytes, outcome,
                        MemoryCeiling == 268435456 ? string.Empty : "  [ceiling " + MemoryCeiling.ToString(CultureInfo.InvariantCulture) + "]");
                    _output.WriteLine(line);
                    lock (ReportLock) File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "scale-report.txt"), line + "\n");

                    if (run.Exit != 0 && run.Exit != 3) failures.Add(command + ": neither a result nor a refusal (exit " + run.Exit + ") " + run.Error.Trim());
                    else if (outcome != expected) failures.Add(command + ": expected " + expected + " but got " + outcome);
                    if (run.PeakJobMemory > MemoryCeiling) failures.Add(command + ": memory " + run.PeakJobMemory);
                    if (run.Seconds > SecondsCeiling) failures.Add(command + ": " + run.Seconds.ToString("F1", CultureInfo.InvariantCulture) + " seconds");
                    if (run.OutputBytes > OutputCeiling) failures.Add(command + ": output " + run.OutputBytes);
                }
                Assert.True(failures.Count == 0, name + ": " + string.Join("; ", failures));
            }
            finally
            {
                try { Directory.Delete(directory, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        private static string RefusalOf(string output)
        {
            const string marker = "\"code\":\"";
            int at = output.LastIndexOf(marker, StringComparison.Ordinal);
            if (at < 0) return "exit 3 without a refusal";
            int end = output.IndexOf('"', at + marker.Length);
            string code = output.Substring(at + marker.Length, end - at - marker.Length);
            if (code != "work_limit_exceeded") return code;
            // work_limit_exceeded: which limit, from the cause.
            foreach (string limit in new[] { "total_work", "expanded_documents", "expanded_objects", "expanded_bytes", "result_bytes" })
                if (output.Contains(limit, StringComparison.Ordinal)) return code + ":" + limit;
            return code;
        }

        private static List<ZipEntrySpec> Entries(byte[] document, params ZipEntrySpec[] more)
        {
            var entries = new List<ZipEntrySpec>
            {
                new ZipEntrySpec("version", Ghz.VersionBytes()),
                Deflated("Document.root", document),
            };
            entries.AddRange(more);
            long total = 0;
            foreach (ZipEntrySpec entry in entries)
            {
                long size = entry.USize ?? (uint)entry.Data.Length;
                Assert.True(size <= EntryLimit, entry.Name + " is longer than entry_uncompressed_bytes");
                total += size;
            }
            Assert.True(total <= TotalLimit, "the probe expands to more than total_uncompressed_bytes: " + total);
            return entries;
        }

        private static ZipEntrySpec Deflated(string name, byte[] data) =>
            new ZipEntrySpec(name, data, 8) { Compressed = ZipBuilder.Deflate(data, CompressionLevel.Fastest) };

        private static byte[] SmallDocument() => Ghz.Document(Ghz.PlainObj(1)).ToBytes();

        // ------------------------------------------------------------------ the cases

        /// <summary>The bundle's own largest case, when the bundle is there: fifteen texts of 4 MiB in one String array.</summary>
        [ScaleFact]
        public void The_bundles_case_of_fifteen_texts_of_4_MiB()
        {
            if (Bundle.Root == null) return;
            Probe("bundle-digest-15x4MiB", () => Bundle.Read("boundary/digest-strings-15x4MiB/file.ghz"), inspectExpected: "read", treeExpected: "read");
        }

        [ScaleFact]
        public void Two_node_entries_of_64_MB_of_arrays()
        {
            var random = new Random(1);
            Probe("two-entries-arrays",
                () => Entries(DocumentOfByteArrays(random), Deflated("Requirements.root", RequirementsOfObjects(random))),
                inspectExpected: "work_limit_exceeded:total_work", treeExpected: "read");
        }

        [ScaleFact]
        public void Two_node_entries_of_60_MiB_of_texts()
        {
            var random = new Random(2);
            Probe("two-entries-texts",
                () => Entries(DocumentOfTexts(random, 15), Deflated("Requirements.root", RequirementsOfNames(random, 15))),
                inspectExpected: "work_limit_exceeded:result_bytes", treeExpected: "work_limit_exceeded:result_bytes");
        }

        [ScaleFact]
        public void A_document_of_60_MiB_of_texts_in_an_archive_of_64_MiB()
        {
            var random = new Random(3);
            Probe("document-texts-read",
                () => Entries(DocumentOfTexts(random, 15), new ZipEntrySpec("junk.bin", Random(random, 32 * MiB))),
                inspectExpected: "read", treeExpected: "work_limit_exceeded:result_bytes");
        }

        [ScaleFact]
        public void A_million_nodes_in_an_archive_of_64_MiB()
        {
            var random = new Random(4);
            Probe("million-nodes",
                () => Entries(DocumentOfAMillionNodes(random), new ZipEntrySpec("junk.bin", Random(random, 36 * MiB))),
                inspectExpected: "read", treeExpected: "work_limit_exceeded:result_bytes");
        }

        [ScaleFact]
        public void A_quarter_of_a_million_stored_documents()
        {
            var random = new Random(5);
            Probe("many-documents",
                () => Entries(DocumentOfManyDocuments(), new ZipEntrySpec("junk.bin", Random(random, 50 * MiB))),
                inspectExpected: "work_limit_exceeded:expanded_documents", treeExpected: "work_limit_exceeded:result_bytes");
        }

        [ScaleFact]
        public void Half_a_million_objects()
        {
            var random = new Random(6);
            Probe("many-objects",
                () => Entries(DocumentOfManyObjects(), new ZipEntrySpec("junk.bin", Random(random, 50 * MiB))),
                inspectExpected: "work_limit_exceeded:expanded_objects", treeExpected: "work_limit_exceeded:result_bytes");
        }

        [ScaleFact]
        public void Plugins_txt_of_64_MiB_of_the_shortest_lines()
        {
            Probe("plugins-lines",
                () => Entries(SmallDocument(), Deflated("Plugins.txt", PluginsOfShortLines(EntryLimit))),
                inspectExpected: "work_limit_exceeded:result_bytes", treeExpected: "read");
        }

        [ScaleFact]
        public void Plugins_txt_of_64_MiB_beside_requirements_of_60_MiB()
        {
            var random = new Random(8);
            Probe("plugins-and-requirements",
                () => Entries(SmallDocument(), Deflated("Requirements.root", RequirementsOfNames(random, 15)), Deflated("Plugins.txt", PluginsOfShortLines(EntryLimit))),
                inspectExpected: "work_limit_exceeded:result_bytes", treeExpected: "work_limit_exceeded:result_bytes");
        }

        [ScaleFact]
        public void A_digest_over_fifteen_texts_of_4_MiB_in_an_archive_of_60_MiB()
        {
            var random = new Random(9);
            Probe("digest-texts",
                () => Entries(DocumentOfDigestedTexts(), new ZipEntrySpec("junk.bin", Random(random, 60 * MiB))),
                inspectExpected: "read", treeExpected: "read");
        }

        [ScaleFact]
        public void An_entry_of_60_MiB_of_the_smallest_dynamic_blocks()
        {
            const int blocks = 60 * MiB / 23 * 2;
            Probe("slow-other-entry",
                () => Entries(SmallDocument(), new ZipEntrySpec("junk.bin", new byte[blocks], 8) { Compressed = SlowStreamOfZeros(blocks) }),
                inspectExpected: "read", treeExpected: "read");
        }

        [ScaleFact]
        public void A_document_of_60_MiB_of_dynamic_blocks_of_one_byte() => SlowDocument("slow-document", last: true);

        /// <summary>As the case before, but another entry follows the document: the document is expanded twice.</summary>
        [ScaleFact]
        public void A_document_of_60_MiB_of_dynamic_blocks_of_one_byte_that_is_not_the_last_entry() => SlowDocument("slow-document-twice", last: false);

        private void SlowDocument(string name, bool last)
        {
            // The document's bytes hold no FE: one text of letters beside the object.
            int length = (int)(60L * MiB * 8 / 186);
            var b = new Buf(length + 1024);
            DocumentHead(b, 1);
            PlainObjectHead(b, 0, 1);
            b.Node("pad", -1, 1, 0);
            b.Item("s", -1, 16384);
            int text = length - b.N - 3;
            b.Length(text);
            Assert.DoesNotContain((byte)0xFE, b.A.AsSpan(0, b.N).ToArray());
            b.A.AsSpan(b.N, text).Fill((byte)'a');
            b.N += text;
            byte[] document = b.ToArray();
            Probe(name,
                () =>
                {
                    var entries = new List<ZipEntrySpec>
                    {
                        new ZipEntrySpec("version", Ghz.VersionBytes()),
                        new ZipEntrySpec("Document.root", document, 8) { Compressed = SlowStreamOf(document) },
                    };
                    if (!last) entries.Add(new ZipEntrySpec("Notes.txt", new byte[10]));
                    return entries;
                },
                inspectExpected: "read", treeExpected: "read");
        }
    }
}
