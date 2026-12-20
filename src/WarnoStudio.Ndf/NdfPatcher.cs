using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using WarnoStudio.Core.Models;

namespace WarnoStudio.Ndf;

public sealed record NdfPatchResult(string PatchedText,IReadOnlyList<RuleEditPreview> Edits);

public static partial class NdfPatcher
{
    private const StringComparison Ignore=StringComparison.OrdinalIgnoreCase;
    public static IEnumerable<(string Path,NdfValue Value)> Fields(NdfObject obj,string prefix="")
    {
        foreach(var p in obj.Properties)
        {
            var path=prefix+p.Name;
            yield return (path,p.Value);
            if(p.Value is NdfObjectValue child)
                foreach(var field in Fields(child.Object,path+".")) yield return field;
            if(p.Value is not NdfListValue list) continue;
            for(int i=0;i<list.Items.Count;i++)
            {
                var item=list.Items[i];
                var indexed=$"{path}[{i}]";
                if(item is NdfObjectValue module)
                {
                    foreach(var field in Fields(module.Object,indexed+".")) yield return field;
                }
                else if(list.IsMap && item is NdfTupleValue { Elements.Count:2 } tuple)
                {
                    var key=tuple.Elements[0].ToCompactString().Split('/').Last().Trim('\'','"');
                    yield return ($"{path}.{key}",tuple.Elements[1]);
                }
                else yield return (indexed,item);
            }
        }
    }

    private static bool Matches(NdfObject obj,string filter)
    {
        if(filter.Length==0 || filter.Equals("All",Ignore) || filter.Equals("All Units",Ignore)) return true;
        var parts=filter.Split(':',2);
        var mode=parts.Length==1 ? "" : parts[0].Trim().ToLowerInvariant();
        var term=parts[^1].Trim();
        if(term.Length==0 || (parts.Length>1 && mode=="")) return false;
        if(mode=="name") return obj.Name.Contains(term,Ignore);
        if(mode is not ("" or "tag" or "factory")) return false;
        var category=term.ToLowerInvariant() switch { "tank"=>"Tanks","reco" or "recon"=>"Recons",_=>term };
        bool hasFactory=false,tag=false;
        foreach(var (path,v) in Fields(obj))
        {
            var key=path.Split('.').Last();
            if(key.Equals("FactoryType",Ignore))
            {
                hasFactory=true;
                if((mode=="factory" || mode=="" && !category.Equals(term,Ignore)) &&
                    v.ToCompactString().Equals("Factory/"+category,Ignore)) return true;
            }
            if(key.Equals("TagSet",Ignore) && v is NdfListValue tags)
                tag |= tags.Items.OfType<NdfPrimitiveValue>().Any(t=>t.Raw.Trim('\'','"').Equals(term,Ignore));
        }
        if(mode=="tag") return tag;
        if(mode=="factory" || hasFactory && !category.Equals(term,Ignore)) return false;
        return tag || obj.Name.Split('_').Contains(term,StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsPlainName(string path)
    {
        path=path.Trim();
        return !path.Contains('.') && !path.Contains('[');
    }

    private static Func<string,bool> Selector(string path)
    {
        path=path.Trim();
        if(path.Contains("[*]"))
        {
            var pattern=new Regex("^"+Regex.Escape(path).Replace(@"\[\*]",@"\[\d+\]")+"$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
            return pattern.IsMatch;
        }
        return path.Contains('.') || path.Contains('[')
            ? candidate=>candidate.Equals(path,Ignore)
            : candidate=>candidate.Equals(path,Ignore)||candidate.EndsWith("."+path,Ignore);
    }

    public static NdfPatchResult ApplyRule(string ndfText,BalanceRule rule,IReadOnlyList<ManualObjectList>? manualLists=null)
    {
        if(!rule.Enabled || !double.IsFinite(rule.Value) || string.IsNullOrWhiteSpace(rule.PropertyPath)) return new(ndfText,[]);
        var setText=rule.Operation==RuleOperation.Set && !string.IsNullOrWhiteSpace(rule.SetValue) ? rule.SetValue.Trim() : null;
        var filter=rule.TargetFilter.Trim();
        HashSet<string>? names=null;
        if(filter.StartsWith("List:",Ignore))
        {
            var lists=manualLists?.Where(l=>l.Name.Equals(filter[5..].Trim(),Ignore) &&
                WarnoRulePresets.Canonical(l.RelativeNdfPath).Equals(WarnoRulePresets.Canonical(rule.RelativeNdfPath),Ignore)).ToList();
            if(lists?.Count!=1 || filter[5..].Trim().Length==0) return new(ndfText,[]);
            names=new(lists[0].ObjectNames,StringComparer.OrdinalIgnoreCase);
        }
        return Patch(ndfText,rule.Name,rule.RelativeNdfPath,rule.PropertyPath,
            obj=>names?.Contains(obj.Name)??Matches(obj,filter),
            (v,old)=>v is not (NdfPrimitiveValue or NdfBinaryExpressionValue) ? old
                : setText!=null ? setText
                : Update(old,rule));
    }

    public static NdfPatchResult ApplyOverride(string ndfText,NdfOverride ov)
    {
        if(!ov.Enabled || string.IsNullOrWhiteSpace(ov.ObjectName) || string.IsNullOrWhiteSpace(ov.PropertyPath) ||
            string.IsNullOrWhiteSpace(ov.NewValue)) return new(ndfText,[]);
        return Patch(ndfText,"Override: "+ov.ObjectName,ov.RelativeNdfPath,ov.PropertyPath,
            o=>o.Name.Equals(ov.ObjectName.Trim(),Ignore),(_,_)=>ov.NewValue.Trim());
    }

    private static NdfPatchResult Patch(string text,string name,string file,string path,
        Func<NdfObject,bool> matches,Func<NdfValue,string,string> change)
    {
        var select=Selector(path);
        var plainName=IsPlainName(path);
        var edits=new List<RuleEditPreview>();
        var result=new StringBuilder();
        int cursor=0;
        foreach(var obj in NdfParser.Parse(text).Objects)
        {
            if(obj.IsAlias || obj.Name.Length==0 || !matches(obj)) continue;
            var hits=Fields(obj).Where(f=>f.Value.Start>=cursor && select(f.Path)).ToList();
            // A bare property name matches every field ending in that name (e.g. MaxSpeedInKmph in two
            // helicopter modules). Flag it so the preview shows that more than one field changes.
            var warning=plainName && hits.Count>1
                ? $"'{path.Trim()}' matches {hits.Count} fields in this object: {string.Join(", ",hits.Select(h=>h.Path))}. Use a full path to target one."
                : null;
            foreach(var (field,v) in hits)
            {
                if(v.Start<cursor) continue;
                var old=text[v.Start..v.End];
                var next=change(v,old);
                if(old==next) continue;
                edits.Add(new(name,file,obj.Name,field,old,next,v.Line,warning));
                result.Append(text,cursor,v.Start-cursor).Append(next);
                cursor=v.End;
            }
        }
        return new(cursor==0 ? text : result.Append(text,cursor,text.Length-cursor).ToString(),edits);
    }

    [GeneratedRegex(@"^([+-]?\d+(?:\.\d+)?(?:[Ee][+-]?\d+)?)(\s*\*\s*[A-Za-z_]\w*)?$")]
    private static partial Regex Numeric();
    private static string Update(string old,BalanceRule rule)
    {
        var m=Numeric().Match(old);
        var culture=CultureInfo.InvariantCulture;
        if(!m.Success || !decimal.TryParse(m.Groups[1].Value,NumberStyles.Float,culture,out var x)) return old;
        var operand=(decimal)rule.Value;
        var next=rule.Operation switch
        {
            RuleOperation.Add=>x+operand,
            RuleOperation.Multiply=>x*operand,
            RuleOperation.PercentChange=>x*(1+operand/100),
            RuleOperation.Set=>operand,
            _=>x
        };
        var fractional=m.Groups[1].Value.Contains('.');
        if(!fractional && rule.Operation is RuleOperation.Multiply or RuleOperation.PercentChange)
            next=Math.Round(next,MidpointRounding.AwayFromZero);
        if(next==x) return old;
        var raw=next.ToString("0.############################",culture);
        if(fractional && !raw.Contains('.')) raw+=".0";
        return raw+m.Groups[2].Value;
    }

    /// <summary>
    /// Adds each tag to the TagSet of every object it lists, in one pass over the file. A tag already in an object's
    /// TagSet is left alone; the new entry uses the same quote style as the TagSet's existing ones.
    /// </summary>
    public static NdfPatchResult ApplyTags(string ndfText,IReadOnlyList<ProjectTag> tags,string relativePath)
    {
        var wanted=new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach(var tag in tags.Where(t=>t.Enabled && ProjectTag.IsValidName(t.Name)))
            foreach(var name in tag.ObjectNames)
            {
                if(!wanted.TryGetValue(name,out var list)) wanted[name]=list=[];
                if(!list.Contains(tag.Name,StringComparer.OrdinalIgnoreCase)) list.Add(tag.Name);
            }
        if(wanted.Count==0) return new(ndfText,[]);
        var inserts=new List<(int Pos,string Text)>();
        var edits=new List<RuleEditPreview>();
        foreach(var obj in NdfParser.Parse(ndfText).Objects)
        {
            if(obj.IsAlias || obj.Name.Length==0 || !wanted.TryGetValue(obj.Name,out var names)) continue;
            var tagSets=Fields(obj).Where(f=>f.Path.Split('.').Last().Equals("TagSet",Ignore)).Select(f=>f.Value).OfType<NdfListValue>().ToList();
            if(tagSets.Count!=1) continue;
            var list=tagSets[0];
            var existing=list.Items.OfType<NdfPrimitiveValue>().Select(i=>i.Raw.Trim().Trim('\'','"')).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var quote=list.Items.OfType<NdfPrimitiveValue>().Select(i=>i.Raw.Trim()).FirstOrDefault(r=>r.Length>0) is { } first && first[0]=='\'' ? "'" : "\"";
            var add=names.Where(n=>!existing.Contains(n)).ToList();
            if(add.Count==0) continue;
            var text=string.Join(", ",add.Select(n=>quote+n+quote));
            var last=list.Items.LastOrDefault();
            inserts.Add(last is null ? (list.End-1," "+text+" ") : (last.End,", "+text));
            foreach(var n in add) edits.Add(new("Tag "+n,relativePath,obj.Name,"TagSet","",quote+n+quote,list.Line));
        }
        if(inserts.Count==0) return new(ndfText,[]);
        var result=new StringBuilder(ndfText);
        foreach(var (pos,text) in inserts.OrderByDescending(i=>i.Pos)) result.Insert(pos,text);
        return new(result.ToString(),edits);
    }

    public static NdfPatchResult ApplyAdditive(string ndfText,AdditiveOperation op)
    {
        var unchanged=new NdfPatchResult(ndfText,[]);
        if(!op.Enabled || string.IsNullOrWhiteSpace(op.TargetOrTemplateObject)) return unchanged;
        var doc=NdfParser.Parse(ndfText);
        var obj=doc.FindObject(op.TargetOrTemplateObject.Trim());
        if(obj==null || obj.IsAlias) return unchanged;
        var nl=ndfText.Contains("\r\n")?"\r\n":"\n";
        var name=obj.Name;
        var key=op.PropertyName.Trim();
        var value=op.ValueOrElement.Trim();
        string output;
        var line=obj.Line;
        if(op.Kind==AdditiveOperationKind.CloneObjectFromTemplate)
        {
            name=op.NewObjectName.Trim();
            if(!Regex.IsMatch(name,@"^[A-Za-z_]\w*$") || doc.FindObject(name)!=null) return unchanged;
            var clone=ndfText[obj.Start..obj.End];
            if(obj.FindProperty("DescriptorId")?.Value is NdfPrimitiveValue id && id.Raw.StartsWith("GUID:",Ignore))
            {
                var guid=string.IsNullOrWhiteSpace(op.GeneratedGuid)?Guid.NewGuid():Guid.Parse(op.GeneratedGuid);
                clone=clone[..(id.Start-obj.Start)]+$"GUID:{{{guid:D}}}"+clone[(id.End-obj.Start)..];
            }
            int start=obj.NameStart-obj.Start;
            clone=clone[..start]+name+clone[(start+obj.Name.Length)..];
            foreach(var (from,to) in op.ReferenceReplacements)
            {
                if(!Regex.IsMatch(to,@"^[A-Za-z_]\w*$")) throw new InvalidDataException("Invalid replacement name.");
                var prior=clone;
                clone=Regex.Replace(clone,@"(?<=/)"+Regex.Escape(from)+@"(?!\w)",_=>to);
                if(prior==clone) throw new InvalidDataException($"Missing reference to {from} in {obj.Name}.");
            }
            output=ndfText+nl+nl+clone;
            line=ndfText.Count(c=>c=='\n')+3;
            key="Clone";
            value=name;
        }
        else
        {
            if(key.Length==0 || value.Length==0) return unchanged;
            if(op.Kind==AdditiveOperationKind.AddPropertyToObject)
            {
                if(!Regex.IsMatch(key,@"^[A-Za-z_]\w*$") || obj.FindProperty(key)!=null) return unchanged;
                output=ndfText.Insert(obj.End-1,$"{nl}    {key} = {value}{nl}");
            }
            else
            {
                var select=Selector(key);
                var lists=Fields(obj).Where(f=>select(f.Path)).Select(f=>f.Value).OfType<NdfListValue>().ToList();
                if(lists.Count!=1) return unchanged;
                var list=lists[0];
                line=list.Line;
                var insert=list.Items.LastOrDefault()?.End;
                output=insert is int pos ? ndfText.Insert(pos,", "+value) : ndfText.Insert(list.End-1," "+value+" ");
            }
        }
        return new(output,[new(op.Kind.ToString(),op.RelativeNdfPath,name,key,"",value,line)]);
    }
}
