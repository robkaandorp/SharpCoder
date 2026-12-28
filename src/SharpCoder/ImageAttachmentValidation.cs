using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace SharpCoder;

/// <summary>
/// Shared media-type inference, lightweight magic-byte signature validation, display-name and
/// offload-path sanitization, and default count/size limits for image and PDF attachments.
/// </summary>
public static class ImageAttachmentValidation
{
    /// <summary>Default maximum number of image/PDF attachments per request.</summary>
    public const int MaxAttachmentCount = 8;

    /// <summary>Default maximum cumulative attachment size in bytes (20 MiB).</summary>
    public const long MaxTotalBytes = 20_971_520;

    /// <summary>Maximum length of a sanitized attachment display name.</summary>
    public const int MaxDisplayNameLength = 128;

    /// <summary>Maximum length of a sanitized relative offload path.</summary>
    public const int MaxOffloadPathLength = 260;

    /// <summary>Supported attachment file extensions (case-insensitive, immutable).</summary>
    public static IReadOnlyList<string> SupportedExtensions { get; } =
        Array.AsReadOnly([".png", ".jpg", ".jpeg", ".gif", ".webp", ".heic", ".heif", ".pdf"]);

    /// <summary>
    /// Infers the IANA media type from a file path's extension, or <see langword="null"/> if
    /// unsupported. Includes <c>.heic</c>/<c>.heif</c>.
    /// </summary>
    public static string? InferMediaType(string? path) => InferMediaType(path, includeHeif: true);

    /// <summary>
    /// Infers the IANA media type from a file path's extension, or <see langword="null"/> if
    /// unsupported. Set <paramref name="includeHeif"/> to <see langword="false"/> on routes that
    /// cannot verify explicit per-model HEIC/HEIF capability support.
    /// </summary>
    public static string? InferMediaType(string? path, bool includeHeif)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var extension = Path.GetExtension(path);
        if (string.IsNullOrEmpty(extension))
            return null;

        if (string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase)) return "image/png";
        if (string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase)) return "image/jpeg";
        if (string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase)) return "image/jpeg";
        if (string.Equals(extension, ".gif", StringComparison.OrdinalIgnoreCase)) return "image/gif";
        if (string.Equals(extension, ".webp", StringComparison.OrdinalIgnoreCase)) return "image/webp";
        if (includeHeif && string.Equals(extension, ".heic", StringComparison.OrdinalIgnoreCase)) return "image/heic";
        if (includeHeif && string.Equals(extension, ".heif", StringComparison.OrdinalIgnoreCase)) return "image/heif";
        if (string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase)) return "application/pdf";
        return null;
    }

    /// <summary>
    /// Extracts and normalizes the canonical base <c>type/subtype</c> from a MIME string, stripping
    /// any trailing parameters (such as <c>;version=1.7</c> or <c>;charset=binary</c>), trimming
    /// whitespace, and lowercasing. Returns <see cref="string.Empty"/> when blank.
    /// </summary>
    public static string NormalizeBaseMediaType(string? mediaType)
    {
        if (string.IsNullOrWhiteSpace(mediaType))
            return string.Empty;

        var span = mediaType.AsSpan().Trim();
        var semi = span.IndexOf(';');
        if (semi >= 0)
            span = span[..semi].Trim();

        return span.Length == 0 ? string.Empty : span.ToString().ToLowerInvariant();
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="mediaType"/> is one of the supported
    /// attachment IANA media types (image/png, image/jpeg, image/gif, image/webp, image/heic,
    /// image/heif, application/pdf).
    /// </summary>
    public static bool IsSupportedMediaType(string? mediaType)
    {
        return NormalizeBaseMediaType(mediaType) switch
        {
            "image/png" or "image/jpeg" or "image/gif" or "image/webp"
                or "image/heic" or "image/heif" or "application/pdf" => true,
            _ => false,
        };
    }

    /// <summary>
    /// Verifies that <paramref name="data"/> starts with a file signature consistent with
    /// <paramref name="mediaType"/>. Returns <see langword="false"/> for empty payloads,
    /// truncated headers, mismatched content, or unsupported media types.
    /// </summary>
    public static bool HasValidSignature(ReadOnlySpan<byte> data, string? mediaType)
    {
        if (data.IsEmpty || string.IsNullOrWhiteSpace(mediaType))
            return false;

        var mt = NormalizeBaseMediaType(mediaType);
        return mt switch
        {
            "image/png" => HasPngSignature(data),
            "image/jpeg" => HasJpegSignature(data),
            "image/gif" => HasGifSignature(data),
            "image/webp" => HasWebpSignature(data),
            "image/heic" or "image/heif" => HasHeifSignature(data, mt),
            "application/pdf" => HasPdfSignature(data),
            _ => false,
        };
    }

    /// <summary>
    /// Extracts the leaf filename across both <c>/</c> and <c>\</c> separators, strips control,
    /// Unicode format/bidi/line-separator, and stub-delimiter characters, trims whitespace, and
    /// caps the length. Returns <see langword="null"/> if nothing safe remains.
    /// </summary>
    public static string? SanitizeDisplayName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;

        var trimmed = name.Trim().TrimEnd('/', '\\');
        if (trimmed.Length == 0)
            return null;

        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        var leaf = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;

        var builder = new StringBuilder(Math.Min(leaf.Length, MaxDisplayNameLength));
        foreach (var ch in leaf)
        {
            if (IsUnsafeDisplayChar(ch))
                continue;

            builder.Append(ch);
            if (builder.Length >= MaxDisplayNameLength)
                break;
        }

        var result = builder.ToString().Trim();
        return result.Length == 0 ? null : result;
    }

    /// <summary>
    /// Validates and normalizes a relative offload display path returned by
    /// <see cref="AgentOptions.OnElideAttachmentAsync"/>. Rejects rooted paths, drive prefixes,
    /// traversal segments (<c>.</c>/<c>..</c>), control/format/bidi/line-separator characters,
    /// stub delimiters, and overlong paths. Returns <see langword="null"/> if invalid.
    /// </summary>
    public static string? SanitizeOffloadPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var trimmed = path.Trim();
        if (trimmed.Length == 0 || trimmed.Length > MaxOffloadPathLength)
            return null;

        foreach (var ch in trimmed)
        {
            if (IsUnsafeDisplayChar(ch))
                return null;
        }

        if (Path.IsPathRooted(trimmed))
            return null;

        // Reject Windows drive-relative or UNC prefixes even when running on Linux/macOS.
        if (trimmed.Length >= 2 && trimmed[1] == ':' && char.IsAsciiLetter(trimmed[0]))
            return null;

        var normalized = trimmed.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.EndsWith('/'))
            return null;

        var segments = normalized.Split('/', StringSplitOptions.None);
        if (segments.Length == 0)
            return null;

        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg is "." or ".." || seg.Trim() != seg)
                return null;
        }

        return normalized;
    }

    private static bool IsUnsafeDisplayChar(char ch) =>
        char.IsControl(ch) ||
        ch is '[' or ']' or '\'' or '"' or '`' ||
        char.GetUnicodeCategory(ch) is UnicodeCategory.Format
            or UnicodeCategory.LineSeparator
            or UnicodeCategory.ParagraphSeparator;

    private static bool HasPngSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 8 &&
        data[0] == 0x89 &&
        data[1] == 0x50 &&
        data[2] == 0x4E &&
        data[3] == 0x47 &&
        data[4] == 0x0D &&
        data[5] == 0x0A &&
        data[6] == 0x1A &&
        data[7] == 0x0A;

    private static bool HasJpegSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 3 &&
        data[0] == 0xFF &&
        data[1] == 0xD8 &&
        data[2] == 0xFF;

    private static bool HasGifSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 6 &&
        data[0] == (byte)'G' &&
        data[1] == (byte)'I' &&
        data[2] == (byte)'F' &&
        data[3] == (byte)'8' &&
        (data[4] == (byte)'7' || data[4] == (byte)'9') &&
        data[5] == (byte)'a';

    private static bool HasWebpSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 12 &&
        data[0] == (byte)'R' &&
        data[1] == (byte)'I' &&
        data[2] == (byte)'F' &&
        data[3] == (byte)'F' &&
        data[8] == (byte)'W' &&
        data[9] == (byte)'E' &&
        data[10] == (byte)'B' &&
        data[11] == (byte)'P';

    private static bool HasHeifSignature(ReadOnlySpan<byte> data, string mediaType)
    {
        // ISO BMFF ftyp box: 4-byte big-endian size + "ftyp" + 4-byte major brand + 4-byte minor
        // version (= 16 bytes minimum) + N * 4-byte compatible brands.
        if (data.Length < 16)
            return false;

        if (data[4] != (byte)'f' || data[5] != (byte)'t' || data[6] != (byte)'y' || data[7] != (byte)'p')
            return false;

        var boxSize = BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
        int boxEnd;
        if (boxSize == 0)
        {
            boxEnd = Math.Min(data.Length, 4096);
        }
        else
        {
            if (boxSize < 16 || (boxSize & 3) != 0 || boxSize > (uint)data.Length)
                return false;
            boxEnd = (int)Math.Min(boxSize, 4096u);
        }

        var majorBrand = data.Slice(8, 4);
        if (MatchesBrandForMediaType(majorBrand, mediaType))
            return true;

        // Inspect compatible brands inside the validated ftyp box (offset 16..boxEnd in 4-byte steps).
        for (var offset = 16; offset + 4 <= boxEnd; offset += 4)
        {
            if (MatchesBrandForMediaType(data.Slice(offset, 4), mediaType))
                return true;
        }

        return false;
    }

    private static bool MatchesBrandForMediaType(ReadOnlySpan<byte> brand, string mediaType)
    {
        if (mediaType == "image/heic")
        {
            return IsBrand(brand, "heic"u8) ||
                   IsBrand(brand, "heix"u8) ||
                   IsBrand(brand, "hevc"u8) ||
                   IsBrand(brand, "hevx"u8);
        }

        return IsBrand(brand, "heif"u8) ||
               IsBrand(brand, "heic"u8) ||
               IsBrand(brand, "heix"u8) ||
               IsBrand(brand, "hevc"u8) ||
               IsBrand(brand, "hevx"u8) ||
               IsBrand(brand, "mif1"u8) ||
               IsBrand(brand, "msf1"u8);
    }

    private static bool IsBrand(ReadOnlySpan<byte> brand, ReadOnlySpan<byte> expected) =>
        brand.SequenceEqual(expected);

    private static bool HasPdfSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 5 &&
        data[0] == (byte)'%' &&
        data[1] == (byte)'P' &&
        data[2] == (byte)'D' &&
        data[3] == (byte)'F' &&
        data[4] == (byte)'-';
}
