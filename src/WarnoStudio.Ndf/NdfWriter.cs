using System.Text;

namespace WarnoStudio.Ndf;

/// <summary>
/// Clean, deterministic NDF formatter.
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

        if (!string.IsNullOrEmpty(obj.Visibility))
        {
            sb.Append(obj.Visibility).Append(' ');
        }

        if (!string.IsNullOrEmpty(obj.Name))
        {
            sb.Append(obj.Name).Append(" is ");
        }

        sb.Append(obj.TypeName);
        if(obj.IsAlias) return;
        if (obj.Properties.Count == 0 && !string.IsNullOrEmpty(obj.Name))
        {
            sb.AppendLine();
            sb.Append(pad).Append('(');
            sb.AppendLine();
            sb.Append(pad).Append(')');
            return;
        }

        sb.AppendLine();
        sb.Append(pad).AppendLine("(");
        foreach (var prop in obj.Properties)
        {
            sb.Append(new string(' ', (indent + 1) * 4))
              .Append(prop.Name)
              .Append(" = ");
            WriteValue(sb, prop.Value, indent + 1);
            sb.AppendLine();
        }
        sb.Append(pad).Append(')');
    }

    private static void WriteValue(StringBuilder sb, NdfValue value, int indent)
    {
        switch (value)
        {
            case NdfPrimitiveValue p:
                sb.Append(p.Raw);
                break;
            case NdfObjectValue o:
                sb.AppendLine(o.Object.TypeName);
                var pad = new string(' ', indent * 4);
                sb.Append(pad).AppendLine("(");
                foreach (var prop in o.Object.Properties)
                {
                    sb.Append(new string(' ', (indent + 1) * 4))
                      .Append(prop.Name)
                      .Append(" = ");
                    WriteValue(sb, prop.Value, indent + 1);
                    sb.AppendLine();
                }
                sb.Append(pad).Append(')');
                break;
            case NdfListValue l:
                if (l.IsMap) sb.Append("MAP ");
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
        }
    }
}
