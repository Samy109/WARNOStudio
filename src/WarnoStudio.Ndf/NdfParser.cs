namespace WarnoStudio.Ndf;

/// <summary>
/// Recursive-descent parser for WARNO NDF text files.
/// </summary>
public sealed class NdfParser
{
    private readonly List<NdfToken> _tokens;
    private int _pos;

    private NdfParser(List<NdfToken> tokens)
    {
        _tokens = tokens;
    }

    public static NdfDocument Parse(string source)
    {
        var tokens = new NdfTokenizer(source).Tokenize();
        var parser = new NdfParser(tokens);
        return parser.ParseDocument();
    }

    private NdfToken Current => _tokens[_pos];
    private NdfToken Peek(int offset) => _pos + offset < _tokens.Count ? _tokens[_pos + offset] : _tokens[^1];
    private NdfToken Advance() => _tokens[_pos++];
    private bool Match(NdfTokenKind kind)
    {
        if (Current.Kind != kind) return false;
        _pos++;
        return true;
    }

    private NdfDocument ParseDocument()
    {
        var doc = new NdfDocument();

        while (Current.Kind != NdfTokenKind.EndOfFile)
        {
            var obj = TryParseTopLevelObject();
            if (obj is not null)
            {
                doc.Objects.Add(obj);
            }
            else
            {
                // Recover gracefully on unsupported top-level directives (e.g., template definitions).
                Advance();
            }
        }

        return doc;
    }

    private NdfObject? TryParseTopLevelObject()
    {
        var saved = _pos;
        string? visibility = null;

        if (Current.Kind == NdfTokenKind.Identifier &&
            (Current.Text.Equals("export", StringComparison.OrdinalIgnoreCase) ||
             Current.Text.Equals("private", StringComparison.OrdinalIgnoreCase) ||
             Current.Text.Equals("unnamed", StringComparison.OrdinalIgnoreCase)))
        {
            visibility = Advance().Text;
        }

        if (visibility?.Equals("unnamed", StringComparison.OrdinalIgnoreCase) == true)
        {
            if (Current.Kind == NdfTokenKind.Identifier && Peek(1).Kind == NdfTokenKind.LParen)
            {
                var typeName = Advance().Text;
                return ParseObjectBody(visibility, string.Empty, typeName);
            }

            _pos = saved;
            return null;
        }

        if (Current.Kind == NdfTokenKind.Identifier &&
            Peek(1).Kind == NdfTokenKind.Identifier &&
            Peek(1).Text.Equals("is", StringComparison.OrdinalIgnoreCase) &&
            Peek(2).Kind == NdfTokenKind.Identifier)
        {
            var name = Advance().Text;
            Advance(); // 'is'
            var typeName = Advance().Text;
            if (Current.Kind == NdfTokenKind.LParen)
            {
                return ParseObjectBody(visibility, name, typeName);
            }

            // Simple alias / scalar assignment like `export Foo is Bar`
            var obj = new NdfObject { Visibility = visibility, Name = name, TypeName = typeName };
            return obj;
        }

        _pos = saved;
        return null;
    }

    private NdfObject ParseObjectBody(string? visibility, string name, string typeName)
    {
        var obj = new NdfObject
        {
            Visibility = visibility,
            Name = name,
            TypeName = typeName
        };

        Match(NdfTokenKind.LParen);

        while (Current.Kind != NdfTokenKind.RParen && Current.Kind != NdfTokenKind.EndOfFile)
        {
            if (Current.Kind == NdfTokenKind.Identifier && Peek(1).Kind == NdfTokenKind.Equals)
            {
                var propName = Advance().Text;
                Advance(); // '='
                var value = ParseValue();
                obj.Properties.Add(new NdfProperty { Name = propName, Value = value });
            }
            else
            {
                Advance();
            }

            Match(NdfTokenKind.Comma);
        }

        Match(NdfTokenKind.RParen);
        return obj;
    }

    private NdfValue ParseValue()
    {
        var left = ParsePrimaryValue();

        // Handle inline binary expressions such as `10 * Metre` or `FlagA | FlagB`
        if (Current.Kind == NdfTokenKind.Operator)
        {
            var parts = new List<string> { left.ToCompactString() };
            while (Current.Kind == NdfTokenKind.Operator)
            {
                parts.Add(Advance().Text);
                parts.Add(ParsePrimaryValue().ToCompactString());
            }
            return new NdfPrimitiveValue(string.Join(' ', parts));
        }

        return left;
    }

    private NdfValue ParsePrimaryValue()
    {
        if (Current.Kind == NdfTokenKind.Identifier &&
            Current.Text.Equals("MAP", StringComparison.OrdinalIgnoreCase) &&
            Peek(1).Kind == NdfTokenKind.LBracket)
        {
            Advance(); // MAP
            var list = ParseList();
            list.IsMap = true;
            return list;
        }

        if (Current.Kind == NdfTokenKind.LBracket)
        {
            return ParseList();
        }

        if (Current.Kind == NdfTokenKind.LParen)
        {
            return ParseTuple();
        }

        // Inline object: `ClassName ( Prop = Val )`
        if (Current.Kind == NdfTokenKind.Identifier && Peek(1).Kind == NdfTokenKind.LParen)
        {
            var typeName = Advance().Text;
            return new NdfObjectValue(ParseObjectBody(null, string.Empty, typeName));
        }

        if (Current.Kind is NdfTokenKind.String or NdfTokenKind.Number or NdfTokenKind.Identifier)
        {
            return new NdfPrimitiveValue(Advance().Text);
        }

        return new NdfPrimitiveValue(Advance().Text);
    }

    private NdfListValue ParseList()
    {
        var list = new NdfListValue();
        Match(NdfTokenKind.LBracket);

        while (Current.Kind != NdfTokenKind.RBracket && Current.Kind != NdfTokenKind.EndOfFile)
        {
            list.Items.Add(ParseValue());
            Match(NdfTokenKind.Comma);
        }

        Match(NdfTokenKind.RBracket);
        return list;
    }

    private NdfTupleValue ParseTuple()
    {
        var tuple = new NdfTupleValue();
        Match(NdfTokenKind.LParen);

        while (Current.Kind != NdfTokenKind.RParen && Current.Kind != NdfTokenKind.EndOfFile)
        {
            tuple.Elements.Add(ParseValue());
            Match(NdfTokenKind.Comma);
        }

        Match(NdfTokenKind.RParen);
        return tuple;
    }
}
