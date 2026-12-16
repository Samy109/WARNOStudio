namespace WarnoStudio.Ndf;

/// <summary>
/// Full recursive-descent parser for Eugen Systems WARNO NDF text files.
/// Handles objects, templates, value aliases, local declarations, typed constructors
/// (MAP, RGBA, float2, float3, length, etc.), binary/unary expressions, tuples, and lists.
/// </summary>
public sealed class NdfParser
{
    private readonly List<NdfToken> _tokens;
    private int _pos;
    private readonly List<int> _lines = [0];

    private int Offset(NdfToken t) => _lines[t.Line - 1] + t.Column - 1;
    private int End => _pos > 0 ? Offset(_tokens[_pos - 1]) + _tokens[_pos - 1].Text.Length : 0;

    private NdfParser(List<NdfToken> tokens)
    {
        _tokens = tokens;
    }

    public static NdfDocument Parse(string source)
    {
        var tokens = new NdfTokenizer(source).Tokenize();
        var parser = new NdfParser(tokens);
        for (int i = 0; i < source.Length; i++)
        {
            if (source[i] == '\n') parser._lines.Add(i + 1);
        }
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

    private static bool IsVisibilityKeyword(NdfToken token) =>
        token.Kind == NdfTokenKind.Identifier &&
        (token.Text.Equals("export", StringComparison.OrdinalIgnoreCase) ||
         token.Text.Equals("private", StringComparison.OrdinalIgnoreCase) ||
         token.Text.Equals("public", StringComparison.OrdinalIgnoreCase) ||
         token.Text.Equals("unnamed", StringComparison.OrdinalIgnoreCase));

    private static bool IsBinaryOperator(NdfToken token) =>
        (token.Kind == NdfTokenKind.Operator && token.Text is not ("?" or "!")) ||
        (token.Kind == NdfTokenKind.Identifier &&
         (token.Text.Equals("div", StringComparison.OrdinalIgnoreCase) ||
          token.Text.Equals("and", StringComparison.OrdinalIgnoreCase) ||
          token.Text.Equals("or", StringComparison.OrdinalIgnoreCase)));

    private NdfDocument ParseDocument()
    {
        var doc = new NdfDocument();

        while (Current.Kind != NdfTokenKind.EndOfFile)
        {
            var header = Current;
            var obj = TryParseTopLevelObject();
            if (obj is not null)
            {
                obj.Start = Offset(header);
                obj.Line = header.Line;
                obj.End = End;
                doc.Objects.Add(obj);
            }
            else
            {
                doc.SkippedTokens++;
                Advance();
            }
        }

        return doc;
    }

    private NdfObject? TryParseTopLevelObject()
    {
        var saved = _pos;

        string? visibility = null;
        if (IsVisibilityKeyword(Current))
        {
            visibility = Advance().Text;
        }

        // 1. (private|export)? template Name [ Params... ] is <Value or Object>
        if (Current.Kind == NdfTokenKind.Identifier &&
            Current.Text.Equals("template", StringComparison.OrdinalIgnoreCase))
        {
            Advance(); // 'template'
            if (Current.Kind != NdfTokenKind.Identifier)
            {
                _pos = saved;
                return null;
            }

            var nameStart = Offset(Current);
            var name = Advance().Text;
            var templateParams = new List<NdfTemplateParameter>();

            if (Current.Kind == NdfTokenKind.LBracket)
            {
                ParseTemplateParameters(templateParams);
            }

            if (Current.Kind == NdfTokenKind.Identifier &&
                Current.Text.Equals("is", StringComparison.OrdinalIgnoreCase))
            {
                Advance(); // 'is'
                var val = ParseValue();
                if (val is NdfObjectValue ov && string.IsNullOrEmpty(ov.Object.Name))
                {
                    var obj = ov.Object;
                    obj.IsTemplate = true;
                    obj.Visibility = visibility ?? "template";
                    obj.Name = name;
                    obj.NameStart = nameStart;
                    obj.TemplateParameters.AddRange(templateParams);
                    return obj;
                }

                var aliasObj = new NdfObject
                {
                    IsTemplate = true,
                    IsAlias = true,
                    Visibility = visibility ?? "template",
                    Name = name,
                    NameStart = nameStart,
                    TypeName = val.ToCompactString(),
                    AliasValue = val
                };
                aliasObj.TemplateParameters.AddRange(templateParams);
                return aliasObj;
            }

            _pos = saved;
            return null;
        }

        // 2. unnamed TypeName (...) or unnamed <Value>
        if (visibility?.Equals("unnamed", StringComparison.OrdinalIgnoreCase) == true)
        {
            if (Current.Kind == NdfTokenKind.Identifier && Peek(1).Kind == NdfTokenKind.LParen)
            {
                var typeName = Advance().Text;
                return ParseObjectBody(visibility, string.Empty, typeName);
            }

            var val = ParseValue();
            return new NdfObject
            {
                IsAlias = true,
                Visibility = visibility,
                Name = string.Empty,
                TypeName = val.ToCompactString(),
                AliasValue = val
            };
        }

        // 3. (export|private)? Name (: Type)? is <Object or Value>
        if (Current.Kind == NdfTokenKind.Identifier)
        {
            var nameToken = Current;
            var nameStart = Offset(nameToken);
            int look = 1;
            string? typeAnnotation = null;

            if (Peek(look).Kind == NdfTokenKind.Colon)
            {
                look++; // ':'
                // Type annotation can be Identifier or Identifier<...> or complex tokens up to 'is'
                while (Peek(look).Kind != NdfTokenKind.EndOfFile &&
                       !(Peek(look).Kind == NdfTokenKind.Identifier &&
                         Peek(look).Text.Equals("is", StringComparison.OrdinalIgnoreCase)))
                {
                    if (Peek(look).Kind is NdfTokenKind.Equals or NdfTokenKind.RParen) break;
                    look++;
                }
            }

            if (Peek(look).Kind == NdfTokenKind.Identifier &&
                Peek(look).Text.Equals("is", StringComparison.OrdinalIgnoreCase))
            {
                var name = Advance().Text;
                if (Match(NdfTokenKind.Colon))
                {
                    typeAnnotation = ReadTypeAnnotationUntil("is");
                }
                Advance(); // 'is'

                var val = ParseValue();
                if (val is NdfObjectValue ov && string.IsNullOrEmpty(ov.Object.Name))
                {
                    var obj = ov.Object;
                    obj.Visibility = visibility;
                    obj.Name = name;
                    obj.NameStart = nameStart;
                    obj.TypeAnnotation = typeAnnotation;
                    return obj;
                }

                return new NdfObject
                {
                    IsAlias = true,
                    Visibility = visibility,
                    Name = name,
                    NameStart = nameStart,
                    TypeAnnotation = typeAnnotation,
                    TypeName = val.ToCompactString(),
                    AliasValue = val
                };
            }

            // 4. Standalone TypeName (...) without 'unnamed'
            if (visibility is null && Peek(1).Kind == NdfTokenKind.LParen)
            {
                var typeName = Advance().Text;
                return ParseObjectBody(null, string.Empty, typeName);
            }
        }

        _pos = saved;
        return null;
    }

    private void ParseTemplateParameters(List<NdfTemplateParameter> output)
    {
        Match(NdfTokenKind.LBracket);
        while (Current.Kind != NdfTokenKind.RBracket && Current.Kind != NdfTokenKind.EndOfFile)
        {
            if (Current.Kind != NdfTokenKind.Identifier)
            {
                Advance();
                continue;
            }

            var param = new NdfTemplateParameter { Name = Advance().Text };
            if (Match(NdfTokenKind.Colon))
            {
                param.TypeAnnotation = ReadTypeAnnotationUntilEqualsOrCommaOrRBracket();
            }
            if (Match(NdfTokenKind.Equals))
            {
                param.DefaultValue = ParseValue();
            }

            output.Add(param);
            Match(NdfTokenKind.Comma);
        }
        Match(NdfTokenKind.RBracket);
    }

    private string ReadTypeAnnotationUntil(string stopWord)
    {
        var parts = new List<string>();
        while (Current.Kind != NdfTokenKind.EndOfFile &&
               !(Current.Kind == NdfTokenKind.Identifier &&
                 Current.Text.Equals(stopWord, StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add(Advance().Text);
        }
        return string.Join(" ", parts);
    }

    private string ReadTypeAnnotationUntilEqualsOrCommaOrRBracket()
    {
        var sb = new System.Text.StringBuilder();
        int bracketDepth = 0;
        int angleDepth = 0;
        while (Current.Kind != NdfTokenKind.EndOfFile)
        {
            if (bracketDepth == 0 && angleDepth == 0 &&
                Current.Kind is NdfTokenKind.Equals or NdfTokenKind.Comma or NdfTokenKind.RBracket)
                break;

            if (Current.Kind == NdfTokenKind.LBracket)
            {
                if (sb.Length > 0 && bracketDepth == 0) sb.Append(' ');
                bracketDepth++;
            }
            else if (Current.Kind == NdfTokenKind.RBracket)
            {
                bracketDepth--;
            }
            else if (Current.Kind == NdfTokenKind.Operator && Current.Text == "<")
            {
                angleDepth++;
            }
            else if (Current.Kind == NdfTokenKind.Operator && Current.Text == ">")
            {
                if (angleDepth > 0) angleDepth--;
            }
            else if (sb.Length > 0 && Current.Kind is NdfTokenKind.Equals)
            {
                sb.Append(" = ");
                Advance();
                continue;
            }
            else if (Current.Kind is NdfTokenKind.Comma)
            {
                sb.Append(", ");
                Advance();
                continue;
            }
            sb.Append(Advance().Text);
        }
        return sb.ToString();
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
            var memberStart = Offset(Current);
            string? memberVis = null;
            var savedMember = _pos;

            if (IsVisibilityKeyword(Current))
            {
                memberVis = Advance().Text;
            }

            if (Current.Kind == NdfTokenKind.Identifier)
            {
                // Case A: Prop = Value
                if (memberVis is null && Peek(1).Kind == NdfTokenKind.Equals)
                {
                    var propName = Advance().Text;
                    Advance(); // '='
                    var value = ParseValue();
                    obj.Properties.Add(new NdfProperty
                    {
                        Start = memberStart,
                        Name = propName,
                        Value = value
                    });
                    Match(NdfTokenKind.Comma);
                    continue;
                }

                // Case B: (private|export)? Name (: Type)? (is | =) Value
                int look = 1;
                if (Peek(look).Kind == NdfTokenKind.Colon)
                {
                    look++;
                    while (Peek(look).Kind != NdfTokenKind.EndOfFile &&
                           Peek(look).Kind != NdfTokenKind.Equals &&
                           Peek(look).Kind != NdfTokenKind.RParen &&
                           !(Peek(look).Kind == NdfTokenKind.Identifier &&
                             Peek(look).Text.Equals("is", StringComparison.OrdinalIgnoreCase)))
                    {
                        look++;
                    }
                }

                var sep = Peek(look);
                if (sep.Kind == NdfTokenKind.Equals ||
                    (sep.Kind == NdfTokenKind.Identifier && sep.Text.Equals("is", StringComparison.OrdinalIgnoreCase)))
                {
                    var propName = Advance().Text;
                    string? typeAnnotation = null;
                    if (Match(NdfTokenKind.Colon))
                    {
                        var parts = new List<string>();
                        while (Current.Kind != NdfTokenKind.EndOfFile &&
                               Current.Kind != NdfTokenKind.Equals &&
                               !(Current.Kind == NdfTokenKind.Identifier &&
                                 Current.Text.Equals("is", StringComparison.OrdinalIgnoreCase)))
                        {
                            parts.Add(Advance().Text);
                        }
                        typeAnnotation = string.Join(" ", parts);
                    }

                    bool isLocal = Current.Kind == NdfTokenKind.Identifier &&
                                   Current.Text.Equals("is", StringComparison.OrdinalIgnoreCase);
                    Advance(); // '=' or 'is'
                    var value = ParseValue();
                    obj.Properties.Add(new NdfProperty
                    {
                        Start = memberStart,
                        Visibility = memberVis,
                        IsLocalDeclaration = isLocal,
                        TypeAnnotation = typeAnnotation,
                        Name = propName,
                        Value = value
                    });
                    Match(NdfTokenKind.Comma);
                    continue;
                }
            }

            // Fallback: skip unexpected token inside object body
            _pos = savedMember;
            Advance();
            Match(NdfTokenKind.Comma);
        }

        if (!Match(NdfTokenKind.RParen))
            throw new InvalidDataException($"Unclosed {name} at line {Current.Line}.");

        return obj;
    }

    private NdfValue ParseValue()
    {
        var first = Current;
        var value = ParseExpression();
        value.Start = Offset(first);
        value.End = End;
        value.Line = first.Line;
        return value;
    }

    private NdfValue ParseExpression()
    {
        var left = ParseUnary();

        while (IsBinaryOperator(Current))
        {
            var op = Advance().Text;
            var right = ParseUnary();
            var expr = new NdfBinaryExpressionValue(left, op, right)
            {
                Start = left.Start,
                End = right.End,
                Line = left.Line
            };
            left = expr;
        }

        // Ternary conditional: `condition ? whenTrue : whenFalse`
        if (Current.Kind == NdfTokenKind.Operator && Current.Text == "?")
        {
            Advance(); // '?'
            var whenTrue = ParseValue();
            if (Match(NdfTokenKind.Colon))
            {
                var whenFalse = ParseValue();
                return new NdfTernaryExpressionValue(left, whenTrue, whenFalse)
                {
                    Start = left.Start,
                    End = whenFalse.End,
                    Line = left.Line
                };
            }
        }

        return left;
    }

    private NdfValue ParseUnary()
    {
        if (Current.Kind == NdfTokenKind.Operator && Current.Text is "-" or "+" or "!")
        {
            var first = Current;
            var op = Advance().Text;
            var operand = ParseUnary();
            return new NdfUnaryExpressionValue(op, operand)
            {
                Start = Offset(first),
                End = End,
                Line = first.Line
            };
        }

        return ParsePrimaryValue();
    }

    private NdfValue ParsePrimaryValue()
    {
        if (Current.Kind == NdfTokenKind.EndOfFile)
            throw new InvalidDataException($"Missing value at line {Current.Line}.");

        var first = Current;

        // Named/scoped inline declaration (e.g. inside lists: `private parPosition is Template_Param_Float3()` or `Foo is Bar(...)`)
        if (IsNamedDeclarationAhead())
        {
            string? vis = IsVisibilityKeyword(Current) ? Advance().Text : null;
            if (vis?.Equals("unnamed", StringComparison.OrdinalIgnoreCase) == true &&
                Current.Kind == NdfTokenKind.Identifier && Peek(1).Kind == NdfTokenKind.LParen)
            {
                var typeName = Advance().Text;
                var obj = ParseObjectBody(vis, string.Empty, typeName);
                return new NdfObjectValue(obj) { Start = Offset(first), End = End, Line = first.Line };
            }

            var declName = Advance().Text;
            string? typeAnnotation = null;
            if (Match(NdfTokenKind.Colon))
            {
                typeAnnotation = ReadTypeAnnotationUntil("is");
            }
            Advance(); // 'is'
            var val = ParseValue();
            if (val is NdfObjectValue ov && string.IsNullOrEmpty(ov.Object.Name))
            {
                ov.Object.Visibility = vis;
                ov.Object.Name = declName;
                ov.Object.TypeAnnotation = typeAnnotation;
                ov.Start = Offset(first);
                ov.End = End;
                ov.Line = first.Line;
                return ov;
            }
            return new NdfDeclarationValue(vis, declName, typeAnnotation, val)
            {
                Start = Offset(first),
                End = End,
                Line = first.Line
            };
        }

        // Prefixed list / constructor: `MAP [...]`, `RGBA[...]`, `RGB[...]`, `float2[...]`, `float3[...]`, `length[...]`, etc.
        if (Current.Kind == NdfTokenKind.Identifier && Peek(1).Kind == NdfTokenKind.LBracket)
        {
            var prefix = Advance().Text;
            var list = ParseList();
            list.Prefix = prefix;
            list.Start = Offset(first);
            list.End = End;
            list.Line = first.Line;
            return list;
        }

        if (Current.Kind == NdfTokenKind.LBracket)
        {
            return ParseList();
        }

        if (Current.Kind == NdfTokenKind.LParen)
        {
            return ParseTupleOrGrouped();
        }

        // Inline object: `ClassName ( Prop = Val )` or `ClassName meta (...) ( Prop = Val )`
        if (Current.Kind == NdfTokenKind.Identifier &&
            (Peek(1).Kind == NdfTokenKind.LParen ||
             (Peek(1).Kind == NdfTokenKind.Identifier &&
              Peek(1).Text.Equals("meta", StringComparison.OrdinalIgnoreCase) &&
              Peek(2).Kind == NdfTokenKind.LParen)))
        {
            var typeName = Advance().Text;
            List<NdfProperty>? metaProps = null;
            if (Current.Kind == NdfTokenKind.Identifier &&
                Current.Text.Equals("meta", StringComparison.OrdinalIgnoreCase) &&
                Peek(1).Kind == NdfTokenKind.LParen)
            {
                Advance(); // 'meta'
                metaProps = ParseObjectBody(null, string.Empty, "meta").Properties;
            }
            var obj = ParseObjectBody(null, string.Empty, typeName);
            if (metaProps is not null) obj.MetaProperties.AddRange(metaProps);
            return new NdfObjectValue(obj) { Start = Offset(first), End = End, Line = first.Line };
        }

        var raw = Advance().Text;
        return new NdfPrimitiveValue(raw) { Start = Offset(first), End = End, Line = first.Line };
    }

    private bool IsNamedDeclarationAhead()
    {
        int offset = 0;
        if (IsVisibilityKeyword(Peek(offset)))
        {
            if (Peek(offset).Text.Equals("unnamed", StringComparison.OrdinalIgnoreCase) &&
                Peek(offset + 1).Kind == NdfTokenKind.Identifier &&
                Peek(offset + 2).Kind == NdfTokenKind.LParen)
            {
                return true;
            }
            offset++;
        }

        if (Peek(offset).Kind != NdfTokenKind.Identifier) return false;
        offset++;

        if (Peek(offset).Kind == NdfTokenKind.Colon)
        {
            offset++;
            while (Peek(offset).Kind != NdfTokenKind.EndOfFile &&
                   !(Peek(offset).Kind == NdfTokenKind.Identifier &&
                     Peek(offset).Text.Equals("is", StringComparison.OrdinalIgnoreCase)))
            {
                if (Peek(offset).Kind is NdfTokenKind.Comma or NdfTokenKind.RBracket or NdfTokenKind.RParen or NdfTokenKind.Equals)
                    return false;
                offset++;
            }
        }

        return Peek(offset).Kind == NdfTokenKind.Identifier &&
               Peek(offset).Text.Equals("is", StringComparison.OrdinalIgnoreCase);
    }

    private NdfListValue ParseList()
    {
        var first = Current;
        var list = new NdfListValue();
        Match(NdfTokenKind.LBracket);

        while (Current.Kind != NdfTokenKind.RBracket && Current.Kind != NdfTokenKind.EndOfFile)
        {
            list.Items.Add(ParseValue());
            Match(NdfTokenKind.Comma);
        }

        Match(NdfTokenKind.RBracket);
        list.Start = Offset(first);
        list.End = End;
        list.Line = first.Line;
        return list;
    }

    private NdfTupleValue ParseTupleOrGrouped()
    {
        var first = Current;
        var tuple = new NdfTupleValue();
        Match(NdfTokenKind.LParen);
        bool sawComma = false;

        while (Current.Kind != NdfTokenKind.RParen && Current.Kind != NdfTokenKind.EndOfFile)
        {
            tuple.Elements.Add(ParseValue());
            if (Match(NdfTokenKind.Comma))
            {
                sawComma = true;
            }
        }

        Match(NdfTokenKind.RParen);
        tuple.IsGroupedExpression = !sawComma && tuple.Elements.Count == 1;
        tuple.Start = Offset(first);
        tuple.End = End;
        tuple.Line = first.Line;
        return tuple;
    }
}
