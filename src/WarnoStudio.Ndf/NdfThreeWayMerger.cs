namespace WarnoStudio.Ndf;

public sealed record NdfMergeConflict(
    string ObjectName,
    string PropertyName,
    string WinningMod,
    string WinningValue,
    string LosingMod,
    string LosingValue);

public sealed record NdfThreeWayMergeResult(
    string MergedText,
    int MergedPropertyCount,
    IReadOnlyList<NdfMergeConflict> Conflicts);

/// <summary>
/// Property-level 3-way merger for WARNO NDF text files:
/// given a vanilla baseline and two modified versions (primary wins conflicts),
/// keeps all non-overlapping changes from both mods and reports exact property conflicts.
/// </summary>
public static class NdfThreeWayMerger
{
    public static NdfThreeWayMergeResult Merge(
        string vanillaText,
        string primaryModName,
        string primaryText,
        string secondaryModName,
        string secondaryText)
    {
        var conflicts = new List<NdfMergeConflict>();
        if (primaryText == vanillaText) return new(secondaryText,secondaryText==vanillaText?0:1,conflicts);
        if (secondaryText == vanillaText || secondaryText==primaryText) return new(primaryText,1,conflicts);
        static Dictionary<string,NdfObject> Index(string source) => NdfParser.Parse(source).Objects
            .Where(o=>o.Name.Length>0).ToDictionary(o=>o.Name);
        var baseline=Index(vanillaText);
        var top=Index(primaryText);
        var bottom=Index(secondaryText);
        var edits=new List<(int Start,int End,string Text)>();
        var nl=primaryText.Contains("\r\n")?"\r\n":"\n";
        string Raw(string text,NdfObject? o)=>o==null?"":text[o.Start..o.End];
        string Value(string text,NdfProperty? p)=>p==null?"":text[p.Value.Start..p.Value.End];
        void Conflict(string name,string path,string a,string b)=>conflicts.Add(new(name,path,primaryModName,a,secondaryModName,b));
        void Remove(int start,int end)
        {
            if(end<primaryText.Length && primaryText[end]==',') end++;
            edits.Add((start,end,""));
        }
        void MergeFields(string name,string prefix,NdfObject original,NdfObject a,NdfObject b,int close)
        {
            foreach(var key in original.Properties.Concat(b.Properties).Select(p=>p.Name).Distinct())
            {
                var old=original.FindProperty(key);
                var first=a.FindProperty(key);
                var second=b.FindProperty(key);
                var ov=Value(vanillaText,old);
                var av=Value(primaryText,first);
                var bv=Value(secondaryText,second);
                if(ov==bv || av==bv) continue;
                var path=prefix+key;
                if(av==ov)
                {
                    if(first==null) edits.Add((close,close,$"{nl}    {key} = {bv}{nl}"));
                    else if(second==null) Remove(first.Start,first.Value.End);
                    else edits.Add((first.Value.Start,first.Value.End,bv));
                    continue;
                }
                if(old?.Value is NdfObjectValue x && first?.Value is NdfObjectValue y && second?.Value is NdfObjectValue z
                    && x.Object.TypeName==y.Object.TypeName && x.Object.TypeName==z.Object.TypeName)
                {
                    MergeFields(name,path+".",x.Object,y.Object,z.Object,y.End-1);
                    continue;
                }
                if(old?.Value is NdfListValue l && first?.Value is NdfListValue m && second?.Value is NdfListValue n
                    && l.Items.Count==m.Items.Count && m.Items.Count==n.Items.Count)
                {
                    for(int i=0;i<l.Items.Count;i++)
                    {
                        var u=l.Items[i]; var v=m.Items[i]; var w=n.Items[i];
                        var before=vanillaText[u.Start..u.End];
                        var left=primaryText[v.Start..v.End];
                        var right=secondaryText[w.Start..w.End];
                        if(right==before || left==right) continue;
                        if(left==before) edits.Add((v.Start,v.End,right));
                        else if(u is NdfObjectValue d && v is NdfObjectValue e && w is NdfObjectValue f &&
                            d.Object.TypeName==e.Object.TypeName && e.Object.TypeName==f.Object.TypeName)
                            MergeFields(name,$"{path}[{i}].",d.Object,e.Object,f.Object,v.End-1);
                        else Conflict(name,$"{path}[{i}]",left,right);
                    }
                    continue;
                }
                Conflict(name,path,av,bv);
            }
        }
        foreach(var name in baseline.Keys.Union(bottom.Keys))
        {
            var orig=baseline.GetValueOrDefault(name);
            var a=top.GetValueOrDefault(name);
            var b=bottom.GetValueOrDefault(name);
            var before=Raw(vanillaText,orig);
            var left=Raw(primaryText,a);
            var right=Raw(secondaryText,b);
            if(right==before || left==right) continue;
            if(left==before)
            {
                if(a==null) edits.Add((primaryText.Length,primaryText.Length,nl+right+nl));
                else if(b==null) Remove(a.Start,a.End);
                else edits.Add((a.Start,a.End,right));
            }
            else if(orig!=null && a!=null && b!=null && !orig.IsAlias && !a.IsAlias && !b.IsAlias &&
                    orig.TypeName==a.TypeName && orig.TypeName==b.TypeName)
                MergeFields(name,"",orig,a,b,a.End-1);
            else Conflict(name,"(object)",left,right);
        }
        var output=new System.Text.StringBuilder();
        var cursor=0;
        foreach(var (start,end,text) in edits.OrderBy(e=>e.Start))
        {
            output.Append(primaryText,cursor,start-cursor).Append(text);
            cursor=end;
        }
        return new(output.Append(primaryText,cursor,primaryText.Length-cursor).ToString(),edits.Count,conflicts);
    }
}
