using System.Text;

namespace Quark;

public enum TokenKind { Number, Date, String, Variable, Word, Op, End }

/// <summary>A token. Words and variables are lower case; Number keeps its source text (needed by % formats).</summary>
public readonly record struct Token(TokenKind Kind, string Text, int Line)
{
    public bool Is(string word) => (Kind == TokenKind.Word || Kind == TokenKind.Op) && Text == word;
    public override string ToString() => Kind == TokenKind.End ? "end of file" : $"'{Text}'";
}

/// <summary>
/// Splits Quark source into tokens. Newlines are only whitespace: statements are delimited by the grammar.
/// The first line "!  nnn" or "%  nnn" (the file's byte count) is skipped. Comments are /* ... */.
/// Attribute names such as C1.CA or tx.site are single words; d.m.y literals are dates.
/// </summary>
public static class Lexer
{
    private static readonly string[] TwoCharOps = [":=", "<>", "<=", ">="];

    public static List<Token> Tokenize(string source)
    {
        var tokens = new List<Token>();
        int i = 0, line = 1, n = source.Length;

        if (source.StartsWith('!') || source.StartsWith('%'))
        {
            while (i < n && source[i] != '\n') i++;
        }

        while (i < n)
        {
            char c = source[i];
            if (c == '\n') { line++; i++; continue; }
            if (char.IsWhiteSpace(c) || c == '\u001a' || c == '\0') { i++; continue; }   // Ctrl-Z / NUL padding at the end of a file

            if (c == '/' && i + 1 < n && source[i + 1] == '*')
            {
                int end = source.IndexOf("*/", i + 2, StringComparison.Ordinal);
                int stop = end < 0 ? n : end + 2;
                for (int k = i; k < stop; k++) if (source[k] == '\n') line++;
                i = stop;
                continue;
            }

            if (c == '"' || c == '\'')
            {
                int start = ++i;
                while (i < n && source[i] != c && source[i] != '\n') i++;
                tokens.Add(new(TokenKind.String, source[start..i], line));
                if (i < n && source[i] == c) i++;
                continue;
            }

            if (c == '$')
            {
                int start = i++;
                if (i < n && source[i] == '%') i++;   // a few procedures use names like $%trevt
                while (i < n && (char.IsLetterOrDigit(source[i]) || source[i] == '_')) i++;
                tokens.Add(new(TokenKind.Variable, source[start..i].ToLowerInvariant(), line));
                continue;
            }

            if (char.IsDigit(c) || (c == '.' && i + 1 < n && char.IsDigit(source[i + 1])))
            {
                int start = i;
                int dots = c == '.' ? 1 : 0;   // .00001
                if (c == '.') i++;
                while (i < n && (char.IsDigit(source[i]) || (source[i] == '.' && i + 1 < n && char.IsDigit(source[i + 1]) && dots < 2)))
                {
                    if (source[i] == '.') dots++;
                    i++;
                }
                // a trailing dot marks a real: 1000., 60.
                if (dots == 0 && i < n && source[i] == '.' && !(i + 1 < n && (char.IsLetterOrDigit(source[i + 1]) || source[i + 1] == '_'))) i++;
                tokens.Add(new(dots == 2 ? TokenKind.Date : TokenKind.Number, source[start..i], line));
                continue;
            }

            if (char.IsLetter(c) || c == '_')
            {
                var sb = new StringBuilder();
                while (i < n && (char.IsLetterOrDigit(source[i]) || source[i] == '_')) sb.Append(source[i++]);
                // attribute names: two parts joined by a dot (C1.CA, tx.site)
                if (i + 1 < n && source[i] == '.' && (char.IsLetterOrDigit(source[i + 1])))
                {
                    sb.Append(source[i++]);
                    while (i < n && (char.IsLetterOrDigit(source[i]) || source[i] == '_')) sb.Append(source[i++]);
                }
                tokens.Add(new(TokenKind.Word, sb.ToString().ToLowerInvariant(), line));
                continue;
            }

            string? op = null;
            if (i + 1 < n)
            {
                string two = source.Substring(i, 2);
                if (Array.IndexOf(TwoCharOps, two) >= 0) op = two;
            }
            op ??= c.ToString();
            tokens.Add(new(TokenKind.Op, op, line));
            i += op.Length;
        }

        tokens.Add(new(TokenKind.End, "", line));
        return tokens;
    }
}
