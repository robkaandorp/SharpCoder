using System.Globalization;
using System.Net;

namespace SharpCoder.Cli;

/// <summary>
/// Parses and validates user-supplied SSH connection targets (<c>alias</c>, <c>user@host</c>,
/// <c>host:port</c>, <c>user@[ipv6]:port</c>, <c>ssh://[user@]host[:port]</c>) while rejecting
/// option injection, raw control/bidi characters, known_hosts pattern syntax, and inline passwords
/// in <c>ssh://</c> URLs.
/// </summary>
internal static class SshTargetParser
{
    public const string InlinePasswordError =
        "Inline passwords in ssh:// URLs are not allowed — omit the password and enter it at the masked prompt.";

    private static readonly char[] DisallowedHostChars = ['/', '\\', '*', '?', '!', ',', '#', '@', '[', ']'];

    public static SshTarget Parse(string? rawTarget, int? portOverride = null)
    {
        if (portOverride is { } po && (po < 1 || po > 65535))
            throw new ArgumentException($"Invalid SSH port '{po}'; expected 1..65535.");

        if (string.IsNullOrEmpty(rawTarget))
            throw new ArgumentException("SSH target cannot be empty.");

        // Reject raw control / bidi / line-separator characters BEFORE trimming so boundary
        // \r, \n, \t, or invisible format characters are never silently accepted.
        if (TerminalSanitizer.ContainsControlOrBidi(rawTarget))
            throw new ArgumentException("SSH target contains disallowed control or invisible characters.");

        var input = rawTarget.Trim(' ');
        if (input.Length == 0)
            throw new ArgumentException("SSH target cannot be empty.");

        if (input.Any(char.IsWhiteSpace))
            throw new ArgumentException("SSH target contains whitespace.");

        if (input.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase))
            return ParseUri(input, portOverride);

        if (input.Contains("://", StringComparison.Ordinal))
            throw new ArgumentException("Unsupported URI scheme in SSH target; only 'ssh://' is supported.");

        string? user = null;
        var hostPart = input;
        var atIdx = input.IndexOf('@', StringComparison.Ordinal);
        if (atIdx >= 0)
        {
            if (input.IndexOf('@', atIdx + 1) >= 0)
                throw new ArgumentException("SSH target may contain at most one '@' separator.");
            user = input[..atIdx];
            hostPart = input[(atIdx + 1)..];
            ValidateUser(user);
        }

        var (host, inlinePort) = ParseHostAndOptionalPort(hostPart);
        ValidateHost(host);

        if (inlinePort is not null && portOverride is not null)
            throw new ArgumentException("Specify either an inline ':port' on the SSH target or '--ssh-port'/'-p', not both.");

        var effectivePort = portOverride ?? inlinePort;
        var isAliasCandidate = user is null && inlinePort is null && !host.Contains(':', StringComparison.Ordinal);
        return new SshTarget(input, host, user, effectivePort, isAliasCandidate);
    }

    private static SshTarget ParseUri(string input, int? portOverride)
    {
        var rest = input["ssh://".Length..];
        if (string.IsNullOrEmpty(rest))
            throw new ArgumentException("SSH URI is missing a host.");

        var slashIdx = rest.IndexOf('/', StringComparison.Ordinal);
        if (slashIdx >= 0)
        {
            if (slashIdx != rest.Length - 1)
                throw new ArgumentException("ssh:// URIs must not include a path, query, or fragment.");
            rest = rest[..slashIdx];
        }
        if (rest.IndexOfAny(['?', '#']) >= 0)
            throw new ArgumentException("ssh:// URIs must not include a query or fragment.");

        if (rest.Contains('%', StringComparison.Ordinal))
            throw new ArgumentException("Percent-encoded sequences are not supported in ssh:// targets.");

        string? user = null;
        var hostPart = rest;
        var atIdx = rest.IndexOf('@', StringComparison.Ordinal);
        if (atIdx >= 0)
        {
            if (rest.IndexOf('@', atIdx + 1) >= 0)
                throw new ArgumentException("SSH URI may contain at most one '@' separator.");

            var userInfo = rest[..atIdx];
            if (userInfo.Contains(':', StringComparison.Ordinal))
                throw new ArgumentException(InlinePasswordError);
            user = userInfo;
            ValidateUser(user);
            hostPart = rest[(atIdx + 1)..];
        }

        var (host, inlinePort) = ParseHostAndOptionalPort(hostPart);
        ValidateHost(host);

        if (inlinePort is not null && portOverride is not null)
            throw new ArgumentException("Specify either an inline ':port' on the ssh:// URI or '--ssh-port'/'-p', not both.");

        var effectivePort = portOverride ?? inlinePort;
        return new SshTarget(input, host, user, effectivePort, IsAliasCandidate: false);
    }

    private static (string Host, int? Port) ParseHostAndOptionalPort(string hostPart)
    {
        if (string.IsNullOrEmpty(hostPart))
            throw new ArgumentException("SSH target is missing a host.");

        if (hostPart.StartsWith('['))
        {
            var closeIdx = hostPart.IndexOf(']', StringComparison.Ordinal);
            if (closeIdx <= 1)
                throw new ArgumentException("Malformed bracketed IPv6 SSH host.");

            var ipv6 = hostPart[1..closeIdx];
            if (!IPAddress.TryParse(ipv6, out var parsed) || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                throw new ArgumentException("Invalid bracketed IPv6 address in SSH target.");

            var tail = hostPart[(closeIdx + 1)..];
            if (tail.Length == 0)
                return (parsed.ToString(), null);
            if (!tail.StartsWith(':'))
                throw new ArgumentException("Unexpected characters after bracketed IPv6 address.");

            var port = ParsePort(tail[1..]);
            return (parsed.ToString(), port);
        }

        if (hostPart.Contains('[', StringComparison.Ordinal) || hostPart.Contains(']', StringComparison.Ordinal))
            throw new ArgumentException("Malformed brackets in SSH host.");

        var firstColon = hostPart.IndexOf(':', StringComparison.Ordinal);
        if (firstColon < 0)
            return (hostPart, null);

        var lastColon = hostPart.LastIndexOf(':', StringComparison.Ordinal);
        if (firstColon != lastColon)
        {
            if (IPAddress.TryParse(hostPart, out var parsedV6) && parsedV6.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                return (parsedV6.ToString(), null);
            throw new ArgumentException("Wrap IPv6 addresses in brackets like '[::1]:2222' when specifying a port.");
        }

        var host = hostPart[..firstColon];
        var portValue = ParsePort(hostPart[(firstColon + 1)..]);
        return (host, portValue);
    }

    private static int ParsePort(string text)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port < 1 || port > 65535)
            throw new ArgumentException($"Invalid SSH port '{TerminalSanitizer.SanitizeSingleLine(text, 16)}'; expected 1..65535.");
        return port;
    }

    /// <summary>
    /// Validates a literal SSH hostname or IP address (also ensuring it cannot inject
    /// <c>known_hosts</c> wildcard/negation/list/comment syntax when persisted as a pin).
    /// </summary>
    internal static void ValidateHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("SSH host cannot be empty.");
        if (host.StartsWith('-'))
            throw new ArgumentException("SSH host must not start with '-'.");
        if (host.StartsWith("|1|", StringComparison.Ordinal))
            throw new ArgumentException("SSH host must not use hashed known_hosts syntax.");
        if (TerminalSanitizer.ContainsControlOrBidi(host) || host.Any(char.IsWhiteSpace))
            throw new ArgumentException("SSH host contains disallowed characters.");
        if (host.IndexOfAny(DisallowedHostChars) >= 0)
            throw new ArgumentException("SSH host contains invalid characters.");

        if (host.Contains(':', StringComparison.Ordinal))
        {
            if (!IPAddress.TryParse(host, out var ip) || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                throw new ArgumentException("SSH host contains ':' but is not a valid IPv6 address.");
        }
    }

    internal static void ValidateUser(string user)
    {
        if (string.IsNullOrWhiteSpace(user))
            throw new ArgumentException("SSH username cannot be empty.");
        if (user.StartsWith('-'))
            throw new ArgumentException("SSH username must not start with '-'.");
        if (TerminalSanitizer.ContainsControlOrBidi(user) || user.Any(char.IsWhiteSpace))
            throw new ArgumentException("SSH username contains disallowed characters.");
        if (user.IndexOfAny(['/', '\\']) >= 0)
            throw new ArgumentException("SSH username contains invalid path separators.");
    }
}
