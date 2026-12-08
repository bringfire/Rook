// Which provider file a Grasshopper 2 `Listen` slot is predicted to use.
//
// The limit of this, stated once and meant: the rule goes no further than the probe records it names
// (gh2/contracts/prediction-cases.json). Those records show whose CONTENT a freshly solved consumer received. They are
// not a record of which file Grasshopper 2 opened, or when. The answer is a candidate under the existence snapshot the
// caller supplies; an open consumer was seen to keep its earlier value until solved again.
//
// Nothing here touches the file system: every existence answer comes from the `exists` delegate.
using System;
using System.Collections.Generic;

namespace Rook.Gh2.Support
{
    public sealed record StoredPath(string[] Folders, string File, string Extension);

    public sealed record ListenSlot(StoredPath? Absolute, StoredPath? Relative);

    /// <summary>Candidate: the predicted provider file, or null. Basis: "relative", "absolute", "none" or "unknown".
    /// Witness: the probe records the answer rests on.</summary>
    public sealed record Prediction(string? Candidate, string Basis, string Witness);

    /// <summary>Materialized candidate paths for a listen slot without requiring file existence.</summary>
    public sealed record MaterializedSlot(string? Relative, string? Absolute, string Context);

    public sealed class PredictionContext
    {
        public string Kind { get; }
        public string? Directory { get; }
        PredictionContext(string kind, string? directory) { Kind = kind; Directory = directory; }

        /// <summary>A top-level document saved in <paramref name="directory"/>.</summary>
        public static PredictionContext File(string directory) => new PredictionContext("file", directory ?? throw new ArgumentNullException(nameof(directory)));
        /// <summary>The inner document of a cluster.</summary>
        public static readonly PredictionContext InnerDocument = new PredictionContext("inner-document", null);
        /// <summary>A document that has no path (built from bytes).</summary>
        public static readonly PredictionContext NoPath = new PredictionContext("no-path", null);
    }

    public static class ProviderPrediction
    {
        const string RelativeWitness = "p03_paths.forms both-exist-differ, only-rel-exists; p03_paths.moved consumer-moved-decoy-at-relative-place; p03_paths.relative-only top-level";
        const string AbsoluteWitness = "p03_paths.forms only-abs-exists; p03_paths.moved consumer-moved";
        const string NoneWitness = "p03_paths.forms neither-exists";
        const string InnerAbsoluteWitness = "p03_paths.relative-only-in-cluster control; p07_reader_ctor.ctor-dependencies";
        const string UnknownWitness = "p03_paths.relative-only inside-cluster and constructor-built-no-path; p03_paths.relative-only-in-cluster: one fixture of each kind received nothing, which is not a rule";
        const string NoFormWitness = "a slot that stores neither form names no file";

        /// <summary>A corroboration by content received, not a record of which file was opened.</summary>
        public static Prediction Predict(ListenSlot slot, PredictionContext context, Func<string, bool> exists)
        {
            if (slot == null) throw new ArgumentNullException(nameof(slot));
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (exists == null) throw new ArgumentNullException(nameof(exists));
            if (slot.Absolute == null && slot.Relative == null) return new Prediction(null, "none", NoFormWitness);
            if (context.Kind == "file")
            {
                if (slot.Relative != null)
                {
                    string candidate = Relative(slot.Relative, context.Directory!);
                    if (exists(candidate)) return new Prediction(candidate, "relative", RelativeWitness);
                }
                if (slot.Absolute != null)
                {
                    string candidate = Absolute(slot.Absolute);
                    if (exists(candidate)) return new Prediction(candidate, "absolute", AbsoluteWitness);
                }
                return new Prediction(null, "none", NoneWitness);
            }
            if (slot.Absolute != null)
            {
                string candidate = Absolute(slot.Absolute);
                if (exists(candidate)) return new Prediction(candidate, "absolute", InnerAbsoluteWitness);
            }
            return new Prediction(null, "unknown", UnknownWitness);
        }

        /// <summary>Materialize every stored form (<c>Relative</c>, <c>Absolute</c>) independently without requiring existence.</summary>
        public static MaterializedSlot Materialize(ListenSlot slot, PredictionContext context)
        {
            if (slot == null) throw new ArgumentNullException(nameof(slot));
            if (context == null) throw new ArgumentNullException(nameof(context));
            if (context.Kind != "file" && context.Kind != "inner-document" && context.Kind != "no-path")
                throw new ArgumentException("unknown context kind: " + context.Kind, nameof(context));
            string? rel = null;
            if (context.Kind == "file")
            {
                if (string.IsNullOrEmpty(context.Directory))
                    throw new ArgumentException("file context requires a directory", nameof(context));
                if (slot.Relative != null)
                    rel = Relative(slot.Relative, context.Directory!);
            }
            string? abs = slot.Absolute != null ? Absolute(slot.Absolute) : null;
            return new MaterializedSlot(rel, abs, context.Kind);
        }

        static bool IsRoot(string part) =>
            (part.Length == 2 && part[1] == ':' && char.IsLetter(part[0])) || part.StartsWith(@"\\", StringComparison.Ordinal);

        // Windows path text from parts, resolving "." and ".." lexically and preserving drive/UNC roots.
        static string Join(IEnumerable<string> parts)
        {
            var kept = new List<string>();
            foreach (string p in parts)
            {
                if (p == "." || p.Length == 0) continue;
                if (p == "..")
                {
                    if (kept.Count > 0 && IsRoot(kept[kept.Count - 1])) continue;
                    if (kept.Count > 0 && kept[kept.Count - 1] != "..")
                    {
                        kept.RemoveAt(kept.Count - 1);
                        continue;
                    }
                }
                kept.Add(p);
            }
            return string.Join("\\", kept);
        }

        static IEnumerable<string> NormalizeAbsoluteFolders(IEnumerable<string> folders)
        {
            var raw = new List<string>();
            foreach (string f in folders) raw.Add(f.Replace('/', '\\'));
            if (raw.Count == 0) return raw;
            if ((raw[0].Length == 0 && raw.Count >= 4 && raw[1].Length == 0) || raw[0] == @"\" || raw[0] == @"\\")
            {
                var rest = new List<string>();
                for (int i = 1; i < raw.Count; i++)
                {
                    if (raw[i].Length > 0 && raw[i] != @"\") rest.Add(raw[i]);
                }
                if (rest.Count >= 2)
                {
                    var normalized = new List<string>(rest.Count - 1) { @"\\" + rest[0] + @"\" + rest[1] };
                    for (int i = 2; i < rest.Count; i++) normalized.Add(rest[i]);
                    return normalized;
                }
                return rest;
            }
            if (raw[0].StartsWith(@"\\", StringComparison.Ordinal))
            {
                string[] head = raw[0].Substring(2).Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (head.Length >= 2)
                {
                    var normalized = new List<string> { @"\\" + head[0] + @"\" + head[1] };
                    for (int i = 2; i < head.Length; i++) normalized.Add(head[i]);
                    for (int i = 1; i < raw.Count; i++) normalized.Add(raw[i]);
                    return normalized;
                }
                if (head.Length == 1 && raw.Count >= 2 && raw[1].Length > 0)
                {
                    string[] shareParts = raw[1].Split('\\', StringSplitOptions.RemoveEmptyEntries);
                    if (shareParts.Length >= 1)
                    {
                        var normalized = new List<string> { @"\\" + head[0] + @"\" + shareParts[0] };
                        for (int i = 1; i < shareParts.Length; i++) normalized.Add(shareParts[i]);
                        for (int i = 2; i < raw.Count; i++) normalized.Add(raw[i]);
                        return normalized;
                    }
                }
            }
            return raw;
        }

        static string Absolute(StoredPath form)
        {
            var parts = new List<string>(NormalizeAbsoluteFolders(form.Folders)) { form.File + form.Extension };
            return Join(parts);
        }

        static string Relative(StoredPath form, string directory)
        {
            string norm = directory.Replace('/', '\\');
            var parts = new List<string>();
            if (norm.StartsWith(@"\\", StringComparison.Ordinal))
            {
                string[] unc = norm.Substring(2).Split('\\', StringSplitOptions.RemoveEmptyEntries);
                if (unc.Length >= 2)
                {
                    parts.Add(@"\\" + unc[0] + @"\" + unc[1]);
                    for (int i = 2; i < unc.Length; i++) parts.Add(unc[i]);
                }
                else parts.AddRange(unc);
            }
            else
            {
                parts.AddRange(norm.Split('\\', StringSplitOptions.RemoveEmptyEntries));
            }
            foreach (string f in form.Folders) parts.Add(f.Replace('/', '\\'));
            parts.Add(form.File + form.Extension);
            return Join(parts);
        }
    }
}
