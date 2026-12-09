using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

namespace Rook.Tests.Handlers
{
    /// <summary>
    /// Shared source-inspection helper for GrasshopperHandler partial files.
    /// Searches across all <c>GrasshopperHandler*.cs</c> partials and extracts
    /// full method declarations plus brace-balanced bodies within a single file.
    /// </summary>
    internal static class GrasshopperHandlerSource
    {
        public static string RepoRoot()
        {
            foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            {
                if (string.IsNullOrEmpty(start))
                    continue;
                var dir = new DirectoryInfo(start);
                while (dir != null)
                {
                    if (File.Exists(Path.Combine(dir.FullName, "src", "Rook", "Handlers", "GrasshopperHandler.cs")))
                        return dir.FullName;
                    dir = dir.Parent;
                }
            }

            throw new DirectoryNotFoundException("Could not locate Rook repository root containing GrasshopperHandler.cs.");
        }

        public static string[] GetHandlerFiles()
        {
            var handlersDir = Path.Combine(RepoRoot(), "src", "Rook", "Handlers");
            var files = Directory.GetFiles(handlersDir, "GrasshopperHandler*.cs")
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            Assert.NotEmpty(files);
            return files;
        }

        public static string ReadHandlerFile(string fileName) =>
            File.ReadAllText(Path.Combine(RepoRoot(), "src", "Rook", "Handlers", fileName));

        public static string ReadAllHandlerSources() =>
            string.Join("\n", GetHandlerFiles().Select(File.ReadAllText));

        public static string ReadSource(params string[] relativePath) =>
            File.ReadAllText(Path.Combine(RepoRoot(), Path.Combine(relativePath)));

        public static string ExtractMethodSource(string methodSignaturePrefix)
        {
            var matches = new List<(string File, string Extracted)>();
            foreach (var file in GetHandlerFiles())
            {
                var source = File.ReadAllText(file);
                if (source.IndexOf(methodSignaturePrefix, StringComparison.Ordinal) < 0)
                    continue;
                matches.Add((Path.GetFileName(file), ExtractMethodSourceFromText(source, methodSignaturePrefix)));
            }

            Assert.True(
                matches.Count == 1,
                $"Expected '{methodSignaturePrefix}' in exactly 1 GrasshopperHandler*.cs file, found {matches.Count}: " +
                string.Join(", ", matches.Select(m => m.File)));
            return matches[0].Extracted;
        }

        public static string ExtractMethodSourceFromText(string source, string methodSignaturePrefix)
        {
            var start = source.IndexOf(methodSignaturePrefix, StringComparison.Ordinal);
            Assert.True(start >= 0, $"Missing method signature prefix: {methodSignaturePrefix}");

            var headerStart = IncludeLeadingAttributes(source, start);
            var openBrace = FindMethodBodyOpenBrace(source, start, methodSignaturePrefix);
            var closeBrace = FindMatchingCloseBrace(source, openBrace, methodSignaturePrefix);
            return source.Substring(headerStart, closeBrace - headerStart + 1);
        }

        private static int IncludeLeadingAttributes(string source, int signatureStart)
        {
            var lineStart = FindLineStart(source, signatureStart);
            var headerStart = lineStart == 0 || string.IsNullOrWhiteSpace(source.Substring(lineStart, signatureStart - lineStart))
                ? lineStart
                : signatureStart;

            var cursor = headerStart;
            while (cursor > 0)
            {
                var prevLineEnd = cursor - 1;
                if (prevLineEnd >= 0 && source[prevLineEnd] == '\n')
                    prevLineEnd--;
                if (prevLineEnd >= 0 && source[prevLineEnd] == '\r')
                    prevLineEnd--;
                if (prevLineEnd < 0 || source[prevLineEnd] == '\n' || source[prevLineEnd] == '\r')
                    break;

                var attrStart = FindAttributeBlockStartBackward(source, prevLineEnd);
                if (attrStart < 0)
                    break;

                headerStart = attrStart;
                cursor = attrStart;
            }

            return headerStart;
        }

        private static int FindAttributeBlockStartBackward(string source, int lineEnd)
        {
            var lineStart = FindLineStart(source, lineEnd);
            var trimmed = source.Substring(lineStart, lineEnd - lineStart + 1).Trim();
            if (!trimmed.EndsWith("]", StringComparison.Ordinal))
                return -1;

            var balance = CountBracketsOutsideLiterals(source, lineStart, lineEnd);
            if (balance == 0 && trimmed.StartsWith("[", StringComparison.Ordinal))
                return lineStart;
            if (balance >= 0)
                return -1;

            var cursor = lineStart;
            while (cursor > 0 && balance < 0)
            {
                var prevEnd = cursor - 1;
                if (prevEnd >= 0 && source[prevEnd] == '\n')
                    prevEnd--;
                if (prevEnd >= 0 && source[prevEnd] == '\r')
                    prevEnd--;
                if (prevEnd < 0 || source[prevEnd] == '\n' || source[prevEnd] == '\r')
                    return -1;

                var prevStart = FindLineStart(source, prevEnd);
                balance += CountBracketsOutsideLiterals(source, prevStart, prevEnd);
                cursor = prevStart;

                if (balance == 0)
                {
                    var opener = source.Substring(prevStart, prevEnd - prevStart + 1).Trim();
                    return opener.StartsWith("[", StringComparison.Ordinal) ? prevStart : -1;
                }
            }

            return -1;
        }

        private static int CountBracketsOutsideLiterals(string source, int start, int endInclusive)
        {
            var balance = 0;
            for (var i = start; i <= endInclusive; i++)
            {
                if (TrySkipNonCode(source, ref i))
                    continue;
                if (source[i] == '[')
                    balance++;
                else if (source[i] == ']')
                    balance--;
            }
            return balance;
        }

        private static int FindLineStart(string source, int index)
        {
            if (index <= 0)
                return 0;
            var prevNewline = source.LastIndexOf('\n', index - 1);
            return prevNewline < 0 ? 0 : prevNewline + 1;
        }

        private static int FindMethodBodyOpenBrace(string source, int start, string label)
        {
            var parenDepth = 0;
            var sawParamsOpen = false;

            for (var i = start; i < source.Length; i++)
            {
                if (TrySkipNonCode(source, ref i))
                    continue;

                var ch = source[i];
                if (ch == '(')
                {
                    parenDepth++;
                    sawParamsOpen = true;
                }
                else if (ch == ')' && parenDepth > 0)
                {
                    parenDepth--;
                }
                else if (parenDepth == 0 && sawParamsOpen)
                {
                    if (ch == '{')
                        return i;
                    if (ch == ';')
                        throw new Xunit.Sdk.XunitException($"Method '{label}' has no block body.");
                }
            }

            throw new Xunit.Sdk.XunitException($"Could not locate opening '{{' for method: {label}");
        }

        private static int FindMatchingCloseBrace(string source, int openBraceIndex, string label)
        {
            var depth = 0;
            for (var i = openBraceIndex; i < source.Length; i++)
            {
                if (TrySkipNonCode(source, ref i))
                    continue;

                if (source[i] == '{')
                {
                    depth++;
                }
                else if (source[i] == '}' && --depth == 0)
                {
                    return i;
                }
            }

            throw new Xunit.Sdk.XunitException($"Unterminated method body for: {label}");
        }

        private static bool TrySkipNonCode(string source, ref int i)
        {
            var ch = source[i];

            // Line comment
            if (ch == '/' && i + 1 < source.Length && source[i + 1] == '/')
            {
                i += 2;
                while (i < source.Length && source[i] != '\n')
                    i++;
                return true;
            }

            // Block comment
            if (ch == '/' && i + 1 < source.Length && source[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
                    i++;
                i++;
                return true;
            }

            // Char literal
            if (ch == '\'')
            {
                i++;
                while (i < source.Length)
                {
                    if (source[i] == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    if (source[i] == '\'')
                        break;
                    i++;
                }
                return true;
            }

            // Verbatim string @"..." or interpolated verbatim $@"..." / @$"..."
            if ((ch == '@' && i + 1 < source.Length && source[i + 1] == '"') ||
                (ch == '$' && i + 2 < source.Length && source[i + 1] == '@' && source[i + 2] == '"') ||
                (ch == '@' && i + 2 < source.Length && source[i + 1] == '$' && source[i + 2] == '"'))
            {
                var isInterpolated = ch == '$' || (i + 1 < source.Length && source[i + 1] == '$');
                i += isInterpolated ? 3 : 2;
                SkipStringContent(source, ref i, verbatim: true, interpolated: isInterpolated);
                return true;
            }

            // Interpolated string $"..."
            if (ch == '$' && i + 1 < source.Length && source[i + 1] == '"')
            {
                i += 2;
                SkipStringContent(source, ref i, verbatim: false, interpolated: true);
                return true;
            }

            // Regular string "..."
            if (ch == '"')
            {
                i++;
                SkipStringContent(source, ref i, verbatim: false, interpolated: false);
                return true;
            }

            return false;
        }

        private static void SkipStringContent(string source, ref int i, bool verbatim, bool interpolated)
        {
            while (i < source.Length)
            {
                var ch = source[i];
                if (verbatim)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < source.Length && source[i + 1] == '"')
                        {
                            i += 2;
                            continue;
                        }
                        return;
                    }
                }
                else
                {
                    if (ch == '\\')
                    {
                        i += 2;
                        continue;
                    }
                    if (ch == '"')
                        return;
                }

                if (interpolated)
                {
                    if (ch == '{')
                    {
                        if (i + 1 < source.Length && source[i + 1] == '{')
                        {
                            i += 2;
                            continue;
                        }
                        // Skip balanced interpolation expression { ... }
                        i++;
                        var exprDepth = 1;
                        while (i < source.Length && exprDepth > 0)
                        {
                            if (TrySkipNonCode(source, ref i))
                            {
                                i++;
                                continue;
                            }
                            if (source[i] == '{')
                                exprDepth++;
                            else if (source[i] == '}')
                                exprDepth--;
                            if (exprDepth > 0)
                                i++;
                        }
                    }
                    else if (ch == '}' && i + 1 < source.Length && source[i + 1] == '}')
                    {
                        i += 2;
                        continue;
                    }
                }

                i++;
            }
        }
    }
}
