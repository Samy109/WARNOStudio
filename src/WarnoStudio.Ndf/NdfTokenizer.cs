using System.Text;

namespace WarnoStudio.Ndf;

/// <summary>
/// Fast, allocation-conscious lexer for Eugen Systems NDF text files.
/// Supports all WARNO NDF syntax including comments, scientific notation, hex literals,
/// GUIDs, path references (~/, $/), template parameters (&lt;Param&gt;), and operators.
/// </summary>
public sealed class NdfTokenizer
{
    private readonly string _source;
    private int _index;
    private int _line = 1;
    private int _column = 1;

    public NdfTokenizer(string source)
    {
        _source = source ?? string.Empty;
    }

    public List<NdfToken> Tokenize()
    {
        var tokens = new List<NdfToken>();

        while (!IsAtEnd)
        {
            SkipWhitespaceAndComments();
            if (IsAtEnd) break;

            var startLine = _line;
            var startCol = _column;
            var ch = Current;

            switch (ch)
            {
                case '(':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.LParen, "(", startLine, startCol));
                    break;
                case ')':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.RParen, ")", startLine, startCol));
                    break;
                case '[':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.LBracket, "[", startLine, startCol));
                    break;
                case ']':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.RBracket, "]", startLine, startCol));
                    break;
                case '=' when Peek(1) == '=':
                    Advance(); Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "==", startLine, startCol));
                    break;
                case '=':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Equals, "=", startLine, startCol));
                    break;
                case '!' when Peek(1) == '=':
                    Advance(); Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "!=", startLine, startCol));
                    break;
                case '!':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "!", startLine, startCol));
                    break;
                case '?':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "?", startLine, startCol));
                    break;
                case ',':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Comma, ",", startLine, startCol));
                    break;
                case ':':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Colon, ":", startLine, startCol));
                    break;
                case '\'' or '"':
                    tokens.Add(ReadString(startLine, startCol));
                    break;
                case '&' when Peek(1) == '&':
                    Advance(); Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "&&", startLine, startCol));
                    break;
                case '|' when Peek(1) == '|':
                    Advance(); Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "||", startLine, startCol));
                    break;
                case '+' or '|' or '*' or '&':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, ch.ToString(), startLine, startCol));
                    break;
                case '/':
                    // Standalone '/' operator (comments // and /* were already skipped)
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "/", startLine, startCol));
                    break;
                case '-' when char.IsDigit(Peek(1)) && IsUnaryNumberContext(tokens):
                    tokens.Add(ReadNumber(startLine, startCol));
                    break;
                case '-':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "-", startLine, startCol));
                    break;
                case '<' when Peek(1) == '=':
                    Advance(); Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "<=", startLine, startCol));
                    break;
                case '<' when IsTemplateParamAhead():
                    tokens.Add(ReadTemplateParam(startLine, startCol));
                    break;
                case '<':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "<", startLine, startCol));
                    break;
                case '>' when Peek(1) == '=':
                    Advance(); Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, ">=", startLine, startCol));
                    break;
                case '>':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, ">", startLine, startCol));
                    break;
                default:
                    if (char.IsDigit(ch) || (ch == '.' && char.IsDigit(Peek(1))))
                    {
                        tokens.Add(ReadNumber(startLine, startCol));
                    }
                    else
                    {
                        tokens.Add(ReadIdentifierOrReference(startLine, startCol));
                    }
                    break;
            }
        }

        tokens.Add(new NdfToken(NdfTokenKind.EndOfFile, string.Empty, _line, _column));
        return tokens;
    }

    private static bool IsUnaryNumberContext(List<NdfToken> tokens)
    {
        if (tokens.Count == 0) return true;
        var prev = tokens[^1];
        return prev.Kind is NdfTokenKind.Equals or NdfTokenKind.LParen or NdfTokenKind.LBracket
            or NdfTokenKind.Comma or NdfTokenKind.Operator or NdfTokenKind.Colon
            || (prev.Kind == NdfTokenKind.Identifier &&
                (prev.Text.Equals("is", StringComparison.OrdinalIgnoreCase) ||
                 prev.Text.Equals("div", StringComparison.OrdinalIgnoreCase)));
    }

    private bool IsAtEnd => _index >= _source.Length;
    private char Current => _source[_index];
    private char Peek(int offset) => _index + offset < _source.Length ? _source[_index + offset] : '\0';

    private char Advance()
    {
        var ch = _source[_index++];
        if (ch == '\n')
        {
            _line++;
            _column = 1;
        }
        else
        {
            _column++;
        }
        return ch;
    }

    private void SkipWhitespaceAndComments()
    {
        while (!IsAtEnd)
        {
            if (char.IsWhiteSpace(Current))
            {
                Advance();
                continue;
            }

            if (Current == '/' && Peek(1) == '/')
            {
                while (!IsAtEnd && Current != '\n') Advance();
                continue;
            }

            if (Current == '/' && Peek(1) == '*')
            {
                Advance();
                Advance();
                while (!IsAtEnd && !(Current == '*' && Peek(1) == '/')) Advance();
                if (!IsAtEnd) { Advance(); Advance(); }
                continue;
            }

            break;
        }
    }

    private NdfToken ReadString(int startLine, int startCol)
    {
        var quote = Advance();
        var sb = new StringBuilder();
        sb.Append(quote);

        while (!IsAtEnd)
        {
            var ch = Advance();
            sb.Append(ch);
            if (ch == '\\' && !IsAtEnd)
            {
                sb.Append(Advance());
            }
            else if (ch == quote)
            {
                break;
            }
        }

        return new NdfToken(NdfTokenKind.String, sb.ToString(), startLine, startCol);
    }

    private NdfToken ReadNumber(int startLine, int startCol)
    {
        var sb = new StringBuilder();
        if (Current == '-') sb.Append(Advance());

        // Hex literal 0x...
        if (Current == '0' && Peek(1) is 'x' or 'X')
        {
            sb.Append(Advance());
            sb.Append(Advance());
            while (!IsAtEnd && Uri.IsHexDigit(Current))
            {
                sb.Append(Advance());
            }
            return new NdfToken(NdfTokenKind.Number, sb.ToString(), startLine, startCol);
        }

        while (!IsAtEnd && (char.IsDigit(Current) || Current is '.' or '_'))
        {
            sb.Append(Advance());
        }

        // Optional scientific notation exponent (e.g., 1e-5, 2.5E+3)
        if (!IsAtEnd && Current is 'e' or 'E')
        {
            var next = Peek(1);
            if (char.IsDigit(next) || (next is '+' or '-' && char.IsDigit(Peek(2))))
            {
                sb.Append(Advance());
                if (Current is '+' or '-') sb.Append(Advance());
                while (!IsAtEnd && char.IsDigit(Current))
                {
                    sb.Append(Advance());
                }
            }
        }

        // Optional trailing unit/type suffix (e.g. f)
        while (!IsAtEnd && char.IsLetter(Current))
        {
            sb.Append(Advance());
        }

        return new NdfToken(NdfTokenKind.Number, sb.ToString(), startLine, startCol);
    }

    private bool IsTemplateParamAhead()
    {
        // Matches `<Ident>` (no whitespace between `<` and `>`)
        int i = _index + 1;
        if (i >= _source.Length || !(char.IsLetter(_source[i]) || _source[i] == '_')) return false;
        while (i < _source.Length && (char.IsLetterOrDigit(_source[i]) || _source[i] is '_' or '/' or ':')) i++;
        return i < _source.Length && _source[i] == '>';
    }

    private NdfToken ReadTemplateParam(int startLine, int startCol)
    {
        var sb = new StringBuilder();
        sb.Append(Advance()); // '<'
        while (!IsAtEnd && Current != '>' && !char.IsWhiteSpace(Current))
        {
            sb.Append(Advance());
        }
        if (!IsAtEnd && Current == '>')
        {
            sb.Append(Advance());
        }
        return new NdfToken(NdfTokenKind.Identifier, sb.ToString(), startLine, startCol);
    }

    private NdfToken ReadIdentifierOrReference(int startLine, int startCol)
    {
        var sb = new StringBuilder();
        while (!IsAtEnd)
        {
            var ch = Current;
            if (char.IsWhiteSpace(ch) || ch is '(' or ')' or '[' or ']' or '=' or ',' or '+' or '|' or '*' or '&' or '\'' or '"' or '?' or '!' or '<' or '>')
            {
                break;
            }
            if (ch == '/' && Peek(1) is '/' or '*')
            {
                break;
            }
            // '-' stops an identifier unless we're inside GUID:{...}
            if (ch == '-' && !sb.ToString().StartsWith("GUID:", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            // Allow GUID:{...} and path refs like $/Gameplay/Foo or ~/Bar
            if (ch == ':' && !sb.ToString().Equals("GUID", StringComparison.OrdinalIgnoreCase))
            {
                break;
            }
            sb.Append(Advance());
        }

        // Ensure progress on any unexpected single character
        if (sb.Length == 0 && !IsAtEnd)
        {
            sb.Append(Advance());
        }

        return new NdfToken(NdfTokenKind.Identifier, sb.ToString(), startLine, startCol);
    }
}
