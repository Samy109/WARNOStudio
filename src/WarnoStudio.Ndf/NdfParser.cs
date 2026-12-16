namespace WarnoStudio.Ndf;

/// <summary>
/// Recursive-descent parser for WARNO NDF text files.
/// </summary>
public sealed class NdfParser
{
    private readonly List<NdfToken> _tokens;
    private int _pos;
    private readonly List<int> lines=[0];
    private int Offset(NdfToken t)=>lines[t.Line-1]+t.Column-1;
    private int End=>Offset(_tokens[_pos-1])+_tokens[_pos-1].Text.Length;

    private NdfParser(List<NdfToken> tokens)
    {
        _tokens = tokens;
    }

    public static NdfDocument Parse(string source)
    {
        var tokens = new NdfTokenizer(source).Tokenize();
        var parser = new NdfParser(tokens);
        for(int i=0;i<source.Length;i++) if(source[i]=='\n') parser.lines.Add(i+1);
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
            var header=Current;
            var obj = TryParseTopLevelObject();
            if (obj is not null)
            {
                obj.Start=Offset(header);
                obj.Line=header.Line;
                obj.End=End;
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
            var nameStart=Offset(Current);
            var name = Advance().Text;
            Advance(); // 'is'
            var typeName = Advance().Text;
            if (Current.Kind == NdfTokenKind.LParen)
            {
                var body=ParseObjectBody(visibility,name,typeName);
                body.NameStart=nameStart;
                return body;
            }

            // Simple alias / scalar assignment like `export Foo is Bar`
            var obj = new NdfObject { IsAlias=true, NameStart=nameStart, Visibility = visibility, Name = name, TypeName = typeName };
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
                var start=Offset(Current);
                var propName = Advance().Text;
                Advance(); // '='
                var value = ParseValue();
                obj.Properties.Add(new NdfProperty { Start=start, Name = propName, Value = value });
            }
            else
            {
                Advance();
            }

            Match(NdfTokenKind.Comma);
        }

        if (!Match(NdfTokenKind.RParen)) throw new InvalidDataException($"Unclosed {name} at line {Current.Line}.");
        return obj;
    }

    private NdfValue ParseValue()
    {
        var first=Current;
        var value=ParseExpression();
        value.Start=Offset(first);
        value.End=End;
        value.Line=first.Line;
        return value;
    }

    private NdfValue ParseExpression()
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
        if(Current.Kind==NdfTokenKind.EndOfFile) throw new InvalidDataException($"Missing value at line {Current.Line}.");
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
