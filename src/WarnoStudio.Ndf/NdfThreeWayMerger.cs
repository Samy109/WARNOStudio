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
        var docs=new[]{NdfParser.Parse(vanillaText),NdfParser.Parse(primaryText),NdfParser.Parse(secondaryText)};
        static Dictionary<string,NdfObject>? Index(NdfDocument doc)
        {
            var map=new Dictionary<string,NdfObject>();
            foreach(var o in doc.Objects.Where(o=>o.Name.Length>0)) if(!map.TryAdd(o.Name,o)) return null;
            return map;
        }
        var baseline=Index(docs[0]);
        var top=Index(docs[1]);
        var bottom=Index(docs[2]);
        if(docs.Any(d=>d.SkippedTokens>0) || baseline==null || top==null || bottom==null)
        {
            // The structure can't be trusted (unparsed tokens or duplicate names): merge line by line instead.
            var lines=SequenceMerge.MergeLines(vanillaText,primaryText,secondaryText);
            if(lines is { } merged)
            {
                for(int i=0;i<merged.Conflicts;i++) conflicts.Add(new("(file)","(lines)",primaryModName,"(primary lines)",secondaryModName,"(secondary lines)"));
                return new(merged.Text,1,conflicts);
            }
            conflicts.Add(new("(file)","(file)",primaryModName,"(whole file)",secondaryModName,"(whole file)"));
            return new(primaryText,0,conflicts);
        }
        var edits=new List<(int Start,int End,string Text)>();
        var nl=primaryText.Contains("\r\n")?"\r\n":"\n";
        string Raw(string text,NdfObject? o)=>o==null?"":text[o.Start..o.End];
        string Value(string text,NdfProperty? p)=>p==null?"":text[p.Value.Start..p.Value.End];
        // Depth of the object being merged: 0 for top-level declarations, +1 per nested object.
        var depth=0;
        var conflictDepth=new List<int>();
        void Conflict(string name,string path,string a,string b)
        {
            conflicts.Add(new(name,path,primaryModName,a,secondaryModName,b));
            conflictDepth.Add(depth);
        }
        // A nested object (TResistanceTypeRTTI, TBlindageProperties, a module in ModulesDescriptors...) is one value.
        // When both mods changed it and disagree on any of its own fields, the higher-priority mod's whole object is
        // kept: mixing fields from both (one mod's Family with the other's Index) gives a value neither mod wrote.
        void MergeNested(string name,string path,NdfObject original,NdfObject a,NdfObject b,int close,string left,string right)
        {
            var editMark=edits.Count;
            var conflictMark=conflicts.Count;
            depth++;
            MergeFields(name,path+".",original,a,b,close);
            depth--;
            var clash=false;
            for(var i=conflictMark;i<conflicts.Count;i++) if(conflictDepth[i]==depth+1) clash=true;
            if(!clash) return;
            edits.RemoveRange(editMark,edits.Count-editMark);
            conflicts.RemoveRange(conflictMark,conflicts.Count-conflictMark);
            conflictDepth.RemoveRange(conflictMark,conflictDepth.Count-conflictMark);
            conflicts.Add(new(name,path,primaryModName,left,secondaryModName,right));
            conflictDepth.Add(-1);   // settled here: the enclosing object keeps its other merged fields
        }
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
                    MergeNested(name,path,x.Object,y.Object,z.Object,y.End-1,av,bv);
                    continue;
                }
                if(old?.Value is NdfListValue lk && first?.Value is NdfListValue mk && second?.Value is NdfListValue nk
                    && !(lk.Items.Count==mk.Items.Count && mk.Items.Count==nk.Items.Count))
                {
                    if(!MergeKeyedList(name,path,lk,mk,nk) && !MergeListBySequence(name,path,lk,mk,nk)) Conflict(name,path,av,bv);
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
                            MergeNested(name,$"{path}[{i}]",d.Object,e.Object,f.Object,v.End-1,left,right);
                        else Conflict(name,$"{path}[{i}]",left,right);
                    }
                    continue;
                }
                Conflict(name,path,av,bv);
            }
        }
        // Merges lists whose lengths differ by matching items on a key instead of by position:
        // objects by type name (ModulesDescriptors), named declarations by name, MAP entries by key,
        // and non-numeric values (TagSet strings, ~/ references) by value, so the list behaves as a set.
        // Returns false when items can't be keyed uniquely; the caller then reports a whole-list conflict.
        bool MergeKeyedList(string name,string path,NdfListValue original,NdfListValue a,NdfListValue b)
        {
            Dictionary<string,NdfValue>? Keyed(NdfListValue list,string text)
            {
                var map=new Dictionary<string,NdfValue>(StringComparer.Ordinal);
                foreach(var item in list.Items)
                {
                    string? key=item switch
                    {
                        NdfObjectValue o when o.Object.TypeName.Length>0 => o.Object.TypeName,
                        NdfDeclarationValue d => d.Name+" is",
                        NdfTupleValue t when list.IsMap && t.Elements.Count==2 => text[t.Elements[0].Start..t.Elements[0].End],
                        NdfPrimitiveValue p when !double.TryParse(p.Raw,System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture,out _) => p.Raw,
                        _ => null
                    };
                    if(key==null || !map.TryAdd(key,item)) return null;
                }
                return map;
            }
            if(original.IsMap!=a.IsMap || a.IsMap!=b.IsMap) return false;
            var ok=Keyed(original,vanillaText); var mk=Keyed(a,primaryText); var nk=Keyed(b,secondaryText);
            if(ok==null || mk==null || nk==null) return false;
            string T(string text,NdfValue v)=>text[v.Start..v.End];
            void RemoveItem(NdfValue v)
            {
                int end=v.End;
                while(end<primaryText.Length && char.IsWhiteSpace(primaryText[end])) end++;
                if(end<primaryText.Length && primaryText[end]==',') { edits.Add((v.Start,end+1,"")); return; }
                int start=v.Start-1;
                while(start>a.Start && char.IsWhiteSpace(primaryText[start])) start--;
                edits.Add((primaryText[start]==',' ? start : v.Start,v.End,""));
            }
            foreach(var (key,u) in ok)
            {
                mk.TryGetValue(key,out var v);
                nk.TryGetValue(key,out var w);
                var before=T(vanillaText,u);
                var itemPath=$"{path}[{key}]";
                if(w==null)
                {
                    if(v==null) continue;
                    if(T(primaryText,v)==before) RemoveItem(v);
                    else Conflict(name,itemPath,T(primaryText,v),"(removed)");
                    continue;
                }
                var right=T(secondaryText,w);
                if(v==null)
                {
                    if(right!=before) Conflict(name,itemPath,"(removed)",right);
                    continue;
                }
                var left=T(primaryText,v);
                if(right==before || left==right) continue;
                if(left==before) edits.Add((v.Start,v.End,right));
                else if(u is NdfObjectValue d && v is NdfObjectValue e && w is NdfObjectValue f &&
                    d.Object.TypeName==e.Object.TypeName && e.Object.TypeName==f.Object.TypeName)
                    MergeNested(name,itemPath,d.Object,e.Object,f.Object,v.End-1,left,right);
                else Conflict(name,itemPath,left,right);
            }
            var added=nk.Where(x=>!ok.ContainsKey(x.Key)).ToList();
            foreach(var (key,w) in added.Where(x=>mk.ContainsKey(x.Key)))
                if(T(primaryText,mk[key])!=T(secondaryText,w))
                    Conflict(name,$"{path}[{key}]",T(primaryText,mk[key]),T(secondaryText,w));
            var inserts=added.Where(x=>!mk.ContainsKey(x.Key)).Select(x=>T(secondaryText,x.Value)).ToList();
            if(inserts.Count>0)
            {
                // Insert after the primary's last item (and its trailing comma, if any), before the closing bracket.
                int close=a.End-1;
                int pos=close;
                while(pos>a.Start && char.IsWhiteSpace(primaryText[pos-1])) pos--;
                var prev=primaryText[pos-1];
                var multiline=primaryText.AsSpan(a.Start,a.End-a.Start).Contains('\n');
                string separator;
                if(multiline)
                {
                    var anchor=a.Items.Count>0 ? a.Items[0].Start : close;
                    var lineStart=primaryText.LastIndexOf('\n',Math.Max(anchor-1,0))+1;
                    var indent=new string(primaryText.AsSpan(lineStart,anchor-lineStart).ToArray().TakeWhile(char.IsWhiteSpace).ToArray());
                    if(a.Items.Count==0) indent+="    ";
                    separator=nl+indent;
                }
                else separator=" ";
                var sb=new System.Text.StringBuilder();
                var needComma=prev!='[' && prev!=',';
                foreach(var item in inserts)
                {
                    if(needComma) sb.Append(',');
                    sb.Append(separator).Append(item);
                    needComma=true;
                }
                if(prev==',' && multiline) sb.Append(',');
                edits.Add((pos,pos,sb.ToString()));
            }
            return true;
        }
        static string Norm(string s)=>System.Text.RegularExpressions.Regex.Replace(s,@"\s+"," ").Trim();
        // Merges one list item that both mods edited in place, field by field, by merging it as a stand-alone object.
        string? MergeItem(string name,string path,string o,string a,string b)
        {
            const string wrapper="__WarnoStudioMergeItem";
            static NdfObject? AsObject(string text)
            {
                var doc=NdfParser.Parse(text);
                return doc.SkippedTokens==0 && doc.Objects.Count==1 && !doc.Objects[0].IsAlias ? doc.Objects[0] : null;
            }
            var wo=$"{wrapper} is {o}"; var wa=$"{wrapper} is {a}"; var wb=$"{wrapper} is {b}";
            var (x,y,z)=(AsObject(wo),AsObject(wa),AsObject(wb));
            if(x==null || y==null || z==null || x.TypeName!=y.TypeName || y.TypeName!=z.TypeName) return null;
            var nested=Merge(wo,primaryModName,wa,secondaryModName,wb);
            if(!nested.MergedText.StartsWith(wrapper+" is ",StringComparison.Ordinal)) return null;
            foreach(var c in nested.Conflicts) conflicts.Add(c with { ObjectName=name, PropertyName=$"{path}[{y.TypeName}].{c.PropertyName}" });
            return nested.MergedText[(wrapper.Length+4)..];
        }
        // Item-by-item (diff3) merge for lists that can't be keyed: keeps both mods' insertions, removals and edits;
        // only items both mods changed differently go to the primary. Rebuilds the list in the primary's layout.
        bool MergeListBySequence(string name,string path,NdfListValue original,NdfListValue a,NdfListValue b)
        {
            var oi=original.Items.Select(i=>vanillaText[i.Start..i.End]).ToList();
            var ai=a.Items.Select(i=>primaryText[i.Start..i.End]).ToList();
            var bi=b.Items.Select(i=>secondaryText[i.Start..i.End]).ToList();
            var merged=SequenceMerge.Merge<string>(oi,ai,bi,(x,y)=>Norm(x)==Norm(y),
                (o,x,y)=>MergeItem(name,path,o,x,y),
                h=>Conflict(name,path,string.Join(", ",h.Primary),string.Join(", ",h.Secondary)));
            if(merged==null) return false;
            int open=primaryText.IndexOf('[',a.Start);
            int close=a.End-1;
            if(open<0 || open>=close || primaryText[close]!=']') return false;
            var inner=primaryText[(open+1)..close];
            string text;
            if(inner.Contains('\n'))
            {
                var closeLine=primaryText.LastIndexOf('\n',close-1)+1;
                var closeIndent=primaryText[closeLine..close];
                if(closeIndent.Any(c=>!char.IsWhiteSpace(c))) closeIndent="";
                var itemIndent=closeIndent+"    ";
                if(a.Items.Count>0)
                {
                    var first=a.Items[0].Start;
                    var line=primaryText.LastIndexOf('\n',first-1)+1;
                    var lead=primaryText[line..first];
                    if(lead.All(char.IsWhiteSpace)) itemIndent=lead;
                }
                var trailing=a.Items.Count>0 && primaryText[a.Items[^1].End..close].TrimStart().StartsWith(',');
                text=merged.Count==0 ? nl+closeIndent
                    : nl+itemIndent+string.Join(","+nl+itemIndent,merged)+(trailing?",":"")+nl+closeIndent;
            }
            else text=string.Join(", ",merged);
            edits.Add((open+1,close,text));
            return true;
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
            else if(orig==null && a!=null && b!=null && !a.IsAlias && !b.IsAlias && a.TypeName==b.TypeName)
                MergeFields(name,"",new NdfObject{TypeName=a.TypeName},a,b,a.End-1); // both mods added it: union of fields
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
