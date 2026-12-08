using System;
using System.Collections.Generic;

namespace Rook.Gh2.Support
{
    public sealed record AdmissionDecision(bool Admitted, bool AlreadyVisited, string Reason, int Files, long Bytes, long Work);

    public sealed record TransitiveBudgetEntry(string Path, long Bytes = 0, long Work = 0);

    public sealed record TransitiveBudgetSummary(bool Admitted, string Reason, string? StoppedAt, int Files, long Bytes, long Work, IReadOnlyList<AdmissionDecision> Decisions);

    /// <summary>Pure-data tracker enforcing max files, max cumulative bytes, max cumulative work, and cycle stopping by canonical real path.</summary>
    public sealed class AdmissionBudget
    {
        readonly HashSet<string> _visited = new HashSet<string>(StringComparer.Ordinal);

        public int MaxFiles { get; }
        public long MaxBytes { get; }
        public long MaxWork { get; }
        public int Files { get; private set; }
        public long Bytes { get; private set; }
        public long Work { get; private set; }

        public AdmissionBudget(int maxFiles, long maxBytes, long maxWork)
        {
            if (maxFiles < 0) throw new ArgumentOutOfRangeException(nameof(maxFiles), "maxFiles must be non-negative");
            if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes), "maxBytes must be non-negative");
            if (maxWork < 0) throw new ArgumentOutOfRangeException(nameof(maxWork), "maxWork must be non-negative");
            MaxFiles = maxFiles;
            MaxBytes = maxBytes;
            MaxWork = maxWork;
        }

        public bool ContainsVisited(string realPath) => _visited.Contains(NormalizeKey(realPath));

        public AdmissionDecision TryAdmit(string realPath, long fileBytes = 0, long work = 0)
        {
            if (fileBytes < 0) throw new ArgumentOutOfRangeException(nameof(fileBytes), "fileBytes must be non-negative");
            if (work < 0) throw new ArgumentOutOfRangeException(nameof(work), "work must be non-negative");
            string key = NormalizeKey(realPath);
            if (_visited.Contains(key))
                return new AdmissionDecision(true, true, "already-visited", Files, Bytes, Work);
            if (Files >= MaxFiles)
                return new AdmissionDecision(false, false, "file-limit-exceeded", Files, Bytes, Work);
            if (fileBytes > MaxBytes - Bytes)
                return new AdmissionDecision(false, false, "byte-limit-exceeded", Files, Bytes, Work);
            if (work > MaxWork - Work)
                return new AdmissionDecision(false, false, "work-limit-exceeded", Files, Bytes, Work);

            _visited.Add(key);
            Files += 1;
            Bytes += fileBytes;
            Work += work;
            return new AdmissionDecision(true, false, "admitted", Files, Bytes, Work);
        }

        public static TransitiveBudgetSummary CheckTransitive(IEnumerable<TransitiveBudgetEntry> entries, int maxFiles, long maxBytes, long maxWork)
        {
            if (entries == null) throw new ArgumentNullException(nameof(entries));
            var budget = new AdmissionBudget(maxFiles, maxBytes, maxWork);
            var decisions = new List<AdmissionDecision>();
            foreach (var entry in entries)
            {
                var decision = budget.TryAdmit(entry.Path, entry.Bytes, entry.Work);
                decisions.Add(decision);
                if (!decision.Admitted)
                    return new TransitiveBudgetSummary(false, decision.Reason, entry.Path, budget.Files, budget.Bytes, budget.Work, decisions);
            }
            return new TransitiveBudgetSummary(true, "admitted", null, budget.Files, budget.Bytes, budget.Work, decisions);
        }

        static string NormalizeKey(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("path must be a non-empty string", nameof(path));
            string p = path.Replace('/', '\\');
            if (p.StartsWith(@"\\", StringComparison.Ordinal))
            {
                string[] parts = p.Substring(2).Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    string root = (@"\\" + parts[0] + @"\" + parts[1]).ToLowerInvariant();
                    return parts.Length == 2 ? root : root + @"\" + string.Join(@"\", parts, 2, parts.Length - 2);
                }
                p = p.TrimEnd('\\');
                return p.Length == 0 ? @"\\" : p;
            }
            if (p.Length >= 2 && p[1] == ':' && char.IsAsciiLetter(p[0]))
            {
                string drive = p.Substring(0, 2).ToLowerInvariant();
                string rest = p.Substring(2);
                if (rest.Length == 0 || IsOnlyBackslashes(rest, 0))
                    return drive + @"\";
                string[] segs = rest.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                return drive + @"\" + string.Join(@"\", segs);
            }
            return p.TrimEnd('\\');
        }

        static bool IsOnlyBackslashes(string s, int start)
        {
            for (int i = start; i < s.Length; i++)
            {
                if (s[i] != '\\') return false;
            }
            return true;
        }
    }
}
