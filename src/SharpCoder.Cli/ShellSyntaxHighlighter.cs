using System.Collections.Generic;
using System.Text;
using Spectre.Console;

namespace SharpCoder.Cli;

/// <summary>
/// Minimal, injection-safe shell syntax highlighting for tool-authorization previews. It colors
/// the first command of each segment, flags, quoted strings, variables and common operators using
/// Spectre markup. Every token is escaped first, so brackets or tags in a command remain literal
/// text rather than becoming markup.
/// </summary>
internal static class ShellSyntaxHighlighter
{
    private enum TokenKind
    {
        Plain,
        Command,
        Flag,
        String,
        Operator,
        Variable,
    }

    private readonly record struct Token(string Text, TokenKind Kind);

    /// <summary>Returns Spectre markup for one line of a shell command.</summary>
    public static string Highlight(string line)
    {
        if (string.IsNullOrEmpty(line))
            return string.Empty;

        var tokens = Tokenize(line);
        var builder = new StringBuilder();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (i > 0)
                builder.Append(' ');
            var (text, kind) = tokens[i];
            var escaped = Markup.Escape(text);
            builder.Append(kind switch
            {
                TokenKind.Command => $"[bold cyan]{escaped}[/]",
                TokenKind.Flag => $"[yellow]{escaped}[/]",
                TokenKind.String => $"[green]{escaped}[/]",
                TokenKind.Operator => $"[magenta]{escaped}[/]",
                TokenKind.Variable => $"[cyan]{escaped}[/]",
                _ => escaped,
            });
        }
        return builder.ToString();
    }

    private static IReadOnlyList<Token> Tokenize(string line)
    {
        var tokens = new List<Token>();
        var current = new StringBuilder();
        var quote = '\0';
        var expectCommand = true;

        foreach (var c in line)
        {
            if (quote != '\0')
            {
                current.Append(c);
                if (c == quote)
                    quote = '\0';
                continue;
            }
            if (c is '\'' or '"')
            {
                quote = c;
                current.Append(c);
                continue;
            }
            if (char.IsWhiteSpace(c))
            {
                Flush();
                continue;
            }
            current.Append(c);
        }
        Flush();
        return tokens;

        void Flush()
        {
            if (current.Length == 0)
                return;
            var text = current.ToString();
            current.Clear();
            var kind = Classify(text, expectCommand);
            tokens.Add(new Token(text, kind));
            if (IsOperator(text))
                expectCommand = true;
            else if (expectCommand)
                expectCommand = false;
        }
    }

    private static TokenKind Classify(string text, bool expectCommand)
    {
        if (IsOperator(text)) return TokenKind.Operator;
        if (text.StartsWith('\'')) return TokenKind.String;
        if (text.StartsWith('"')) return TokenKind.String;
        if (text.StartsWith('$')) return TokenKind.Variable;
        if (expectCommand) return TokenKind.Command;
        if (text.StartsWith('-')) return TokenKind.Flag;
        return TokenKind.Plain;
    }

    private static bool IsOperator(string text) =>
        text is "&&" or "||" or "|" or ";" or ">" or ">>" or "<" or "2>" or "&";
}
