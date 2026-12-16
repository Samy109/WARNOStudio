using System.Text;
using WarnoStudio.Ndf.Binary;

namespace WarnoStudio.Warno;

// Reader for the fixed-width properties used by TextureSmall and command-point add-ons.
// Unknown property layouts are skipped rather than guessing an offset within the object.
internal sealed class DescriptorTable
{
    private readonly string[] classes;
    private readonly string[] properties;
    private readonly string[] strings;
    private readonly byte[] objects;

    public DescriptorTable(byte[] file)
    {
        var data=NdfBinaryContainer.Decompress(file);
        byte[] Chunk(string name)
        {
            if(!data.Chunks.TryGetValue(name,out var part)) throw new InvalidDataException($"Missing {name}");
            return data.LogicalBytes.AsSpan((int)part.Offset,(int)part.Size).ToArray();
        }
        classes=Names(Chunk("CLAS"));
        properties=Names(Chunk("PROP"),4);
        strings=Names(Chunk("STRG"));
        objects=Chunk("OBJE");
    }

    private static string[] Names(byte[] chunk,int extra=0)
    {
        var values=new List<string>();
        for(int i=0;i<chunk.Length;)
        {
            if(chunk.Length-i<4) throw new InvalidDataException("Incomplete string table.");
            var size=BitConverter.ToInt32(chunk,i);
            i+=4;
            if(size<0 || size>chunk.Length-i-extra) throw new InvalidDataException("Invalid string table.");
            values.Add(Encoding.UTF8.GetString(chunk,i,size));
            i+=size+extra;
        }
        return values.ToArray();
    }

    public string? Text(int index) => (uint)index<strings.Length?strings[index]:null;
    internal sealed record Row(int Index,string Type,Dictionary<string,int[]> Values)
    {
        public int Integer(string key,int fallback=-1)=>Values.TryGetValue(key,out var v)?v[0]:fallback;
        public float Coordinate(string key,int axis)=>Values.TryGetValue(key,out var v) && v.Length>axis ?
            BitConverter.Int32BitsToSingle(v[axis]):0;
    }

    public IEnumerable<Row> Read(params string[] wanted)
    {
        int index=0;
        for(int start=0;start<=objects.Length-8;index++)
        {
            int end=start;
            while(end<=objects.Length-4 && BitConverter.ToUInt32(objects,end)!=0xabababab) end+=4;
            if(end>objects.Length-4) yield break;
            var type=BitConverter.ToInt32(objects,start);
            int pos=start+4;
            start=end+4;
            if((uint)type>=classes.Length || !wanted.Contains(classes[type])) continue;
            var values=new Dictionary<string,int[]>();
            while(pos<=end-8)
            {
                int key=BitConverter.ToInt32(objects,pos);
                int kind=BitConverter.ToInt32(objects,pos+4);
                var count=kind switch { 2 or 5 or 7 or 28=>1,31 or 33=>2,9=>3,26=>4,_=>0 };
                if((uint)key>=properties.Length || count==0 || pos+8+4*count>end) break;
                pos+=8;
                var raw=new int[count];
                for(int i=0;i<count;i++,pos+=4) raw[i]=BitConverter.ToInt32(objects,pos);
                values[properties[key]]=raw;
            }
            if(pos==end) yield return new(index,classes[type],values);
        }
    }
}
