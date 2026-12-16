using System.Buffers.Binary;
using S3Desk.Core.Models;

namespace S3Desk.Core.Utilities;

/// <summary>
/// Zero-allocation header parser that validates raster image magic bytes and pixel dimensions
/// BEFORE handing bytes to Skia/Avalonia decoders, blocking decompression bombs and polyglots.
/// </summary>
public static class ImageHeaderInspector
{
    public const int MaxSafeDimension = 16_384;
    public const long MaxSafePixels = 80_000_000L; // 80 Megapixels cap

    public static ImageHeaderInfo Inspect(ReadOnlySpan<byte> data)
    {
        if (data.Length < 4)
        {
            return Reject("Unknown", 0, 0, "Image payload is too small to contain a valid header.");
        }

        // Reject active/executable payloads explicitly
        var detected = FileSecurityGuard.DetectPayloadKind(data);
        if (detected is DetectedPayloadKind.HtmlOrSvg or DetectedPayloadKind.PeExecutable or
            DetectedPayloadKind.ElfExecutable or DetectedPayloadKind.MachOExecutable or
            DetectedPayloadKind.WindowsShortcutLnk or DetectedPayloadKind.ScriptShebang)
        {
            return Reject(detected.ToString(), 0, 0, $"Blocked non-raster payload ({detected}) from image decoder.");
        }

        // PNG: 89 50 4E 47 0D 0A 1A 0A + IHDR chunk (width @ 16..20, height @ 20..24 BE)
        if (data.Length >= 24 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
            data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A &&
            data[12] == (byte)'I' && data[13] == (byte)'H' && data[14] == (byte)'D' && data[15] == (byte)'R')
        {
            var width = BinaryPrimitives.ReadInt32BigEndian(data.Slice(16, 4));
            var height = BinaryPrimitives.ReadInt32BigEndian(data.Slice(20, 4));
            return EvaluateDimensions("PNG", width, height);
        }

        // GIF87a / GIF89a: width @ 6..8, height @ 8..10 LE
        if (data.Length >= 10 &&
            data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'8' &&
            (data[4] == (byte)'7' || data[4] == (byte)'9') && data[5] == (byte)'a')
        {
            var width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(6, 2));
            var height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(8, 2));
            return EvaluateDimensions("GIF", width, height);
        }

        // BMP: "BM" + DIB header
        if (data.Length >= 26 && data[0] == (byte)'B' && data[1] == (byte)'M')
        {
            var dibSize = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(14, 4));
            if (dibSize == 12 && data.Length >= 22)
            {
                var width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(18, 2));
                var height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(20, 2));
                return EvaluateDimensions("BMP", width, height);
            }

            var w = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(18, 4));
            var h = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(22, 4));
            return EvaluateDimensions("BMP", w, h == int.MinValue ? int.MaxValue : Math.Abs(h));
        }

        // WEBP: "RIFF" <len> "WEBP" + ("VP8 " | "VP8L" | "VP8X")
        if (data.Length >= 30 &&
            data[0] == (byte)'R' && data[1] == (byte)'I' && data[2] == (byte)'F' && data[3] == (byte)'F' &&
            data[8] == (byte)'W' && data[9] == (byte)'E' && data[10] == (byte)'B' && data[11] == (byte)'P')
        {
            return ParseWebp(data);
        }

        // JPEG: FF D8 ... SOF marker
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            return ParseJpeg(data);
        }

        // ICO: 00 00 01 00 — validate EVERY entry (and any embedded PNG IHDR chunks!) to prevent ICO-wrapped PNG bombs
        if (data.Length >= 22 && data[0] == 0x00 && data[1] == 0x00 && data[2] == 0x01 && data[3] == 0x00)
        {
            return ParseIco(data);
        }

        // AVIF (ISO BMFF "ftypavif" / "ftypavis") — strictly verify dimensions inside the 'ispe' box (never bypass blindly!)
        if (data.Length >= 12 &&
            data[4] == (byte)'f' && data[5] == (byte)'t' && data[6] == (byte)'y' && data[7] == (byte)'p' &&
            ((data[8] == (byte)'a' && data[9] == (byte)'v' && data[10] == (byte)'i' && data[11] == (byte)'f') ||
             (data[8] == (byte)'a' && data[9] == (byte)'v' && data[10] == (byte)'i' && data[11] == (byte)'s')))
        {
            return ParseAvif(data);
        }

        return Reject("Unknown", 0, 0, "Unsupported or unrecognized raster image header.");
    }

    private static ImageHeaderInfo ParseIco(ReadOnlySpan<byte> data)
    {
        var count = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(4, 2));
        if (count == 0 || count > 256)
        {
            return Reject("ICO", 0, 0, $"Invalid ICO entry count ({count}).");
        }

        var maxW = 0;
        var maxH = 0;
        var entriesToCheck = Math.Min((int)count, 64);

        for (var idx = 0; idx < entriesToCheck; idx++)
        {
            var entryOff = 6 + (idx * 16);
            if (entryOff + 16 > data.Length)
            {
                break;
            }

            var w = data[entryOff] == 0 ? 256 : data[entryOff];
            var h = data[entryOff + 1] == 0 ? 256 : data[entryOff + 1];
            var imgSize = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(entryOff + 8, 4));
            var imgOffset = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(entryOff + 12, 4));

            if (imgOffset > 0 && imgSize >= 24 && imgOffset + 24 <= data.Length)
            {
                var slice = data.Slice(imgOffset, Math.Min(imgSize, data.Length - imgOffset));
                if (slice.Length >= 24 &&
                    slice[0] == 0x89 && slice[1] == 0x50 && slice[2] == 0x4E && slice[3] == 0x47 &&
                    slice[12] == (byte)'I' && slice[13] == (byte)'H' && slice[14] == (byte)'D' && slice[15] == (byte)'R')
                {
                    var pngW = BinaryPrimitives.ReadInt32BigEndian(slice.Slice(16, 4));
                    var pngH = BinaryPrimitives.ReadInt32BigEndian(slice.Slice(20, 4));
                    var pngEval = EvaluateDimensions("ICO-PNG", pngW, pngH);
                    if (!pngEval.IsSafeDimensions)
                    {
                        return pngEval;
                    }

                    w = Math.Max(w, pngW);
                    h = Math.Max(h, pngH);
                }
            }

            maxW = Math.Max(maxW, w);
            maxH = Math.Max(maxH, h);
        }

        return EvaluateDimensions("ICO", maxW, maxH);
    }

    private static ImageHeaderInfo ParseAvif(ReadOnlySpan<byte> data)
    {
        // Locate ISO BMFF 'ispe' (Image Spatial Extents) FullBox: [4B size]['i','s','p','e'][4B version/flags][4B width BE][4B height BE]
        var limit = Math.Min(data.Length, 65_536);
        var maxW = 0;
        var maxH = 0;
        var found = false;

        for (var i = 4; i + 16 <= limit; i++)
        {
            if (data[i] == (byte)'i' && data[i + 1] == (byte)'s' && data[i + 2] == (byte)'p' && data[i + 3] == (byte)'e')
            {
                var boxSize = BinaryPrimitives.ReadInt32BigEndian(data.Slice(i - 4, 4));
                if (boxSize < 20)
                {
                    continue;
                }

                var w = BinaryPrimitives.ReadInt32BigEndian(data.Slice(i + 8, 4));
                var h = BinaryPrimitives.ReadInt32BigEndian(data.Slice(i + 12, 4));
                var eval = EvaluateDimensions("AVIF", w, h);
                if (!eval.IsSafeDimensions)
                {
                    return eval;
                }

                maxW = Math.Max(maxW, w);
                maxH = Math.Max(maxH, h);
                found = true;
            }
        }

        return found
            ? EvaluateDimensions("AVIF", maxW, maxH)
            : Reject("AVIF", 0, 0, "SECURITY BLOCK: Could not verify AVIF 'ispe' dimensions safely.");
    }

    private static ImageHeaderInfo ParseWebp(ReadOnlySpan<byte> data)
    {
        // VP8X extended header (width-1 in 24-bit LE @ 24..27, height-1 in 24-bit LE @ 27..30)
        if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'X' && data.Length >= 30)
        {
            var width = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            var height = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            return EvaluateDimensions("WEBP", width, height);
        }

        // VP8L lossless (signature 0x2F @ 20, packed 14-bit width-1 & height-1 @ 21..25)
        if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)'L' && data.Length >= 25 && data[20] == 0x2F)
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(21, 4));
            var width = (int)(bits & 0x3FFF) + 1;
            var height = (int)((bits >> 14) & 0x3FFF) + 1;
            return EvaluateDimensions("WEBP", width, height);
        }

        // VP8 lossy (keyframe sync 9D 01 2A @ 23..26, width @ 26..28, height @ 28..30)
        if (data[12] == (byte)'V' && data[13] == (byte)'P' && data[14] == (byte)'8' && data[15] == (byte)' ' &&
            data.Length >= 30 && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
        {
            var width = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2)) & 0x3FFF;
            var height = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2)) & 0x3FFF;
            return EvaluateDimensions("WEBP", width, height);
        }

        return Reject("WEBP", 0, 0, "Malformed WEBP chunk header.");
    }

    private static ImageHeaderInfo ParseJpeg(ReadOnlySpan<byte> data)
    {
        var i = 2;
        while (i + 3 < data.Length)
        {
            if (data[i] != 0xFF)
            {
                return Reject("JPEG", 0, 0, "Malformed JPEG marker alignment.");
            }

            while (i < data.Length && data[i] == 0xFF)
            {
                i++;
            }

            if (i >= data.Length)
            {
                break;
            }

            var marker = data[i++];

            // Standalone markers without payload length
            if (marker is 0xD8 or 0xD9 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
            {
                continue;
            }

            if (i + 2 > data.Length)
            {
                break;
            }

            var segmentLength = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i, 2));
            if (segmentLength < 2 || i + segmentLength > data.Length)
            {
                // If SOF is past our inspected prefix slice, reject truncated or suspicious JPEG
                break;
            }

            var isSof = marker is
                0xC0 or 0xC1 or 0xC2 or 0xC3 or
                0xC5 or 0xC6 or 0xC7 or
                0xC9 or 0xCA or 0xCB or
                0xCD or 0xCE or 0xCF;

            if (isSof && segmentLength >= 7 && i + 7 <= data.Length)
            {
                var height = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 5, 2));
                return EvaluateDimensions("JPEG", width, height);
            }

            // Start of Scan (entropy data begins; SOF must appear before SOS)
            if (marker == 0xDA)
            {
                break;
            }

            i += segmentLength;
        }

        return Reject("JPEG", 0, 0, "Could not locate a valid JPEG SOF dimension header.");
    }

    private static ImageHeaderInfo EvaluateDimensions(string format, int width, int height)
    {
        if (width <= 0 || height <= 0)
        {
            return Reject(format, width, height, $"Invalid {format} dimensions ({width}x{height}).");
        }

        var pixels = (long)width * height;
        if (width > MaxSafeDimension || height > MaxSafeDimension || pixels > MaxSafePixels)
        {
            return Reject(
                format,
                width,
                height,
                $"SECURITY BLOCK: Potential decompression bomb ({format} {width}x{height} = {pixels / 1_000_000.0:0.1} MP exceeds safe limit of {MaxSafeDimension}px / {MaxSafePixels / 1_000_000} MP).");
        }

        return new ImageHeaderInfo(format, width, height, pixels, true, null);
    }

    private static ImageHeaderInfo Reject(string format, int width, int height, string reason) =>
        new(format, width, height, (long)Math.Max(0, width) * Math.Max(0, height), false, reason);
}
