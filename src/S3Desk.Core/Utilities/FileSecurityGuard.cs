using System.Security.Cryptography;
using System.Text;
using S3Desk.Core.Models;

namespace S3Desk.Core.Utilities;

public static class FileSecurityGuard
{
    private static readonly HashSet<string> RasterImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".jfif", ".gif", ".webp", ".bmp", ".ico"
    };

    private static readonly HashSet<string> AllowedExternalDocumentExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Modern macro-free documents & ebooks
        ".pdf", ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".rtf", ".epub", ".pages", ".numbers", ".key",
        // Audio & Video media
        ".mp4", ".m4v", ".mkv", ".mov", ".avi", ".webm", ".wmv", ".mp3", ".wav", ".flac", ".aac", ".ogg", ".m4a", ".opus",
        // Archives & Data formats
        ".zip", ".tar", ".gz", ".tgz", ".7z", ".rar", ".bz2", ".xz", ".zst", ".parquet", ".avro", ".sqlite", ".db",
        // High-precision / raw imaging opened in specialized viewers
        ".tif", ".tiff", ".avif", ".heic", ".heif", ".psd"
    };

    private static readonly HashSet<string> SafeInAppTextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".log", ".md", ".markdown", ".json", ".jsonl", ".ndjson", ".xml", ".yaml", ".yml",
        ".toml", ".ini", ".cfg", ".conf", ".env", ".csv", ".tsv", ".sql", ".css", ".scss", ".less",
        ".cs", ".fs", ".ts", ".tsx", ".jsx", ".go", ".rs", ".java", ".kt", ".c", ".h", ".cpp", ".hpp",
        ".graphql", ".proto", ".dockerfile", ".gitignore", ".editorconfig", ".props", ".targets",
        ".csproj", ".sln", ".axaml", ".xaml", ".tf", ".hcl"
    };

    private static readonly HashSet<string> ActiveContentTier2Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".xhtml", ".mhtml", ".mht", ".svg", ".svgz", ".swf",
        ".doc", ".xls", ".ppt", ".dot", ".xlt", ".pot",
        ".docm", ".xlsm", ".pptm", ".dotm", ".xltm", ".potm", ".ppam", ".xlam", ".sldm", ".docb",
        ".one", ".onetoc2", ".chm", ".url", ".webloc", ".desktop", ".inetloc",
        ".searchconnector-ms", ".library-ms", ".search-ms", ".rdp",
        ".iso", ".img", ".vhd", ".vhdx", ".vmdk", ".ova", ".cab", ".iqy", ".slk"
    };

    private static readonly HashSet<string> ExecutableTier3Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".sys", ".drv", ".ocx", ".msi", ".msp", ".mst",
        ".msix", ".msixbundle", ".appx", ".appxbundle", ".appinstaller",
        ".bat", ".cmd", ".ps1", ".ps2", ".psm1", ".psd1", ".ps1xml", ".vbs", ".vbe", ".vb", ".vba",
        ".js", ".jse", ".mjs", ".cjs", ".wsf", ".wsh", ".wsc", ".sct", ".hta", ".scr", ".com", ".pif", ".cpl",
        ".lnk", ".reg", ".inf", ".jar", ".jnlp", ".class",
        ".sh", ".bash", ".zsh", ".csh", ".ksh", ".command", ".py", ".pyw", ".rb", ".php", ".pl",
        ".app", ".dmg", ".pkg", ".deb", ".rpm", ".appimage", ".apk", ".ipa",
        ".workflow", ".terminal", ".scpt",
        ".so", ".dylib", ".elf", ".run", ".out", ".application", ".gadget",
        ".msc", ".scf", ".ade", ".adp", ".appref-ms", ".diagcab", ".msu", ".settingcontent-ms"
    };

    private static readonly HashSet<string> ReadableSourceEvenIfRestricted = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html", ".htm", ".xhtml", ".mhtml", ".mht", ".svg", ".url", ".webloc", ".desktop",
        ".bat", ".cmd", ".ps1", ".psm1", ".psd1", ".vbs", ".js", ".mjs", ".cjs", ".wsf", ".hta",
        ".reg", ".inf", ".sh", ".bash", ".zsh", ".csh", ".ksh", ".command", ".py", ".rb", ".php", ".pl"
    };

    private static readonly HashSet<string> DecoyBenignExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".pdf", ".doc", ".docx",
        ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".csv", ".mp3", ".mp4", ".zip"
    };

    private static readonly HashSet<string> WindowsReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static bool IsSafeRasterImageExtension(string? keyOrFileName)
    {
        var ext = ExtractNormalizedExtension(keyOrFileName);
        return !string.IsNullOrEmpty(ext) && RasterImageExtensions.Contains(ext);
    }

    public static bool IsGlacierArchivedStorageClass(string? storageClass, bool skipGlacierIr = true)
    {
        if (string.IsNullOrWhiteSpace(storageClass))
        {
            return false;
        }

        var sc = storageClass.Trim();
        if (sc.Equals("GLACIER", StringComparison.OrdinalIgnoreCase) ||
            sc.Equals("DEEP_ARCHIVE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return skipGlacierIr && sc.Equals("GLACIER_IR", StringComparison.OrdinalIgnoreCase);
    }

    public static FileSecurityAssessment AssessObject(string objectKey, long sizeBytes = 0)
    {
        var rawFileName = ExtractLeafFileName(objectKey);
        var warnings = new List<string>();

        var hasBidi = ContainsBidiOrSpoofingControlChars(rawFileName);
        if (hasBidi)
        {
            warnings.Add("Filename contains Unicode bidirectional override (RLO/Bidi) or control characters often used to disguise malicious extensions.");
        }

        var cleanedForExt = StripControlAndBidiChars(rawFileName).TrimEnd(' ', '.');
        var rawExt = Path.GetExtension(cleanedForExt);
        // Compute the EXACT extension that BuildSafeTempFilePath would write to disk so stripped characters (e.g. ".bat!") can never bypass Gate 1
        var sanitizedExt = string.IsNullOrEmpty(rawExt)
            ? string.Empty
            : "." + SanitizeIdentifierSegment(rawExt.TrimStart('.'), maxLength: 16);
        if (sanitizedExt == ".")
        {
            sanitizedExt = string.Empty;
        }

        var extMutatedBySanitizer = !string.Equals(rawExt, sanitizedExt, StringComparison.OrdinalIgnoreCase);
        if (extMutatedBySanitizer)
        {
            warnings.Add($"Filename extension '{rawExt}' contains unusual characters that sanitize to '{sanitizedExt}'. External OS launch is blocked.");
        }

        var ext = !string.IsNullOrEmpty(sanitizedExt) ? sanitizedExt : rawExt;

        var hasDoubleExt = false;
        if (!string.IsNullOrEmpty(rawExt))
        {
            var withoutLastExt = cleanedForExt[..^rawExt.Length].TrimEnd(' ', '.');
            var prevExt = Path.GetExtension(withoutLastExt);
            var isDangerousFinal = ExecutableTier3Extensions.Contains(rawExt) ||
                                   ActiveContentTier2Extensions.Contains(rawExt) ||
                                   ExecutableTier3Extensions.Contains(sanitizedExt) ||
                                   ActiveContentTier2Extensions.Contains(sanitizedExt);
            if (!string.IsNullOrEmpty(prevExt) &&
                DecoyBenignExtensions.Contains(prevExt) &&
                isDangerousFinal)
            {
                hasDoubleExt = true;
                warnings.Add($"Suspicious double extension detected ('{prevExt}{ext}'): file appears to masquerade as '{prevExt}' while actually being '{ext}'.");
            }
        }

        FileRiskTier tier;
        var isExec = (!string.IsNullOrEmpty(rawExt) && ExecutableTier3Extensions.Contains(rawExt)) ||
                     (!string.IsNullOrEmpty(sanitizedExt) && ExecutableTier3Extensions.Contains(sanitizedExt));
        var isActive = (!string.IsNullOrEmpty(rawExt) && ActiveContentTier2Extensions.Contains(rawExt)) ||
                       (!string.IsNullOrEmpty(sanitizedExt) && ActiveContentTier2Extensions.Contains(sanitizedExt));
        var isRaster = !extMutatedBySanitizer && !string.IsNullOrEmpty(ext) && RasterImageExtensions.Contains(ext);
        var isSafeText = !extMutatedBySanitizer && !string.IsNullOrEmpty(ext) && SafeInAppTextExtensions.Contains(ext);
        var isAllowlistedExternal = !extMutatedBySanitizer && !string.IsNullOrEmpty(ext) && AllowedExternalDocumentExtensions.Contains(ext);

        if (isExec)
        {
            tier = FileRiskTier.ExecutableBlocked;
            warnings.Add($"Executable or script file ('{ext}') is strictly blocked from Click-to-Open to prevent Remote Code Execution.");
        }
        else if (isActive)
        {
            tier = FileRiskTier.ActiveContentRestricted;
            warnings.Add($"Active web/macro/container file ('{ext}') can execute scripts, macros, or leak network credentials if opened externally.");
        }
        else if (isRaster || isSafeText)
        {
            tier = FileRiskTier.SafeInApp;
        }
        else
        {
            tier = FileRiskTier.DocumentExternalWithGuard;
        }

        // Strict allowlist-only external OS launch: Bidi spoofing, double extensions, mutated extensions, and unlisted extensions are NEVER shell-launched
        var canOpenExternally = tier == FileRiskTier.DocumentExternalWithGuard &&
                                isAllowlistedExternal &&
                                !hasBidi &&
                                !hasDoubleExt &&
                                !extMutatedBySanitizer;
        var isReadableText = isSafeText || (!string.IsNullOrEmpty(ext) && ReadableSourceEvenIfRestricted.Contains(ext));
        var canOpenInApp = true; // Every file can safely be inspected in-app as Image, Read-Only Source, or Hex Dump

        if (sizeBytes < 0)
        {
            warnings.Add("Object reported negative content length.");
        }

        return new FileSecurityAssessment(
            Tier: tier,
            EffectiveExtension: ext,
            HasBidiSpoofing: hasBidi,
            HasDoubleExtensionSpoofing: hasDoubleExt,
            IsRasterImage: isRaster,
            IsReadableText: isReadableText,
            CanOpenInApp: canOpenInApp,
            CanOpenExternally: canOpenExternally,
            Warnings: warnings);
    }

    public static string BuildSafeTempFilePath(string sessionRootDir, string objectKey)
    {
        var fullRoot = Path.GetFullPath(sessionRootDir);
        if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
        {
            fullRoot += Path.DirectorySeparatorChar;
        }

        var rawLeaf = StripControlAndBidiChars(ExtractLeafFileName(objectKey)).Trim(' ', '.');
        var rawExt = Path.GetExtension(rawLeaf);
        var rawStem = string.IsNullOrEmpty(rawExt) ? rawLeaf : rawLeaf[..^rawExt.Length];

        var safeStem = SanitizeIdentifierSegment(rawStem, maxLength: 56);
        if (string.IsNullOrEmpty(safeStem) || WindowsReservedDeviceNames.Contains(safeStem))
        {
            safeStem = string.IsNullOrEmpty(safeStem) ? "object" : "file_" + safeStem;
        }

        var safeExt = string.IsNullOrEmpty(rawExt)
            ? string.Empty
            : "." + SanitizeIdentifierSegment(rawExt.TrimStart('.'), maxLength: 16);

        if (safeExt == ".")
        {
            safeExt = string.Empty;
        }

        // Defense-in-depth: refuse to ever materialize a Tier 2 / Tier 3 executable or active extension in temp-open
        if (!string.IsNullOrEmpty(safeExt) &&
            (ExecutableTier3Extensions.Contains(safeExt) || ActiveContentTier2Extensions.Contains(safeExt)))
        {
            throw new UnauthorizedAccessException($"Blocked staging dangerous extension '{safeExt}' for external open.");
        }

        var randomPrefix = Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        var finalName = $"{randomPrefix}_{safeStem}{safeExt}";
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, finalName));

        if (!candidate.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"Blocked potential path traversal while staging temp file for key '{objectKey}'.");
        }

        return candidate;
    }

    /// <summary>
    /// Safely resolves a relative S3 key/subpath inside a local destination root directory
    /// (for Sync downloads, Mirror deletes, and recursive folder downloads).
    /// Strictly blocks path traversal (".."), absolute/UNC paths, drive prefixes ("C:"),
    /// control/Bidi characters, invalid filename characters, and Windows reserved device names.
    /// </summary>
    public static string ResolveSafeLocalSubPath(string rootDirectory, string relativeS3Path)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory))
        {
            throw new ArgumentException("Root directory is required.", nameof(rootDirectory));
        }

        if (string.IsNullOrWhiteSpace(relativeS3Path))
        {
            throw new UnauthorizedAccessException("Refused empty relative path.");
        }

        var fullRoot = Path.GetFullPath(rootDirectory);
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;

        var normalized = relativeS3Path.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.StartsWith("//", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException($"Blocked absolute or UNC path from S3 key '{relativeS3Path}'.");
        }

        var rawSegments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            throw new UnauthorizedAccessException($"Refused empty S3 path '{relativeS3Path}'.");
        }

        var safeSegments = new List<string>(rawSegments.Length);
        foreach (var rawSeg in rawSegments)
        {
            var seg = StripControlAndBidiChars(rawSeg).Trim();
            var trimmedSeg = seg.TrimEnd(' ', '.');
            if (string.IsNullOrEmpty(trimmedSeg) || seg == "." || seg == ".." || trimmedSeg == "." || trimmedSeg == "..")
            {
                throw new UnauthorizedAccessException($"Blocked path traversal segment '{rawSeg}' in S3 key '{relativeS3Path}'.");
            }

            if (seg.Contains(':') || seg.IndexOfAny(['<', '>', '"', '|', '?', '*']) >= 0)
            {
                throw new UnauthorizedAccessException($"Blocked unsafe path characters in segment '{rawSeg}' of S3 key '{relativeS3Path}'.");
            }

            // Guard Windows reserved device names (e.g. CON, NUL, COM1, CON.txt)
            var stem = Path.GetFileNameWithoutExtension(trimmedSeg);
            if (WindowsReservedDeviceNames.Contains(trimmedSeg) || WindowsReservedDeviceNames.Contains(stem))
            {
                throw new UnauthorizedAccessException($"Blocked Windows reserved device name '{rawSeg}' in S3 key '{relativeS3Path}'.");
            }

            safeSegments.Add(seg);
        }

        var combined = Path.GetFullPath(Path.Combine([fullRoot, .. safeSegments]));
        if (!combined.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"Blocked path escape outside destination root for S3 key '{relativeS3Path}'.");
        }

        return combined;
    }

    /// <summary>
    /// On Windows NTFS, attaches the Internet Zone (ZoneId=3) Alternate Data Stream (:Zone.Identifier)
    /// so Windows SmartScreen and Office Protected View treat downloaded cloud objects as untrusted.
    /// Best-effort: silently skips on non-Windows platforms or non-NTFS drives.
    /// </summary>
    public static void TryWriteMarkOfTheWeb(string localFilePath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(localFilePath))
        {
            return;
        }

        try
        {
            var adsPath = $"{localFilePath}:Zone.Identifier";
            File.WriteAllText(adsPath, "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
        catch
        {
            // Non-NTFS volumes (FAT32/exFAT/network shares) do not support ADS
        }
    }

    public static DetectedPayloadKind DetectPayloadKind(ReadOnlySpan<byte> headerBytes)
    {
        if (headerBytes.Length == 0)
        {
            return DetectedPayloadKind.Unknown;
        }

        // PE executable (Windows .exe / .dll / .scr / .sys): "MZ"
        if (headerBytes.Length >= 2 && headerBytes[0] == 0x4D && headerBytes[1] == 0x5A)
        {
            return DetectedPayloadKind.PeExecutable;
        }

        // ELF executable (Linux): 7F 45 4C 46
        if (headerBytes.Length >= 4 &&
            headerBytes[0] == 0x7F && headerBytes[1] == 0x45 && headerBytes[2] == 0x4C && headerBytes[3] == 0x46)
        {
            return DetectedPayloadKind.ElfExecutable;
        }

        // Mach-O / Fat Universal binary (macOS)
        if (headerBytes.Length >= 4)
        {
            uint magic = ((uint)headerBytes[0] << 24) | ((uint)headerBytes[1] << 16) | ((uint)headerBytes[2] << 8) | headerBytes[3];
            if (magic is 0xFEEDFACE or 0xFEEDFACF or 0xCEFAEDFE or 0xCFFAEDFE or 0xCAFEBABE or 0xBEBAFECA)
            {
                return DetectedPayloadKind.MachOExecutable;
            }
        }

        // Windows Shortcut (.lnk): 4C 00 00 00 01 14 02 00
        if (headerBytes.Length >= 8 &&
            headerBytes[0] == 0x4C && headerBytes[1] == 0x00 && headerBytes[2] == 0x00 && headerBytes[3] == 0x00 &&
            headerBytes[4] == 0x01 && headerBytes[5] == 0x14 && headerBytes[6] == 0x02 && headerBytes[7] == 0x00)
        {
            return DetectedPayloadKind.WindowsShortcutLnk;
        }

        // Unix script shebang: "#!"
        if (headerBytes.Length >= 2 && headerBytes[0] == (byte)'#' && headerBytes[1] == (byte)'!')
        {
            return DetectedPayloadKind.ScriptShebang;
        }

        // Raster images: PNG, JPEG, GIF, WEBP, BMP, ICO
        if ((headerBytes.Length >= 8 &&
             headerBytes[0] == 0x89 && headerBytes[1] == 0x50 && headerBytes[2] == 0x4E && headerBytes[3] == 0x47 &&
             headerBytes[4] == 0x0D && headerBytes[5] == 0x0A && headerBytes[6] == 0x1A && headerBytes[7] == 0x0A) ||
            (headerBytes.Length >= 3 && headerBytes[0] == 0xFF && headerBytes[1] == 0xD8 && headerBytes[2] == 0xFF) ||
            (headerBytes.Length >= 6 && headerBytes[0] == (byte)'G' && headerBytes[1] == (byte)'I' && headerBytes[2] == (byte)'F' && headerBytes[3] == (byte)'8') ||
            (headerBytes.Length >= 12 &&
             headerBytes[0] == (byte)'R' && headerBytes[1] == (byte)'I' && headerBytes[2] == (byte)'F' && headerBytes[3] == (byte)'F' &&
             headerBytes[8] == (byte)'W' && headerBytes[9] == (byte)'E' && headerBytes[10] == (byte)'B' && headerBytes[11] == (byte)'P') ||
            (headerBytes.Length >= 2 && headerBytes[0] == (byte)'B' && headerBytes[1] == (byte)'M') ||
            (headerBytes.Length >= 4 && headerBytes[0] == 0x00 && headerBytes[1] == 0x00 && headerBytes[2] == 0x01 && headerBytes[3] == 0x00))
        {
            return DetectedPayloadKind.RasterImage;
        }

        // PDF: "%PDF-"
        if (headerBytes.Length >= 5 &&
            headerBytes[0] == (byte)'%' && headerBytes[1] == (byte)'P' && headerBytes[2] == (byte)'D' && headerBytes[3] == (byte)'F' && headerBytes[4] == (byte)'-')
        {
            return DetectedPayloadKind.Pdf;
        }

        // ZIP / DOCX / XLSX / PPTX: PK\x03\x04
        if (headerBytes.Length >= 4 &&
            headerBytes[0] == 0x50 && headerBytes[1] == 0x4B && (headerBytes[2] == 0x03 || headerBytes[2] == 0x05 || headerBytes[2] == 0x07))
        {
            return DetectedPayloadKind.ZipOrOfficeOpenXml;
        }

        // Legacy OLE Compound (DOC/XLS/PPT/MSI): D0 CF 11 E0 A1 B1 1A E1
        if (headerBytes.Length >= 8 &&
            headerBytes[0] == 0xD0 && headerBytes[1] == 0xCF && headerBytes[2] == 0x11 && headerBytes[3] == 0xE0 &&
            headerBytes[4] == 0xA1 && headerBytes[5] == 0xB1 && headerBytes[6] == 0x1A && headerBytes[7] == 0xE1)
        {
            return DetectedPayloadKind.OleCompound;
        }

        // MP4 / MOV / AVIF (ISO BMFF "ftyp")
        if (headerBytes.Length >= 12 &&
            headerBytes[4] == (byte)'f' && headerBytes[5] == (byte)'t' && headerBytes[6] == (byte)'y' && headerBytes[7] == (byte)'p')
        {
            var brand = Encoding.ASCII.GetString(headerBytes.Slice(8, 4));
            if (brand.Equals("avif", StringComparison.OrdinalIgnoreCase) || brand.Equals("avis", StringComparison.OrdinalIgnoreCase))
            {
                return DetectedPayloadKind.RasterImage;
            }

            return DetectedPayloadKind.Media;
        }

        // Sniff active HTML/SVG/Script text preamble & shebang across up to 4 KB (skip optional UTF-8 BOM & leading whitespace)
        var probeLen = Math.Min(headerBytes.Length, 4096);
        var textProbe = Encoding.UTF8.GetString(headerBytes[..probeLen])
            .TrimStart('\uFEFF', ' ', '\t', '\r', '\n');

        if (textProbe.StartsWith("#!", StringComparison.Ordinal))
        {
            return DetectedPayloadKind.ScriptShebang;
        }

        if (textProbe.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) ||
            textProbe.StartsWith("<html", StringComparison.OrdinalIgnoreCase) ||
            textProbe.StartsWith("<script", StringComparison.OrdinalIgnoreCase) ||
            textProbe.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
            textProbe.Contains("<script", StringComparison.OrdinalIgnoreCase) ||
            (textProbe.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) &&
             textProbe.Contains("<svg", StringComparison.OrdinalIgnoreCase)) ||
            (textProbe.StartsWith("<!--", StringComparison.Ordinal) &&
             (textProbe.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
              textProbe.Contains("<svg", StringComparison.OrdinalIgnoreCase) ||
              textProbe.Contains("<!doctype html", StringComparison.OrdinalIgnoreCase))))
        {
            return DetectedPayloadKind.HtmlOrSvg;
        }

        return DetectedPayloadKind.Unknown;
    }

    public static PayloadValidationResult ValidatePayloadForExternalOpen(
        string objectKey,
        ReadOnlySpan<byte> headerBytes,
        bool allowSafeInAppExternal = false)
    {
        var assessment = AssessObject(objectKey);
        var permitted = assessment.CanOpenExternally ||
                        (allowSafeInAppExternal && assessment.Tier == FileRiskTier.SafeInApp && !assessment.HasBidiSpoofing && !assessment.HasDoubleExtensionSpoofing);
        if (!permitted)
        {
            return new PayloadValidationResult(
                false,
                DetectPayloadKind(headerBytes),
                $"Extension '{assessment.EffectiveExtension}' is not permitted for external OS launch (Tier: {assessment.Tier}).");
        }

        var detected = DetectPayloadKind(headerBytes);
        switch (detected)
        {
            case DetectedPayloadKind.PeExecutable:
            case DetectedPayloadKind.ElfExecutable:
            case DetectedPayloadKind.MachOExecutable:
            case DetectedPayloadKind.WindowsShortcutLnk:
            case DetectedPayloadKind.ScriptShebang:
                return new PayloadValidationResult(
                    false,
                    detected,
                    $"SECURITY BLOCK: File '{ExtractLeafFileName(objectKey)}' claims extension '{assessment.EffectiveExtension}', but its actual binary signature is {detected}. Opening was aborted to prevent masquerading RCE.");

            case DetectedPayloadKind.HtmlOrSvg:
                return new PayloadValidationResult(
                    false,
                    detected,
                    $"SECURITY BLOCK: File '{ExtractLeafFileName(objectKey)}' contains active HTML/SVG markup under extension '{assessment.EffectiveExtension}'. Inspect safely inside S3Desk instead.");

            default:
                if (assessment.EffectiveExtension.Equals(".pdf", StringComparison.OrdinalIgnoreCase) &&
                    headerBytes.Length >= 5 &&
                    detected != DetectedPayloadKind.Pdf)
                {
                    return new PayloadValidationResult(
                        false,
                        detected,
                        $"SECURITY BLOCK: File claims '.pdf' extension but does not start with a valid '%PDF-' header (detected: {detected}).");
                }

                return new PayloadValidationResult(true, detected, null);
        }
    }

    public static string ExtractNormalizedExtension(string? keyOrFileName)
    {
        if (string.IsNullOrWhiteSpace(keyOrFileName))
        {
            return string.Empty;
        }

        var leaf = StripControlAndBidiChars(ExtractLeafFileName(keyOrFileName)).TrimEnd(' ', '.');
        return Path.GetExtension(leaf);
    }

    public static string ExtractLeafFileName(string? objectKey)
    {
        if (string.IsNullOrEmpty(objectKey))
        {
            return string.Empty;
        }

        var normalized = objectKey.Replace('\\', '/').TrimEnd('/');
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
    }

    public static bool ContainsBidiOrSpoofingControlChars(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        foreach (var ch in text)
        {
            if (ch < 0x20 || ch == 0x7F || IsBidiControlChar(ch))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBidiControlChar(char ch) => ch is
        >= '\u202A' and <= '\u202E' or
        >= '\u2066' and <= '\u2069' or
        '\u200B' or '\u200C' or '\u200D' or '\u200E' or '\u200F' or
        '\u2060' or '\uFEFF' or '\u061C';

    private static string StripControlAndBidiChars(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch >= 0x20 && ch != 0x7F && !IsBidiControlChar(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private static string SanitizeIdentifierSegment(string input, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(input.Length, maxLength));
        foreach (var ch in input)
        {
            if (sb.Length >= maxLength)
            {
                break;
            }

            if ((ch >= 'a' && ch <= 'z') ||
                (ch >= 'A' && ch <= 'Z') ||
                (ch >= '0' && ch <= '9') ||
                ch is '_' or '-' or '.')
            {
                sb.Append(ch);
            }
            else if (ch == ' ')
            {
                sb.Append('_');
            }
        }

        return sb.ToString().Trim('.');
    }
}
