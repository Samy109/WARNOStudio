using System.Text;

namespace WarnoStudio.Ndf;

/// <summary>
/// Clean, deterministic, lossless NDF formatter supporting full WARNO NDF syntax
/// (objects, templates, aliases, local declarations, prefixed lists/maps, expressions, and tuples).
/// </summary>
public sealed class NdfWriter
{
    public static string Write(NdfDocument document)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < document.Objects.Count; i++)
        {
            if (i > 0) sb.AppendLine();
            WriteObject(sb, document.Objects[i], 0);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    private static void WriteObject(StringBuilder sb, NdfObject obj, int indent)
    {
        var pad = new string(' ', indent * 4);
        sb.Append(pad);

        if (obj.IsTemplate)
        {
            if (!string.IsNullOrEmpty(obj.Visibility) &&
                !obj.Visibility.Equals("template", StringComparison.OrdinalIgnoreCase))
            {
                sb.Append(obj.Visibility).Append(' ');
            }
            sb.Append("template ").Append(obj.Name);
            WriteTemplateParameters(sb, obj.TemplateParameters, indent);
            sb.Append(" is ");
        }
        else
        {
            if (!string.IsNullOrEmpty(obj.Visibility))
            {
                sb.Append(obj.Visibility).Append(' ');
            }

            if (!string.IsNullOrEmpty(obj.Name))
            {
                sb.Append(obj.Name);
                if (!string.IsNullOrEmpty(obj.TypeAnnotation))
                {
                    sb.Append(" : ").Append(obj.TypeAnnotation);
                }
                sb.Append(" is ");
            }
        }

        if (obj.IsAlias)
        {
            if (obj.AliasValue is not null)
            {
                WriteValue(sb, obj.AliasValue, indent);
            }
            else
            {
                sb.Append(obj.TypeName);
            }
            return;
        }

        sb.Append(obj.TypeName);
        if (obj.MetaProperties.Count > 0)
        {
            sb.AppendLine();
            sb.Append(pad).AppendLine("meta");
            sb.Append(pad).AppendLine("(");
            foreach (var mp in obj.MetaProperties)
            {
                WriteProperty(sb, mp, indent + 1);
            }
            sb.Append(pad).Append(')');
        }
        if (obj.Properties.Count == 0)
        {
            sb.Append("()");
            return;
        }

        sb.AppendLine();
        sb.Append(pad).AppendLine("(");
        foreach (var prop in obj.Properties)
        {
            WriteProperty(sb, prop, indent + 1);
        }
        sb.Append(pad).Append(')');
    }

    private static void WriteTemplateParameters(StringBuilder sb, List<NdfTemplateParameter> parameters, int indent)
    {
        if (parameters.Count == 0)
        {
            sb.Append("[]");
            return;
        }

        var pad = new string(' ', indent * 4);
        var innerPad = new string(' ', (indent + 1) * 4);
        sb.AppendLine();
        sb.Append(pad).AppendLine("[");
        for (var i = 0; i < parameters.Count; i++)
        {
            var p = parameters[i];
            sb.Append(innerPad).Append(p.Name);
            if (!string.IsNullOrEmpty(p.TypeAnnotation))
            {
                sb.Append(" : ").Append(p.TypeAnnotation);
            }
            if (p.DefaultValue is not null)
            {
                sb.Append(" = ");
                WriteValue(sb, p.DefaultValue, indent + 1);
            }
            if (i < parameters.Count - 1) sb.Append(',');
            sb.AppendLine();
        }
        sb.Append(pad).Append(']');
    }

    private static void WriteProperty(StringBuilder sb, NdfProperty prop, int indent)
    {
        sb.Append(new string(' ', indent * 4));
        if (!string.IsNullOrEmpty(prop.Visibility))
        {
            sb.Append(prop.Visibility).Append(' ');
        }
        sb.Append(prop.Name);
        if (!string.IsNullOrEmpty(prop.TypeAnnotation))
        {
            sb.Append(" : ").Append(prop.TypeAnnotation);
        }
        sb.Append(prop.IsLocalDeclaration ? " is " : " = ");
        WriteValue(sb, prop.Value, indent);
        sb.AppendLine();
    }

    private static void WriteValue(StringBuilder sb, NdfValue value, int indent)
    {
        switch (value)
        {
            case NdfPrimitiveValue p:
                sb.Append(p.Raw);
                break;

            case NdfObjectValue o:
                if (!string.IsNullOrEmpty(o.Object.Visibility))
                {
                    sb.Append(o.Object.Visibility).Append(' ');
                }
                if (!string.IsNullOrEmpty(o.Object.Name))
                {
                    sb.Append(o.Object.Name);
                    if (!string.IsNullOrEmpty(o.Object.TypeAnnotation))
                    {
                        sb.Append(" : ").Append(o.Object.TypeAnnotation);
                    }
                    sb.Append(" is ");
                }
                sb.Append(o.Object.TypeName);
                if (o.Object.Properties.Count == 0)
                {
                    sb.Append("()");
                    break;
                }
                sb.AppendLine();
                var pad = new string(' ', indent * 4);
                sb.Append(pad).AppendLine("(");
                foreach (var prop in o.Object.Properties)
                {
                    WriteProperty(sb, prop, indent + 1);
                }
                sb.Append(pad).Append(')');
                break;

            case NdfListValue l:
                if (!string.IsNullOrEmpty(l.Prefix))
                {
                    sb.Append(l.Prefix);
                    if (l.IsMap) sb.Append(' ');
                }
                if (l.Items.Count == 0)
                {
                    sb.Append("[]");
                    break;
                }
                sb.AppendLine("[");
                for (var i = 0; i < l.Items.Count; i++)
                {
                    sb.Append(new string(' ', (indent + 1) * 4));
                    WriteValue(sb, l.Items[i], indent + 1);
                    if (i < l.Items.Count - 1) sb.Append(',');
                    sb.AppendLine();
                }
                sb.Append(new string(' ', indent * 4)).Append(']');
                break;

            case NdfTupleValue t:
                sb.Append('(');
                for (var i = 0; i < t.Elements.Count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    WriteValue(sb, t.Elements[i], indent);
                }
                sb.Append(')');
                break;

            case NdfBinaryExpressionValue b:
                WriteValue(sb, b.Left, indent);
                sb.Append(' ').Append(b.Operator).Append(' ');
                WriteValue(sb, b.Right, indent);
                break;

            case NdfUnaryExpressionValue u:
                sb.Append(u.Operator);
                WriteValue(sb, u.Operand, indent);
                break;

            case NdfTernaryExpressionValue ter:
                WriteValue(sb, ter.Condition, indent);
                sb.Append(" ? ");
                WriteValue(sb, ter.WhenTrue, indent);
                sb.Append(" : ");
                WriteValue(sb, ter.WhenFalse, indent);
                break;

            case NdfDeclarationValue d:
                if (!string.IsNullOrEmpty(d.Visibility))
                {
                    sb.Append(d.Visibility).Append(' ');
                }
                sb.Append(d.Name);
                if (!string.IsNullOrEmpty(d.TypeAnnotation))
                {
                    sb.Append(" : ").Append(d.TypeAnnotation);
                }
                sb.Append(" is ");
                WriteValue(sb, d.Value, indent);
                break;
        }
    }
}
