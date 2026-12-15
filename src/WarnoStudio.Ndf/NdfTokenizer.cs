using System.Text;

namespace WarnoStudio.Ndf;

/// <summary>
/// Fast, allocation-conscious lexer for Eugen Systems NDF text files.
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
                case '=':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Equals, "=", startLine, startCol));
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
                case '+' or '|' or '*' or '&':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, ch.ToString(), startLine, startCol));
                    break;
                case '-' when char.IsDigit(Peek(1)):
                    tokens.Add(ReadNumber(startLine, startCol));
                    break;
                case '-':
                    Advance();
                    tokens.Add(new NdfToken(NdfTokenKind.Operator, "-", startLine, startCol));
                    break;
                default:
                    if (char.IsDigit(ch))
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

        while (!IsAtEnd && (char.IsLetterOrDigit(Current) || Current is '.' or '_'))
        {
            sb.Append(Advance());
        }

        return new NdfToken(NdfTokenKind.Number, sb.ToString(), startLine, startCol);
    }

    private NdfToken ReadIdentifierOrReference(int startLine, int startCol)
    {
        var sb = new StringBuilder();
        while (!IsAtEnd)
        {
            var ch = Current;
            if (char.IsWhiteSpace(ch) || ch is '(' or ')' or '[' or ']' or '=' or ',' or '+' or '|' or '*')
            {
                break;
            }
            if (ch == '/' && Peek(1) is '/' or '*')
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

        return new NdfToken(NdfTokenKind.Identifier, sb.ToString(), startLine, startCol);
    }
}
