namespace Sm3dwEditor;

using Dict = System.Collections.Generic.Dictionary<string, object>;

/// <summary>A loaded stage: its inner SARC files and the parsed Map BYML tree.</summary>
public sealed class Level
{
    public string Path;
    public Dictionary<string, byte[]> Files;
    public string MapName;
    public Dict Tree;

    static readonly string[] ObjLists =
        { "ObjectList", "AreaList", "PlayerList", "GoalList", "CheckPointList",
          "SkyList", "DemoObjList", "Objs" };

    public Level(string path)
    {
        Path = path;
        var raw = File.ReadAllBytes(path);
        var dec = (raw.Length >= 4 && raw[0] == 'Y' && raw[1] == 'a' && raw[2] == 'z' && raw[3] == '0')
            ? Formats.Yaz0Decompress(raw) : raw;
        Files = Formats.SarcRead(dec);
        MapName = Files.Keys.First(n => n.EndsWith("Map.byml"));
        Tree = (Dict)Formats.BymlRead(Files[MapName]);
    }

    public struct Obj { public string List; public Dict Data; }

    public List<Obj> Objects()
    {
        var outp = new List<Obj>();
        foreach (var lst in ObjLists)
        {
            if (Tree.TryGetValue(lst, out var v) && v is List<object> l)
                foreach (var o in l)
                    if (o is Dict d && d.ContainsKey("Translate"))
                        outp.Add(new Obj { List = lst, Data = d });
        }
        return outp;
    }

    public void Save(string path = null)
    {
        path ??= Path;
        if (File.Exists(path) && !File.Exists(path + ".bak"))
            File.Copy(path, path + ".bak");
        Files[MapName] = Formats.BymlWrite(Tree);
        File.WriteAllBytes(path, Formats.Yaz0Compress(Formats.SarcWrite(Files)));
    }

    public static float V(Dict d, string grp, string ax)
        => d.TryGetValue(grp, out var g) && g is Dict gd && gd.TryGetValue(ax, out var val)
           ? Convert.ToSingle(val) : 0f;

    public static void SetV(Dict d, string grp, string ax, float value)
    {
        if (d.TryGetValue(grp, out var g) && g is Dict gd) gd[ax] = value;
    }

    public static string ModelOf(Dict d)
        => (d.TryGetValue("ModelName", out var m) && m is string ms) ? ms
         : (d.TryGetValue("UnitConfigName", out var u) && u is string us) ? us
         : (d.TryGetValue("Id", out var i) && i is string ids) ? ids : "?";
}
