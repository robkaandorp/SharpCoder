using System.Globalization;
using System.Text;

namespace SharpCoder.Cli;

/// <summary>Canonical folder name plus the user's original spelling.</summary>
internal sealed record SessionName(string Canonical, string DisplayName);

/// <summary>Safe, single-token session names and numbered context-file names.</summary>
internal static class SessionNaming
{
    public const int MaxLength = 100;
    public const string InitialSnapshotName = "000000-initial.json";

    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Default folder name: local <c>yyyyMMdd-HHmmss</c>.</summary>
    public static string Generate(DateTimeOffset localTime) =>
        localTime.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

    /// <summary>Validates an explicit name without silently rewriting it.</summary>
    public static SessionName ValidateExplicit(string? name)
    {
        if (!IsValidFolderName(name, out var error))
            throw new ArgumentException($"Invalid session name: {error}");

        var displayName = name!;
        string canonical;
        try
        {
            canonical = displayName.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException("Invalid session name: the name contains invalid Unicode.", ex);
        }

        return new SessionName(canonical, displayName);
    }

    /// <summary>Validates a single-token folder name. Returns an actionable error on failure.</summary>
    public static bool IsValidFolderName(string? name, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(name))
        {
            error = "use a non-empty single token (hyphens/underscores instead of spaces).";
            return false;
        }
        if (name.Length > MaxLength)
        {
            error = $"names must be at most {MaxLength} characters.";
            return false;
        }
        if (name is "." or ".." || name[0] == '.')
        {
            error = "'.', '..' and hidden dot-prefixed names are not allowed.";
            return false;
        }
        if (name[^1] is ' ' or '.')
        {
            error = "trailing spaces and dots are not allowed.";
            return false;
        }
        if (name.Any(char.IsWhiteSpace))
        {
            error = "whitespace is not allowed; use hyphens or underscores.";
            return false;
        }
        if (name.Any(char.IsControl))
        {
            error = "control characters are not allowed.";
            return false;
        }
        if (name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "path separators and filesystem-invalid characters are not allowed.";
            return false;
        }

        var device = name.Split('.', 2)[0];
        if (WindowsReservedNames.Contains(device))
        {
            error = "Windows reserved device names are not allowed.";
            return false;
        }

        return true;
    }

    /// <summary>Formats a monotonic, six-digit context snapshot name.</summary>
    public static string FormatCheckpoint(int number, string suffix)
    {
        if (number < 0)
            throw new ArgumentOutOfRangeException(nameof(number));
        if (string.IsNullOrWhiteSpace(suffix) || suffix.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
            throw new ArgumentException("Checkpoint suffixes must contain only letters, digits and hyphens.", nameof(suffix));
        return $"{number:D6}-{suffix}.json";
    }

    /// <summary>Parses a canonical six-digit numbered snapshot name without trusting its suffix.</summary>
    public static bool TryParseCheckpoint(string fileName, out int number, out string suffix)
    {
        number = 0;
        suffix = string.Empty;
        if (!fileName.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;
        var stem = fileName[..^".json".Length];
        if (stem.Length < 8 || stem[6] != '-' ||
            !int.TryParse(stem[..6], NumberStyles.None, CultureInfo.InvariantCulture, out number))
            return false;
        suffix = stem[7..];
        return suffix.Length > 0 && suffix.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-');
    }
}
