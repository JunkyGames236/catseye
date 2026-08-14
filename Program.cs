using System.Windows.Forms;

namespace Sm3dwEditor;

static class Program
{
    // Populated from saved Settings on launch (first run prompts the user).
    public static string RomfsStage;
    public static string RomfsObject;
    public static string Default => Path.Combine(RomfsStage, "CourseSelectW1Zone.szs");

    /// <summary>Load saved folders, prompting on first launch. False = user cancelled.</summary>
    static bool EnsureSettings()
    {
        var s = Settings.Load();
        if (s == null || !s.Valid)
        {
            s = Settings.Prompt(s);
            if (s == null) return false;
            s.Save();
        }
        RomfsStage = s.StageData;
        RomfsObject = s.ObjectData;
        return true;
    }

    /// <summary>Re-prompt for folders and persist (Change RomFS folders… menu).</summary>
    public static bool ChangeFolders()
    {
        var cur = new Settings { StageData = RomfsStage, ObjectData = RomfsObject };
        var s = Settings.Prompt(cur);
        if (s == null) return false;
        s.Save();
        RomfsStage = s.StageData;
        RomfsObject = s.ObjectData;
        return true;
    }

    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        if (!EnsureSettings()) return; // user cancelled folder setup

        // Sm3dwEditor.exe --dumptex <ModelName> <TextureName>  -> writes <TextureName>.png via the real C# decoder
        if (args.Length >= 3 && args[0] == "--dumptex")
        {
            string p = Path.Combine(RomfsObject, args[1] + ".szs");
            var raw = File.ReadAllBytes(p);
            var dec = (raw[0] == 'Y' && raw[1] == 'a') ? Formats.Yaz0Decompress(raw) : raw;
            var files = Formats.SarcRead(dec);
            var bfr = files[files.Keys.First(n => n.EndsWith(".bfres"))];
            var t = Bntx.DecodeByName(bfr, args[2]);
            if (t == null) { Console.WriteLine("decode returned null"); return; }
            using var bmp = new System.Drawing.Bitmap(t.W, t.H);
            for (int y = 0; y < t.H; y++)
                for (int x = 0; x < t.W; x++)
                {
                    int i = (y * t.W + x) * 4;
                    bmp.SetPixel(x, y, System.Drawing.Color.FromArgb(t.Rgba[i + 3], t.Rgba[i], t.Rgba[i + 1], t.Rgba[i + 2]));
                }
            string outp = args[2] + ".png";
            bmp.Save(outp, System.Drawing.Imaging.ImageFormat.Png);
            Console.WriteLine($"wrote {outp} ({t.W}x{t.H})");
            return;
        }

        // Hidden self-test:  Sm3dwEditor.exe --selftest <file.szs>
        if (args.Length >= 1 && args[0] == "--selftest")
        {
            SelfTest.Run(args.Length >= 2 ? args[1] : Default);
            return;
        }
        // Sm3dwEditor.exe --dumpobj <ModelName>   -> writes <ModelName>.obj from real BFRES
        if (args.Length >= 1 && args[0] == "--dumpobj")
        {
            string model = args.Length >= 2 ? args[1] : "Bird";
            var meshes = Bfres.LoadObject(RomfsObject, model);
            Console.WriteLine($"{model}: {meshes.Count} mesh(es)");
            var sb = new System.Text.StringBuilder();
            int vbase = 0;
            foreach (var m in meshes)
            {
                int nv = m.Positions.Length / 3;
                Console.WriteLine($"  '{m.Name}': {nv} verts, {m.Indices.Length / 3} tris");
                sb.AppendLine($"o {m.Name}");
                for (int i = 0; i < nv; i++)
                    sb.AppendLine($"v {m.Positions[i*3]:F4} {m.Positions[i*3+1]:F4} {m.Positions[i*3+2]:F4}");
                for (int i = 0; i + 2 < m.Indices.Length; i += 3)
                    sb.AppendLine($"f {m.Indices[i]+1+vbase} {m.Indices[i+1]+1+vbase} {m.Indices[i+2]+1+vbase}");
                vbase += nv;
            }
            string outp = model + ".obj";
            File.WriteAllText(outp, sb.ToString());
            Console.WriteLine($"wrote {outp}");
            return;
        }
        string path = args.Length >= 1 ? args[0] : Default;
        Application.Run(new MainForm(path));
    }
}

static class SelfTest
{
    public static void Run(string szs)
    {
        Console.WriteLine($"self-test on {szs}");
        var lvl = new Level(szs);
        Console.WriteLine($"[ok] loaded {lvl.Files.Count} inner files, map={lvl.MapName}");
        var objs = lvl.Objects();
        Console.WriteLine($"[ok] {objs.Count} placeable objects");

        // BYML round-trip every inner byml
        foreach (var (name, blob) in lvl.Files)
        {
            if (!name.EndsWith(".byml")) continue;
            var tree = Formats.BymlRead(blob);
            var rewritten = Formats.BymlWrite(tree);
            var tree2 = Formats.BymlRead(rewritten);
            if (!DeepEq(tree, tree2, name, out var why)) { Console.WriteLine("[FAIL] " + why); Environment.Exit(1); }
            Console.WriteLine($"[ok] BYML round-trip {name}");
        }

        // SARC repack byte-identical
        var repacked = Formats.SarcWrite(lvl.Files);
        var files2 = Formats.SarcRead(repacked);
        foreach (var (n, b) in lvl.Files)
            if (!files2.ContainsKey(n) || !b.SequenceEqual(files2[n])) { Console.WriteLine("[FAIL] SARC " + n); Environment.Exit(1); }
        Console.WriteLine($"[ok] SARC repack byte-identical ({files2.Count} files)");

        // Yaz0 round-trip
        var comp = Formats.Yaz0Compress(repacked);
        var back = Formats.Yaz0Decompress(comp);
        if (!back.SequenceEqual(repacked)) { Console.WriteLine("[FAIL] Yaz0"); Environment.Exit(1); }
        Console.WriteLine($"[ok] Yaz0 round-trip ({repacked.Length} -> {comp.Length} -> {back.Length})");

        // Full edit pipeline
        var map = (Dictionary<string, object>)Formats.BymlRead(lvl.Files[lvl.MapName]);
        var obj0 = (Dictionary<string, object>)((List<object>)map["ObjectList"])[0];
        var tr = (Dictionary<string, object>)obj0["Translate"];
        float oldY = Convert.ToSingle(tr["Y"]);
        tr["Y"] = oldY + 100f;
        lvl.Files[lvl.MapName] = Formats.BymlWrite(map);
        var reComp = Formats.Yaz0Compress(Formats.SarcWrite(lvl.Files));
        var reFiles = Formats.SarcRead(Formats.Yaz0Decompress(reComp));
        var back0 = (Dictionary<string, object>)((List<object>)((Dictionary<string, object>)Formats.BymlRead(reFiles[lvl.MapName]))["ObjectList"])[0];
        float newY = Convert.ToSingle(((Dictionary<string, object>)back0["Translate"])["Y"]);
        if (Math.Abs(newY - (oldY + 100f)) > 1e-3) { Console.WriteLine("[FAIL] edit did not persist"); Environment.Exit(1); }
        Console.WriteLine($"[ok] full edit pipeline: Y {oldY:F1} -> {newY:F1} survived save+reload");
        Console.WriteLine("\nALL PASS");
    }

    static bool DeepEq(object a, object b, string path, out string why)
    {
        why = "";
        if (a is Dictionary<string, object> da && b is Dictionary<string, object> db)
        {
            if (da.Count != db.Count) { why = $"{path}: dict size {da.Count}!={db.Count}"; return false; }
            foreach (var k in da.Keys)
            {
                if (!db.ContainsKey(k)) { why = $"{path}: missing key {k}"; return false; }
                if (!DeepEq(da[k], db[k], path + "/" + k, out why)) return false;
            }
            return true;
        }
        if (a is List<object> la && b is List<object> lb)
        {
            if (la.Count != lb.Count) { why = $"{path}: list len {la.Count}!={lb.Count}"; return false; }
            for (int i = 0; i < la.Count; i++)
                if (!DeepEq(la[i], lb[i], $"{path}[{i}]", out why)) return false;
            return true;
        }
        if (a is null && b is null) return true;
        if (a is null || b is null) { why = $"{path}: null mismatch"; return false; }
        if (!a.Equals(b)) { why = $"{path}: {a} != {b}"; return false; }
        return true;
    }
}
