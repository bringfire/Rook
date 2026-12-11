using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Autodesk.AutoCAD.DatabaseServices;
using Microsoft.Win32.SafeHandles;
using Rook.Cad;

namespace RookCad.AutoCad
{
    internal readonly struct WindowsFileIdentity : IEquatable<WindowsFileIdentity>
    {
        public WindowsFileIdentity(
            uint volumeSerialNumber,
            uint fileIndexHigh,
            uint fileIndexLow,
            long fileSizeBytes,
            DateTime lastWriteUtc)
        {
            VolumeSerialNumber = volumeSerialNumber;
            FileIndexHigh = fileIndexHigh;
            FileIndexLow = fileIndexLow;
            FileSizeBytes = fileSizeBytes;
            LastWriteUtc = lastWriteUtc;
        }

        public uint VolumeSerialNumber { get; }

        public uint FileIndexHigh { get; }

        public uint FileIndexLow { get; }

        public long FileSizeBytes { get; }

        public DateTime LastWriteUtc { get; }

        public string IdentityKey
        {
            get
            {
                var fileIndex = ((ulong)FileIndexHigh << 32) | FileIndexLow;
                return $"{VolumeSerialNumber:X8}:{fileIndex:X16}";
            }
        }

        public bool SameFileAs(WindowsFileIdentity other) =>
            VolumeSerialNumber == other.VolumeSerialNumber &&
            FileIndexHigh == other.FileIndexHigh &&
            FileIndexLow == other.FileIndexLow;

        public bool Equals(WindowsFileIdentity other) =>
            SameFileAs(other) &&
            FileSizeBytes == other.FileSizeBytes &&
            LastWriteUtc == other.LastWriteUtc;

        public override bool Equals(object? obj) => obj is WindowsFileIdentity other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(VolumeSerialNumber, FileIndexHigh, FileIndexLow);
    }

    internal sealed class DwgHeaderProbeResult
    {
        public string? RawHeaderTag { get; init; }

        public string RawHeaderHex { get; init; } = string.Empty;

        public string RawHeaderFamily { get; init; } = "unknown";

        public bool IsUnicodeFormat { get; init; }

        public int? HeaderCodePageId { get; init; }

        public int? WindowsCodePage { get; init; }

        public bool CodePageSupported { get; init; }
    }

    internal sealed class PathPresenceInfo
    {
        public string Status { get; init; } = "unknown";

        public string Path { get; init; } = string.Empty;

        public string? ProbeError { get; init; }
    }

    internal static class AutoCadFileIdentity
    {
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        private const int ErrorSharingViolation = 32;
        private const int ErrorLockViolation = 33;
        private const int ErrorFileExists = 80;
        private const int ErrorAlreadyExists = 183;

        private const uint FileReadAttributes = 0x0080;
        private const uint FileShareReadWriteDelete = 0x0001 | 0x0002 | 0x0004;
        private const uint OpenExisting = 3;
        private const uint FileFlagBackupSemantics = 0x02000000;

        static AutoCadFileIdentity()
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            }
            catch
            {
                // Best-effort provider registration; Win32 IsValidCodePage still runs.
            }
        }

        // Complete verified AutoCAD / LibreDWG code_page_id (1..45) -> Windows code page map.
        internal static readonly IReadOnlyDictionary<int, int> LegacyCodePageMap =
            new Dictionary<int, int>
            {
                [1] = 20127,  // US-ASCII
                [2] = 28591,  // ISO-8859-1
                [3] = 28592,  // ISO-8859-2
                [4] = 28593,  // ISO-8859-3
                [5] = 28594,  // ISO-8859-4
                [6] = 28595,  // ISO-8859-5
                [7] = 28596,  // ISO-8859-6
                [8] = 28597,  // ISO-8859-7
                [9] = 28598,  // ISO-8859-8
                [10] = 28599, // ISO-8859-9
                [11] = 437,   // DOS437
                [12] = 850,   // DOS850
                [13] = 852,   // DOS852
                [14] = 855,   // DOS855
                [15] = 857,   // DOS857
                [16] = 860,   // DOS860
                [17] = 861,   // DOS861
                [18] = 863,   // DOS863
                [19] = 864,   // DOS864
                [20] = 865,   // DOS865
                [21] = 869,   // DOS869
                [22] = 932,   // DOS932
                [23] = 10000, // Macintosh
                [24] = 950,   // BIG5
                [25] = 949,   // KSC5601
                [26] = 1361,  // JOHAB
                [27] = 866,   // DOS866
                [28] = 1250,  // ANSI_1250
                [29] = 1251,  // ANSI_1251
                [30] = 1252,  // ANSI_1252
                [31] = 936,   // GB2312
                [32] = 1253,  // ANSI_1253
                [33] = 1254,  // ANSI_1254
                [34] = 1255,  // ANSI_1255
                [35] = 1256,  // ANSI_1256
                [36] = 1257,  // ANSI_1257
                [37] = 874,   // ANSI_874
                [38] = 932,   // ANSI_932 (Shift-JIS)
                [39] = 936,   // ANSI_936 (GBK)
                [40] = 949,   // ANSI_949 (Korean)
                [41] = 950,   // ANSI_950 (Traditional Chinese)
                [42] = 1361,  // ANSI_1361
                [43] = 1200,  // UTF-16
                [44] = 1258,  // ANSI_1258
                [45] = 65001, // UTF-8
            };

        internal static bool TryMapHeaderTagToVersionEnumName(string tag, out string enumName)
        {
            switch (tag.Trim().ToUpperInvariant())
            {
                case "AC1014":
                    enumName = "AC1014";
                    return true;
                case "AC1015":
                    enumName = "AC1015";
                    return true;
                case "AC1018":
                case "AC1800":
                    enumName = "AC1800";
                    return true;
                case "AC1021":
                    enumName = "AC1021";
                    return true;
                case "AC1024":
                    enumName = "AC1024";
                    return true;
                case "AC1027":
                    enumName = "AC1027";
                    return true;
                case "AC1032":
                    enumName = "AC1032";
                    return true;
                default:
                    enumName = string.Empty;
                    return false;
            }
        }

        internal static string MapVersionEnumNameToHeaderTag(string enumName)
        {
            return enumName switch
            {
                "AC1800" => "AC1018",
                _ => enumName,
            };
        }

        public static bool TryMapDwgVersionTagToEnum(string tag, out DwgVersion version)
        {
            if (TryMapHeaderTagToVersionEnumName(tag, out var enumName) &&
                Enum.TryParse(enumName, ignoreCase: false, out version))
            {
                return true;
            }

            version = DwgVersion.MC0To0;
            return false;
        }

        public static string MapDwgVersionEnumToHeaderTag(DwgVersion version)
        {
            return MapVersionEnumNameToHeaderTag(version.ToString());
        }

        private static readonly HashSet<string> ReservedDosNames =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
                "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
            };

        public static bool IsReservedDosDeviceName(string? fileNameOrStem)
        {
            if (string.IsNullOrWhiteSpace(fileNameOrStem))
            {
                return false;
            }

            var trimmed = fileNameOrStem!.Trim().TrimEnd('.', ' ');
            var dotIdx = trimmed.IndexOf('.');
            var stem = dotIdx >= 0 ? trimmed.Substring(0, dotIdx) : trimmed;
            return ReservedDosNames.Contains(stem);
        }

        public static bool TryValidateLocalFilePath(
            string? rawPath,
            string requiredExtension,
            out string canonicalFullPath,
            out CadApiResponse? error,
            string fieldName = "outputPath")
        {
            return TryValidateLocalFilePath(
                rawPath,
                new[] { requiredExtension },
                requiredExtension,
                out canonicalFullPath,
                out error,
                fieldName);
        }

        public static bool TryValidateLocalFilePath(
            string? rawPath,
            string[] allowedExtensions,
            string extensionLabel,
            out string canonicalFullPath,
            out CadApiResponse? error,
            string fieldName = "outputPath")
        {
            return TryValidateLocalFilePathWithExtensions(
                rawPath,
                allowedExtensions,
                extensionLabel,
                out canonicalFullPath,
                out error,
                fieldName);
        }

        public static bool TryValidateLocalDwgPath(
            string? rawPath,
            out string canonicalFullPath,
            out CadApiResponse? error,
            string fieldName = "filePath")
        {
            return TryValidateLocalFilePathWithExtensions(
                rawPath,
                new[] { ".dwg" },
                "a .dwg extension",
                out canonicalFullPath,
                out error,
                fieldName);
        }

        public static bool TryValidateLocalTemplatePath(
            string? rawPath,
            out string canonicalFullPath,
            out CadApiResponse? error,
            string fieldName = "templatePath")
        {
            return TryValidateLocalFilePathWithExtensions(
                rawPath,
                new[] { ".dwt", ".dwg" },
                "a .dwt or .dwg extension",
                out canonicalFullPath,
                out error,
                fieldName);
        }

        public static bool TryValidateLocalDirectoryPath(
            string? rawPath,
            out string canonicalFullDir,
            out CadApiResponse? error,
            string fieldName = "outputDir")
        {
            canonicalFullDir = string.Empty;
            if (!TryValidateDriveRootedCanonicalPath(rawPath, out var fullPath, out error, fieldName))
            {
                return false;
            }

            if (HasReparsePointOnExistingSegments(fullPath, out var reparseSegment, out var attrError))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' traverses or targets a symlink/junction/reparse point at '{reparseSegment}', which is disallowed.",
                    400);
                return false;
            }

            if (attrError != null)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' attributes could not be verified: {attrError}",
                    400);
                return false;
            }

            if (!Directory.Exists(fullPath))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileNotFound,
                    $"Destination directory '{fullPath}' does not exist.",
                    404,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            canonicalFullDir = fullPath;
            return true;
        }

        private static bool TryValidateLocalFilePathWithExtensions(
            string? rawPath,
            string[] allowedExtensions,
            string extensionLabel,
            out string canonicalFullPath,
            out CadApiResponse? error,
            string fieldName)
        {
            canonicalFullPath = string.Empty;
            if (!TryValidateDriveRootedCanonicalPath(rawPath, out var fullPath, out error, fieldName))
            {
                return false;
            }

            var ext = Path.GetExtension(fullPath);
            var extMatched = false;
            foreach (var allowed in allowedExtensions)
            {
                if (string.Equals(ext, allowed, StringComparison.OrdinalIgnoreCase))
                {
                    extMatched = true;
                    break;
                }
            }

            if (!extMatched)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    $"CAD path '{fieldName}' must have {extensionLabel}.",
                    400);
                return false;
            }

            var fileName = Path.GetFileName(fullPath);
            if (IsReservedDosDeviceName(fileName) ||
                (!string.IsNullOrEmpty(rawPath) && rawPath!.TrimEnd().EndsWith(".", StringComparison.Ordinal)))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' uses an invalid or reserved Windows filename '{fileName}'.",
                    400);
                return false;
            }

            if (HasReparsePointOnExistingSegments(fullPath, out var reparseSegment, out var attrError))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' traverses or targets a symlink/junction/reparse point at '{reparseSegment}', which is disallowed.",
                    400);
                return false;
            }

            if (attrError != null)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' attributes could not be verified: {attrError}",
                    400);
                return false;
            }

            canonicalFullPath = fullPath;
            return true;
        }

        private static bool TryValidateDriveRootedCanonicalPath(
            string? rawPath,
            out string canonicalFullPath,
            out CadApiResponse? error,
            string fieldName)
        {
            canonicalFullPath = string.Empty;
            error = null;

            if (string.IsNullOrWhiteSpace(rawPath))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidRequest,
                    $"CAD property '{fieldName}' must not be blank.",
                    400);
                return false;
            }

            var trimmed = rawPath!.Trim();
            if (trimmed.StartsWith("\\\\?\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("\\\\.\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("\\\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' must be a rooted local drive path (UNC and extended device paths are rejected).",
                    400);
                return false;
            }

            if (trimmed.Length < 3 || !char.IsLetter(trimmed[0]) || trimmed[1] != ':' || (trimmed[2] != '\\' && trimmed[2] != '/'))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' must be a drive-rooted path (e.g. C:\\proj\\drawing.dwg).",
                    400);
                return false;
            }

            if (trimmed.IndexOf(':', 2) >= 2)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' contains disallowed alternate data stream or colon syntax.",
                    400);
                return false;
            }

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(trimmed);
            }
            catch (Exception ex)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' could not be canonicalized: {ex.Message}",
                    400);
                return false;
            }

            if (fullPath.StartsWith("\\\\", StringComparison.Ordinal))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    $"CAD path '{fieldName}' resolves to a UNC path, which is disallowed.",
                    400);
                return false;
            }

            try
            {
                var root = Path.GetPathRoot(fullPath);
                if (!string.IsNullOrEmpty(root))
                {
                    var driveInfo = new DriveInfo(root);
                    if (driveInfo.DriveType == DriveType.Network)
                    {
                        error = CadApiResponse.Fail(
                            CadErrorCode.InvalidPathPolicy,
                            $"CAD path '{fieldName}' targets a mapped network drive ('{root}'), which is disallowed.",
                            400);
                        return false;
                    }
                }
            }
            catch
            {
                // Ignore transient DriveInfo queries cleanly; handle validation below guards access.
            }

            canonicalFullPath = fullPath;
            return true;
        }

        internal static bool HasReparsePointOnExistingSegments(
            string fullPath,
            out string? reparseSegment,
            out string? attrError)
        {
            reparseSegment = null;
            attrError = null;

            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
            {
                return false;
            }

            var remainder = fullPath.Length > root!.Length
                ? fullPath.Substring(root.Length)
                : string.Empty;
            if (string.IsNullOrEmpty(remainder))
            {
                return false;
            }

            var segments = remainder.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries);

            var current = root;
            foreach (var segment in segments)
            {
                current = Path.Combine(current, segment);
                var presence = ProbePathPresence(current);
                if (string.Equals(presence.Status, "absent", StringComparison.Ordinal))
                {
                    return false;
                }

                if (string.Equals(presence.Status, "unknown", StringComparison.Ordinal))
                {
                    attrError = presence.ProbeError ?? "unknown attribute probe failure";
                    return false;
                }

                try
                {
                    var attrs = File.GetAttributes(current);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        reparseSegment = current;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    attrError = ex.Message;
                    return false;
                }
            }

            return false;
        }

        public static bool TryCaptureWriteDenyingSnapshot(
            string sourcePath,
            string stagedDestPath,
            out WindowsFileIdentity identity,
            out byte[] headerBytes,
            out CadApiResponse? error)
        {
            return TryCaptureWriteDenyingSnapshot(
                sourcePath,
                stagedDestPath,
                maxRemainingBytes: null,
                out identity,
                out _,
                out headerBytes,
                out error);
        }

        public static bool TryCaptureWriteDenyingSnapshot(
            string sourcePath,
            string stagedDestPath,
            long? maxRemainingBytes,
            out WindowsFileIdentity identity,
            out long bytesCopied,
            out byte[] headerBytes,
            out CadApiResponse? error)
        {
            identity = default;
            bytesCopied = 0;
            headerBytes = Array.Empty<byte>();
            error = null;

            var dir = Path.GetDirectoryName(stagedDestPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            try
            {
                using var sourceStream = new FileStream(
                    sourcePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read | FileShare.Delete,
                    bufferSize: 65536,
                    FileOptions.SequentialScan);

                if (maxRemainingBytes.HasValue && sourceStream.Length > maxRemainingBytes.Value)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.ResourceLimitExceeded,
                        $"Source DWG/xref '{sourcePath}' ({sourceStream.Length} bytes) exceeds remaining byte budget ({maxRemainingBytes.Value} bytes).",
                        422,
                        retryable: false,
                        outcome: "not_committed");
                    return false;
                }

                if (!TryGetIdentityFromHandle(sourceStream.SafeFileHandle, sourceStream.Length, out identity, out var idErr))
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.DwgUnreadable,
                        $"Could not read Windows file identity for '{sourcePath}': {idErr}",
                        422,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                using (var destStream = new FileStream(
                    stagedDestPath,
                    FileMode.Create,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 65536,
                    FileOptions.SequentialScan))
                {
                    var copyBuf = new byte[81920];
                    int readCount;
                    while ((readCount = sourceStream.Read(copyBuf, 0, copyBuf.Length)) > 0)
                    {
                        bytesCopied += readCount;
                        if (maxRemainingBytes.HasValue && bytesCopied > maxRemainingBytes.Value)
                        {
                            error = CadApiResponse.Fail(
                                CadErrorCode.ResourceLimitExceeded,
                                $"Copying source DWG/xref '{sourcePath}' exceeded remaining byte budget ({maxRemainingBytes.Value} bytes).",
                                422,
                                retryable: false,
                                outcome: "not_committed");
                            return false;
                        }

                        destStream.Write(copyBuf, 0, readCount);
                    }

                    destStream.Flush(flushToDisk: false);
                    destStream.Position = 0;

                    var buf = new byte[24];
                    var totalRead = 0;
                    while (totalRead < buf.Length)
                    {
                        var n = destStream.Read(buf, totalRead, buf.Length - totalRead);
                        if (n <= 0)
                        {
                            break;
                        }

                        totalRead += n;
                    }

                    if (totalRead < buf.Length)
                    {
                        Array.Resize(ref buf, totalRead);
                    }

                    headerBytes = buf;
                }

                return true;
            }
            catch (FileNotFoundException)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileNotFound,
                    $"Source DWG file '{sourcePath}' does not exist.",
                    404,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileNotFound,
                    $"Directory for DWG file '{sourcePath}' does not exist.",
                    404,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }
            catch (IOException ex)
            {
                var win32 = ex.HResult & 0xFFFF;
                if (win32 == ErrorSharingViolation || win32 == ErrorLockViolation)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.FileLocked,
                        $"Source DWG '{sourcePath}' is exclusively locked or open for writing by another process ({ex.Message}).",
                        409,
                        retryable: true,
                        outcome: "not_started");
                    return false;
                }

                error = CadApiResponse.Fail(
                    CadErrorCode.DwgUnreadable,
                    $"Failed reading source DWG '{sourcePath}': {ex.Message}",
                    422,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileLocked,
                    $"Access denied opening source DWG '{sourcePath}': {ex.Message}",
                    409,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }
        }

        public static byte[] ReadHeaderBytes(string filePath)
        {
            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            var buf = new byte[24];
            var totalRead = 0;
            while (totalRead < buf.Length)
            {
                var n = fs.Read(buf, totalRead, buf.Length - totalRead);
                if (n <= 0)
                {
                    break;
                }

                totalRead += n;
            }

            if (totalRead < buf.Length)
            {
                Array.Resize(ref buf, totalRead);
            }

            return buf;
        }

        public static DwgHeaderProbeResult AnalyzeHeaderAndCodePage(
            byte[] headerBytes,
            Func<int, bool>? isCodePageSupportedOverride = null)
        {
            var hexLen = Math.Min(6, headerBytes.Length);
            var rawHex = hexLen > 0
                ? BitConverter.ToString(headerBytes, 0, hexLen).Replace("-", string.Empty)
                : string.Empty;

            string? rawTag = null;
            if (headerBytes.Length > 0)
            {
                var sb = new StringBuilder(hexLen);
                for (var i = 0; i < hexLen; i++)
                {
                    var b = headerBytes[i];
                    sb.Append(b >= 0x20 && b <= 0x7E ? (char)b : '.');
                }

                rawTag = sb.ToString();
            }

            var isUnicode = rawTag != null && (
                string.Equals(rawTag, "AC1021", StringComparison.Ordinal) ||
                string.Equals(rawTag, "AC1024", StringComparison.Ordinal) ||
                string.Equals(rawTag, "AC1027", StringComparison.Ordinal) ||
                string.Equals(rawTag, "AC1032", StringComparison.Ordinal));

            var family = rawTag switch
            {
                "AC1014" => "R14-format family (AC1014)",
                "AC1015" => "2000-format family (AC1015)",
                "AC1018" => "2004-format family (AC1018)",
                "AC1021" => "2007-format family (AC1021)",
                "AC1024" => "2010-format family (AC1024)",
                "AC1027" => "2013-format family (AC1027)",
                "AC1032" => "2018-format family (AC1032)",
                null => "empty header",
                _ => $"unknown header ({rawTag})",
            };

            int? headerCodePageId = null;
            int? winCp = null;
            var codePageSupported = true;

            if (headerBytes.Length >= 21)
            {
                var cpId = (int)BitConverter.ToUInt16(headerBytes, 19);
                headerCodePageId = cpId;
                if (LegacyCodePageMap.TryGetValue(cpId, out var mappedCp))
                {
                    winCp = mappedCp;
                }

                if (!isUnicode && rawTag != null && rawTag.StartsWith("AC10", StringComparison.Ordinal))
                {
                    if (!winCp.HasValue)
                    {
                        codePageSupported = false;
                    }
                    else
                    {
                        var verifier = isCodePageSupportedOverride ?? IsWindowsCodePageSupported;
                        codePageSupported = verifier(winCp.Value);
                    }
                }
            }
            else if (!isUnicode && rawTag != null && rawTag.StartsWith("AC10", StringComparison.Ordinal))
            {
                codePageSupported = false;
            }

            return new DwgHeaderProbeResult
            {
                RawHeaderTag = rawTag,
                RawHeaderHex = rawHex,
                RawHeaderFamily = family,
                IsUnicodeFormat = isUnicode,
                HeaderCodePageId = headerCodePageId,
                WindowsCodePage = winCp,
                CodePageSupported = codePageSupported,
            };
        }

        public static bool ValidateCodePageGate(
            DwgHeaderProbeResult header,
            bool allowLossyCodePageConversion,
            out CadApiResponse? error,
            Func<int, bool>? isCodePageSupportedOverride = null)
        {
            error = null;
            var rechecked = header;
            if (isCodePageSupportedOverride != null &&
                !header.IsUnicodeFormat &&
                header.WindowsCodePage.HasValue)
            {
                var ok = isCodePageSupportedOverride(header.WindowsCodePage.Value);
                if (ok == header.CodePageSupported)
                {
                    rechecked = header;
                }
                else
                {
                    rechecked = new DwgHeaderProbeResult
                    {
                        RawHeaderTag = header.RawHeaderTag,
                        RawHeaderHex = header.RawHeaderHex,
                        RawHeaderFamily = header.RawHeaderFamily,
                        IsUnicodeFormat = header.IsUnicodeFormat,
                        HeaderCodePageId = header.HeaderCodePageId,
                        WindowsCodePage = header.WindowsCodePage,
                        CodePageSupported = ok,
                    };
                }
            }

            if (rechecked.CodePageSupported || allowLossyCodePageConversion)
            {
                return true;
            }

            error = CadApiResponse.Fail(
                CadErrorCode.CodePageConversionUnavailable,
                $"Legacy DWG format '{rechecked.RawHeaderTag}' requires code page ID {rechecked.HeaderCodePageId?.ToString() ?? "unknown"} " +
                $"(Windows CP {rechecked.WindowsCodePage?.ToString() ?? "unmapped"}), which is unavailable on this host without interactive NLS prompt.",
                422,
                details: new
                {
                    rawHeaderTag = rechecked.RawHeaderTag,
                    headerCodePageId = rechecked.HeaderCodePageId,
                    windowsCodePage = rechecked.WindowsCodePage,
                },
                retryable: false,
                outcome: "not_started");
            return false;
        }

        public static bool IsWindowsCodePageSupported(int winCodePage)
        {
            if (winCodePage <= 0)
            {
                return false;
            }

            if (!IsValidCodePage((uint)winCodePage))
            {
                return false;
            }

            try
            {
                _ = Encoding.GetEncoding(winCodePage);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryGetOpenFileIdentity(
            string path,
            out WindowsFileIdentity identity,
            out int win32Error)
        {
            identity = default;
            win32Error = 0;

            using var handle = CreateFileW(
                path,
                FileReadAttributes,
                FileShareReadWriteDelete,
                IntPtr.Zero,
                OpenExisting,
                FileFlagBackupSemantics,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            if (!GetFileInformationByHandle(handle, out var info))
            {
                win32Error = Marshal.GetLastWin32Error();
                return false;
            }

            var size = ((long)info.nFileSizeHigh << 32) | info.nFileSizeLow;
            var fileTime = ((long)info.ftLastWriteTime.dwHighDateTime << 32) | (uint)info.ftLastWriteTime.dwLowDateTime;
            var mtimeUtc = DateTime.FromFileTimeUtc(fileTime);

            identity = new WindowsFileIdentity(
                info.dwVolumeSerialNumber,
                info.nFileIndexHigh,
                info.nFileIndexLow,
                size,
                mtimeUtc);
            return true;
        }

        public static bool AreSameFile(string pathA, string pathB)
        {
            if (string.IsNullOrWhiteSpace(pathA) || string.IsNullOrWhiteSpace(pathB))
            {
                return false;
            }

            try
            {
                var fullA = Path.GetFullPath(pathA.Trim());
                var fullB = Path.GetFullPath(pathB.Trim());
                if (string.Equals(fullA, fullB, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                if (TryGetOpenFileIdentity(fullA, out var idA, out _) &&
                    TryGetOpenFileIdentity(fullB, out var idB, out _))
                {
                    return idA.SameFileAs(idB);
                }

                return false;
            }
            catch
            {
                return false;
            }
        }

        public static PathPresenceInfo ProbePathPresence(string path)
        {
            if (GetFileAttributesExW(path, GetFileExInfoStandard, out _))
            {
                return new PathPresenceInfo
                {
                    Status = "present",
                    Path = path,
                };
            }

            var err = Marshal.GetLastWin32Error();
            if (err == ErrorFileNotFound || err == ErrorPathNotFound)
            {
                return new PathPresenceInfo
                {
                    Status = "absent",
                    Path = path,
                };
            }

            return new PathPresenceInfo
            {
                Status = "unknown",
                Path = path,
                ProbeError = $"win32:{err} ({new Win32Exception(err).Message})",
            };
        }

        public static bool TryPublishCreateNew(
            string stagedOutPath,
            string destPath,
            out CadApiResponse? error)
        {
            error = null;
            if (MoveFileExW(stagedOutPath, destPath, 0))
            {
                return true;
            }

            var err = Marshal.GetLastWin32Error();
            if (err == ErrorFileExists || err == ErrorAlreadyExists)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileAlreadyExists,
                    $"Destination DWG '{destPath}' already exists (concurrently created before publication).",
                    409,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            error = CadApiResponse.Fail(
                CadErrorCode.PartialPublication,
                $"Failed to move staged recovery output into '{destPath}' (win32:{err} {new Win32Exception(err).Message}).",
                500,
                retryable: false,
                outcome: "indeterminate",
                survivingPaths: new
                {
                    dest = ProbePathPresence(destPath),
                    staged = ProbePathPresence(stagedOutPath),
                    backup = new PathPresenceInfo { Status = "absent", Path = string.Empty },
                });
            return false;
        }

        public static bool TryPublishReplaceExisting(
            string stagedOutPath,
            string destPath,
            string replaceBackupPath,
            bool keepBackup,
            WindowsFileIdentity expectedDestIdentity,
            DateTime expectedDestMtimeUtc,
            out string? lingeringTempBackupPath,
            out string? warning,
            out CadApiResponse? error,
            Action<string, string, string>? replaceInvoker = null)
        {
            lingeringTempBackupPath = null;
            warning = null;
            error = null;

            if (!TryGetOpenFileIdentity(destPath, out var currentIdentity, out var idErr))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileModifiedConcurrently,
                    $"Destination DWG '{destPath}' disappeared or became inaccessible before replacement (win32:{idErr}).",
                    409,
                    retryable: true,
                    outcome: "not_committed");
                return false;
            }

            if (!currentIdentity.SameFileAs(expectedDestIdentity) ||
                currentIdentity.LastWriteUtc != expectedDestMtimeUtc ||
                currentIdentity.FileSizeBytes != expectedDestIdentity.FileSizeBytes)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileModifiedConcurrently,
                    $"Destination DWG '{destPath}' was modified concurrently between preflight and publication.",
                    409,
                    retryable: true,
                    outcome: "not_committed");
                return false;
            }

            try
            {
                if (replaceInvoker != null)
                {
                    replaceInvoker(stagedOutPath, destPath, replaceBackupPath);
                }
                else
                {
                    File.Replace(stagedOutPath, destPath, replaceBackupPath, ignoreMetadataErrors: false);
                }
            }
            catch (Exception ex)
            {
                var win32 = ex.HResult & 0xFFFF;
                if (win32 == 0)
                {
                    win32 = Marshal.GetLastWin32Error();
                }

                var destPresence = ProbePathPresence(destPath);
                var stagedPresence = ProbePathPresence(stagedOutPath);
                var backupPresence = ProbePathPresence(replaceBackupPath);
                var destStillMatches =
                    string.Equals(destPresence.Status, "present", StringComparison.Ordinal) &&
                    TryGetOpenFileIdentity(destPath, out var postFailId, out _) &&
                    postFailId.SameFileAs(expectedDestIdentity);

                if ((win32 == ErrorSharingViolation || win32 == ErrorLockViolation) &&
                    destStillMatches &&
                    string.Equals(stagedPresence.Status, "present", StringComparison.Ordinal) &&
                    string.Equals(backupPresence.Status, "absent", StringComparison.Ordinal))
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.FileLocked,
                        $"Destination DWG '{destPath}' is locked by another reader/writer (e.g. XLOADCTL=1); no replacement occurred ({ex.Message}).",
                        409,
                        retryable: true,
                        outcome: "not_committed");
                    return false;
                }

                error = CadApiResponse.Fail(
                    CadErrorCode.PartialPublication,
                    $"File.Replace failed for '{destPath}' without confirmed atomic rollback ({ex.Message}). Inspect survivingPaths.",
                    500,
                    retryable: false,
                    outcome: "indeterminate",
                    survivingPaths: new
                    {
                        dest = destPresence,
                        staged = stagedPresence,
                        backup = backupPresence,
                    });
                return false;
            }

            // Verify the displaced backup actually matches the frozen destination identity
            // before deleting a temporary swap backup or claiming a clean commit.
            if (!TryGetOpenFileIdentity(replaceBackupPath, out var displacedIdentity, out _) ||
                !displacedIdentity.SameFileAs(expectedDestIdentity) ||
                displacedIdentity.LastWriteUtc != expectedDestMtimeUtc ||
                displacedIdentity.FileSizeBytes != expectedDestIdentity.FileSizeBytes)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.PartialPublication,
                    $"File.Replace completed for '{destPath}', but displaced backup '{replaceBackupPath}' did not match frozen destination identity (concurrent modification during swap). Retaining all surviving paths.",
                    500,
                    retryable: false,
                    outcome: "indeterminate",
                    survivingPaths: new
                    {
                        dest = ProbePathPresence(destPath),
                        staged = ProbePathPresence(stagedOutPath),
                        backup = ProbePathPresence(replaceBackupPath),
                    });
                return false;
            }

            if (!keepBackup)
            {
                try
                {
                    if (File.Exists(replaceBackupPath))
                    {
                        File.Delete(replaceBackupPath);
                    }
                }
                catch (Exception ex)
                {
                    lingeringTempBackupPath = replaceBackupPath;
                    warning = $"Recovery succeeded, but cleanup of temporary swap backup '{replaceBackupPath}' failed: {ex.Message}";
                }
            }

            return true;
        }

        public static bool TryComputeRelativePath(
            string hostDirectory,
            string targetFilePath,
            out string relativePath,
            out CadApiResponse? error)
        {
            relativePath = string.Empty;
            error = null;

            if (string.IsNullOrWhiteSpace(hostDirectory))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.RelativePathUnavailable,
                    "Cannot store a relative xref path because the host drawing has never been saved to disk.",
                    400,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            var hostRoot = Path.GetPathRoot(Path.GetFullPath(hostDirectory));
            var targetRoot = Path.GetPathRoot(Path.GetFullPath(targetFilePath));
            if (!string.Equals(hostRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.RelativePathUnavailable,
                    $"Cannot store a relative xref path across different drive volumes ('{hostRoot}' vs '{targetRoot}'). Use pathType='full'.",
                    400,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            relativePath = Path.GetRelativePath(Path.GetFullPath(hostDirectory), Path.GetFullPath(targetFilePath));
            return true;
        }

        public static bool VerifyLoadedPathMatchesSnapshot(
            string? loadedPath,
            WindowsFileIdentity expectedSnapshot)
        {
            if (string.IsNullOrWhiteSpace(loadedPath) || expectedSnapshot.FileSizeBytes < 0)
            {
                return false;
            }

            if (!TryGetOpenFileIdentity(loadedPath!.Trim(), out var currentIdentity, out _))
            {
                return false;
            }

            return currentIdentity.Equals(expectedSnapshot);
        }

        internal sealed class DirectoryBaselineSnapshot
        {
            public string CanonicalDirectory { get; init; } = string.Empty;

            public IReadOnlyDictionary<string, DestinationBaselineSnapshot> ExistingDwgs { get; init; } =
                new Dictionary<string, DestinationBaselineSnapshot>(StringComparer.OrdinalIgnoreCase);

            public DestinationBaselineSnapshot LookupForPlannedFile(string destPath)
            {
                var fileName = Path.GetFileName(destPath);
                if (!string.IsNullOrEmpty(fileName) && ExistingDwgs.TryGetValue(fileName, out var snap))
                {
                    return snap;
                }

                // Absent from pre-queue inventory: MUST remain create-new regardless of late arrival!
                return new DestinationBaselineSnapshot
                {
                    ExistedAtPreflight = false,
                };
            }
        }

        internal static DirectoryBaselineSnapshot CaptureDirectoryBaseline(string canonicalOutputDir)
        {
            var existing = new Dictionary<string, DestinationBaselineSnapshot>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrWhiteSpace(canonicalOutputDir) && Directory.Exists(canonicalOutputDir))
            {
                foreach (var filePath in Directory.EnumerateFiles(canonicalOutputDir, "*.dwg", SearchOption.TopDirectoryOnly))
                {
                    var name = Path.GetFileName(filePath);
                    if (!string.IsNullOrEmpty(name))
                    {
                        existing[name] = CaptureDestinationBaseline(filePath);
                    }
                }
            }

            return new DirectoryBaselineSnapshot
            {
                CanonicalDirectory = canonicalOutputDir,
                ExistingDwgs = existing,
            };
        }

        internal static bool IsLegacyVersion(DwgVersion version)
        {
            return version == DwgVersion.AC1014 ||
                   version == DwgVersion.AC1015 ||
                   version == DwgVersion.AC1800;
        }

        internal static bool TryMapLegacyCodePageIdToWindowsCodePage(int codePageId, out int windowsCodePage)
        {
            return LegacyCodePageMap.TryGetValue(codePageId, out windowsCodePage);
        }

        internal static bool TryResolveLegacyOutputCodePage(
            DwgVersion targetVersion,
            DwgHeaderProbeResult? sourceHeader,
            out int windowsCodePage,
            out int? expectedCodePageId,
            out CadApiResponse? error)
        {
            windowsCodePage = 65001;
            expectedCodePageId = null;
            error = null;

            if (!IsLegacyVersion(targetVersion))
            {
                return true;
            }

            if (sourceHeader != null &&
                !sourceHeader.IsUnicodeFormat &&
                sourceHeader.HeaderCodePageId.HasValue &&
                sourceHeader.WindowsCodePage.HasValue)
            {
                if (!IsWindowsCodePageSupported(sourceHeader.WindowsCodePage.Value))
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.CodePageConversionUnavailable,
                        $"Source legacy ANSI code page {sourceHeader.WindowsCodePage.Value} (ID {sourceHeader.HeaderCodePageId.Value}) is unavailable on this host.",
                        422,
                        retryable: false,
                        outcome: "not_started");
                    return false;
                }

                windowsCodePage = sourceHeader.WindowsCodePage.Value;
                expectedCodePageId = sourceHeader.HeaderCodePageId.Value;
                return true;
            }

            var activeAcp = (int)GetACP();
            if (activeAcp <= 0)
            {
                activeAcp = CultureInfo.CurrentCulture.TextInfo.ANSICodePage;
            }

            int? mappedId = null;
            foreach (var kv in LegacyCodePageMap)
            {
                if (kv.Value == activeAcp)
                {
                    mappedId = kv.Key;
                    break;
                }
            }

            if (!mappedId.HasValue || !IsWindowsCodePageSupported(activeAcp))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.CodePageConversionUnavailable,
                    $"Host ANSI code page {activeAcp} cannot be mapped to a supported legacy AutoCAD code_page_id for '{MapDwgVersionEnumToHeaderTag(targetVersion)}'.",
                    422,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            windowsCodePage = activeAcp;
            expectedCodePageId = mappedId.Value;
            return true;
        }

        internal static bool TryValidateStringsForCodePage(
            IEnumerable<string> strings,
            int windowsCodePage,
            out string? offendingSample)
        {
            offendingSample = null;
            Encoding strictEnc;
            try
            {
                strictEnc = Encoding.GetEncoding(
                    windowsCodePage,
                    EncoderFallback.ExceptionFallback,
                    DecoderFallback.ExceptionFallback);
            }
            catch
            {
                return false;
            }

            foreach (var item in strings)
            {
                if (string.IsNullOrEmpty(item))
                {
                    continue;
                }

                try
                {
                    _ = strictEnc.GetByteCount(item);
                }
                catch (EncoderFallbackException)
                {
                    offendingSample = item.Length > 64 ? item.Substring(0, 64) + "..." : item;
                    return false;
                }
            }

            return true;
        }

        internal readonly struct DestinationBaselineSnapshot
        {
            public bool ExistedAtPreflight { get; init; }
            public bool IsDirectoryCollision { get; init; }
            public bool HasIdentity { get; init; }
            public WindowsFileIdentity Identity { get; init; }
            public int IdentityError { get; init; }
            public bool HasParentIdentity { get; init; }
            public WindowsFileIdentity ParentDirectoryIdentity { get; init; }
            public int ParentIdentityError { get; init; }
        }

        internal readonly struct InspectedDependencySnapshot
        {
            public string FullPath { get; init; }
            public WindowsFileIdentity Identity { get; init; }
        }

        internal static DestinationBaselineSnapshot CaptureDestinationBaseline(string destPath)
        {
            var hasParent = false;
            var parentErr = 0;
            WindowsFileIdentity parentId = default;
            var parentDir = !string.IsNullOrWhiteSpace(destPath) ? Path.GetDirectoryName(destPath) : null;
            if (!string.IsNullOrEmpty(parentDir) && TryGetOpenFileIdentity(parentDir!, out var pId, out parentErr))
            {
                hasParent = true;
                parentId = pId;
            }

            if (!string.IsNullOrWhiteSpace(destPath) && Directory.Exists(destPath))
            {
                return new DestinationBaselineSnapshot
                {
                    ExistedAtPreflight = true,
                    IsDirectoryCollision = true,
                    HasIdentity = false,
                    HasParentIdentity = hasParent,
                    ParentDirectoryIdentity = parentId,
                    ParentIdentityError = parentErr,
                };
            }

            if (string.IsNullOrWhiteSpace(destPath) || !File.Exists(destPath))
            {
                return new DestinationBaselineSnapshot
                {
                    ExistedAtPreflight = false,
                    HasParentIdentity = hasParent,
                    ParentDirectoryIdentity = parentId,
                    ParentIdentityError = parentErr,
                };
            }

            if (TryGetOpenFileIdentity(destPath, out var id, out var err))
            {
                return new DestinationBaselineSnapshot
                {
                    ExistedAtPreflight = true,
                    HasIdentity = true,
                    Identity = id,
                    IdentityError = 0,
                    HasParentIdentity = hasParent,
                    ParentDirectoryIdentity = parentId,
                    ParentIdentityError = parentErr,
                };
            }

            if (err == 2 || err == 3)
            {
                return new DestinationBaselineSnapshot
                {
                    ExistedAtPreflight = false,
                    HasParentIdentity = hasParent,
                    ParentDirectoryIdentity = parentId,
                    ParentIdentityError = parentErr,
                };
            }

            return new DestinationBaselineSnapshot
            {
                ExistedAtPreflight = true,
                HasIdentity = false,
                IdentityError = err,
                HasParentIdentity = hasParent,
                ParentDirectoryIdentity = parentId,
                ParentIdentityError = parentErr,
            };
        }

        internal static bool VerifyParentDirectoryMatchesBaseline(
            string targetFilePath,
            DestinationBaselineSnapshot baseline,
            out CadApiResponse? error)
        {
            error = null;
            if (HasReparsePointOnExistingSegments(targetFilePath, out var repSeg, out var repErr) || repErr != null)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.InvalidPathPolicy,
                    repErr != null
                        ? $"Failed reparse-point safety check for '{targetFilePath}': {repErr}"
                        : $"Path '{targetFilePath}' traverses reparse point '{repSeg}', which is disallowed.",
                    400,
                    retryable: false,
                    outcome: "not_committed");
                return false;
            }

            if (!baseline.HasParentIdentity)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileModifiedConcurrently,
                    $"Parent directory identity for '{targetFilePath}' was not captured at preflight (win32:{baseline.ParentIdentityError}).",
                    409,
                    retryable: true,
                    outcome: "not_committed");
                return false;
            }

            var parentDir = Path.GetDirectoryName(targetFilePath);
            if (string.IsNullOrEmpty(parentDir) ||
                !TryGetOpenFileIdentity(parentDir!, out var currentParentId, out _))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileModifiedConcurrently,
                    $"Parent directory identity for '{targetFilePath}' could not be verified before publication.",
                    409,
                    retryable: true,
                    outcome: "not_committed");
                return false;
            }

            if (!currentParentId.SameFileAs(baseline.ParentDirectoryIdentity))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileModifiedConcurrently,
                    $"Parent directory for '{targetFilePath}' changed concurrently since preflight.",
                    409,
                    retryable: true,
                    outcome: "not_committed");
                return false;
            }

            return true;
        }

        internal static bool EvaluateDestinationBaseline(
            bool inPlace,
            bool overwrite,
            DestinationBaselineSnapshot baseline,
            string destPath,
            out bool publishReplace,
            out WindowsFileIdentity expectedIdentity,
            out DateTime expectedMtimeUtc,
            out CadApiResponse? error)
        {
            publishReplace = inPlace;
            expectedIdentity = default;
            expectedMtimeUtc = default;
            error = null;

            if (inPlace)
            {
                return true;
            }

            if (!overwrite && baseline.ExistedAtPreflight)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileAlreadyExists,
                    $"Destination DWG '{destPath}' already exists and overwrite is false.",
                    409,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            if (overwrite && baseline.ExistedAtPreflight)
            {
                publishReplace = true;
                if (!baseline.HasIdentity)
                {
                    if (baseline.IdentityError == ErrorSharingViolation)
                    {
                        error = CadApiResponse.Fail(
                            CadErrorCode.FileLocked,
                            $"Destination DWG '{destPath}' is currently locked by another process (win32:{baseline.IdentityError}).",
                            409,
                            retryable: true,
                            outcome: "not_started");
                        return false;
                    }

                    error = CadApiResponse.Fail(
                        CadErrorCode.FileModifiedConcurrently,
                        $"Could not capture destination file identity for '{destPath}' (win32:{baseline.IdentityError}).",
                        409,
                        retryable: true,
                        outcome: "not_started");
                    return false;
                }

                expectedIdentity = baseline.Identity;
                expectedMtimeUtc = baseline.Identity.LastWriteUtc;
                return true;
            }

            publishReplace = false;
            return true;
        }

        internal static bool VerifyAllInspectedDependenciesUnchanged(
            IReadOnlyList<InspectedDependencySnapshot> dependencies,
            out string? changedPath)
        {
            changedPath = null;
            if (dependencies == null)
            {
                return true;
            }

            foreach (var dep in dependencies)
            {
                if (!VerifyLoadedPathMatchesSnapshot(dep.FullPath, dep.Identity))
                {
                    changedPath = dep.FullPath;
                    return false;
                }
            }

            return true;
        }

        public static bool TryValidateChildCandidateBeforeProbe(
            string parentDir,
            string savedPath,
            out string? validatedCandidate,
            out bool policyRejected,
            out string? policyReason)
        {
            validatedCandidate = null;
            policyRejected = false;
            policyReason = null;

            if (string.IsNullOrWhiteSpace(savedPath))
            {
                return false;
            }

            try
            {
                if (Path.IsPathRooted(savedPath))
                {
                    if (!TryValidateLocalDwgPath(savedPath, out var validRooted, out var err, "childXrefPath"))
                    {
                        policyRejected = true;
                        policyReason = err?.Message;
                        return false;
                    }

                    validatedCandidate = validRooted;
                    return true;
                }

                if (!string.IsNullOrEmpty(parentDir))
                {
                    var anchored = Path.GetFullPath(savedPath, parentDir);
                    if (!TryValidateLocalDwgPath(anchored, out var validAnchored, out var err, "childXrefPath"))
                    {
                        policyRejected = true;
                        policyReason = err?.Message;
                        return false;
                    }

                    validatedCandidate = validAnchored;
                    return true;
                }
            }
            catch (Exception ex)
            {
                policyRejected = true;
                policyReason = ex.Message;
                return false;
            }

            return false;
        }

        public static IReadOnlyList<string> EnumerateAnchoredFontCandidates(
            string fontFile,
            string originalSourceDir)
        {
            var results = new List<string>();
            if (string.IsNullOrWhiteSpace(fontFile))
            {
                return results;
            }

            try
            {
                var trimmed = fontFile.Trim();
                var hasExt = !string.IsNullOrEmpty(Path.GetExtension(trimmed));
                if (Path.IsPathRooted(trimmed))
                {
                    if (!hasExt)
                    {
                        results.Add(trimmed + ".shx");
                    }

                    results.Add(trimmed);
                    return results;
                }

                if (!string.IsNullOrEmpty(originalSourceDir))
                {
                    var baseAnchored = Path.GetFullPath(trimmed, originalSourceDir);
                    if (!hasExt)
                    {
                        results.Add(baseAnchored + ".shx");
                    }

                    results.Add(baseAnchored);
                }
            }
            catch
            {
                // Best-effort candidate generation; caller falls back to AutoCAD FindFile.
            }

            return results;
        }

        public static CadDwgFontIssueInfo ClassifyUnresolvedTtfFallback(
            string styleName,
            string fontKind,
            string fontFile,
            string? typeFace,
            bool isGdiInstalled,
            string missingDetail)
        {
            if (string.Equals(fontKind, "ttf", StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(typeFace) &&
                isGdiInstalled)
            {
                return new CadDwgFontIssueInfo
                {
                    StyleName = styleName,
                    FontKind = fontKind,
                    RequestedFont = fontFile,
                    IssueStatus = "indeterminate",
                    ResolvedPath = null,
                    Detail = $"Font file '{fontFile}' could not be located directly, though Windows TypeFace '{typeFace}' is registered; exact substitution could not be verified.",
                };
            }

            return new CadDwgFontIssueInfo
            {
                StyleName = styleName,
                FontKind = fontKind,
                RequestedFont = fontFile,
                IssueStatus = "missing",
                ResolvedPath = null,
                Detail = missingDetail,
            };
        }

        internal static bool VerifyInPlaceSourceMatchesPreQueueBaseline(
            DestinationBaselineSnapshot baseline,
            WindowsFileIdentity snapshotIdentity,
            string sourcePath,
            out CadApiResponse? error)
        {
            error = null;
            if (!baseline.ExistedAtPreflight)
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileNotFound,
                    $"Source DWG '{sourcePath}' did not exist at pre-queue baseline.",
                    404,
                    retryable: false,
                    outcome: "not_started");
                return false;
            }

            if (!baseline.HasIdentity)
            {
                if (baseline.IdentityError == ErrorSharingViolation)
                {
                    error = CadApiResponse.Fail(
                        CadErrorCode.FileLocked,
                        $"Source DWG '{sourcePath}' was locked by another process at pre-queue baseline (win32:{baseline.IdentityError}).",
                        409,
                        retryable: true,
                        outcome: "not_started");
                    return false;
                }

                error = CadApiResponse.Fail(
                    CadErrorCode.FileModifiedConcurrently,
                    $"Could not verify pre-queue identity for in-place recovery of '{sourcePath}' (win32:{baseline.IdentityError}).",
                    409,
                    retryable: true,
                    outcome: "not_started");
                return false;
            }

            if (!snapshotIdentity.Equals(baseline.Identity))
            {
                error = CadApiResponse.Fail(
                    CadErrorCode.FileModifiedConcurrently,
                    $"Source DWG '{sourcePath}' changed on disk while queued for in-place recovery.",
                    409,
                    retryable: true,
                    outcome: "not_started");
                return false;
            }

            return true;
        }

        internal static bool TryResolveAnchoredChildPathForEdgeCheck(
            string parentDir,
            string savedPath,
            out string? resolvedPath,
            out bool policyRejected)
        {
            resolvedPath = null;
            policyRejected = false;
            if (!TryValidateChildCandidateBeforeProbe(
                parentDir,
                savedPath,
                out var candidate,
                out policyRejected,
                out _))
            {
                return false;
            }

            if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
            {
                resolvedPath = candidate;
                return true;
            }

            return false;
        }

        private static bool TryGetIdentityFromHandle(
            SafeFileHandle handle,
            long streamLength,
            out WindowsFileIdentity identity,
            out string? error)
        {
            identity = default;
            error = null;
            if (!GetFileInformationByHandle(handle, out var info))
            {
                var err = Marshal.GetLastWin32Error();
                error = $"win32:{err} ({new Win32Exception(err).Message})";
                return false;
            }

            var fileTime = ((long)info.ftLastWriteTime.dwHighDateTime << 32) | (uint)info.ftLastWriteTime.dwLowDateTime;
            identity = new WindowsFileIdentity(
                info.dwVolumeSerialNumber,
                info.nFileIndexHigh,
                info.nFileIndexLow,
                streamLength,
                DateTime.FromFileTimeUtc(fileTime));
            return true;
        }

        private const int GetFileExInfoStandard = 0;

        [StructLayout(LayoutKind.Sequential)]
        private struct FILETIME
        {
            public int dwLowDateTime;
            public int dwHighDateTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BY_HANDLE_FILE_INFORMATION
        {
            public uint dwFileAttributes;
            public FILETIME ftCreationTime;
            public FILETIME ftLastAccessTime;
            public FILETIME ftLastWriteTime;
            public uint dwVolumeSerialNumber;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
            public uint nNumberOfLinks;
            public uint nFileIndexHigh;
            public uint nFileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WIN32_FILE_ATTRIBUTE_DATA
        {
            public uint dwFileAttributes;
            public FILETIME ftCreationTime;
            public FILETIME ftLastAccessTime;
            public FILETIME ftLastWriteTime;
            public uint nFileSizeHigh;
            public uint nFileSizeLow;
        }

        [DllImport("kernel32.dll")]
        private static extern uint GetACP();

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsValidCodePage(uint codePage);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(
            SafeFileHandle hFile,
            out BY_HANDLE_FILE_INFORMATION lpFileInformation);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern SafeFileHandle CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileAttributesExW(
            string lpFileName,
            int fInfoLevelId,
            out WIN32_FILE_ATTRIBUTE_DATA lpFileInformation);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool MoveFileExW(
            string lpExistingFileName,
            string lpNewFileName,
            uint dwFlags);
    }
}
