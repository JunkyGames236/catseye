using System.Numerics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Sm3dwEditor;

/// <summary>Loads real BFRES meshes per ObjectData name, caches them. Null = no model (draw box).</summary>
public static class ModelCache
{
    public sealed class Model
    {
        public List<Bfres.Mesh> Meshes;
        public Dictionary<string, Bntx.Tex> Textures;
        public Bfres.Skeleton Skel;
        public List<Fska.Clip> Clips;
        public byte[] Bytes;                 // bfres bytes (needed to evaluate animation curves)
        public bool CanAnimate => Skel != null && Clips != null && Clips.Count > 0
                                  && Meshes.Exists(m => m.Animatable);
    }
    static readonly Dictionary<string, Model> _cache = new();

    // The current level's own texture pack (e.g. EnterCatMarioStage -> EnterCatMarioTexture.szs).
    // Most course terrain/scenery ships no embedded BNTX and pulls textures from this per-level
    // pack; the SingleMode/CourseSelect packs are broader fallbacks.
    static string _levelTexBase;

    /// <summary>Tell the cache which level is loaded so it can find that level's texture pack.
    /// Resets caches because external textures differ per level.</summary>
    public static void SetLevel(string levelSzsPath)
    {
        string b = Path.GetFileNameWithoutExtension(levelSzsPath) ?? "";
        foreach (var suf in new[] { "Stage", "Zone" })
            if (b.EndsWith(suf)) { b = b[..^suf.Length]; break; }
        if (_levelTexBase == b) return;
        _levelTexBase = b;
        _sharedArchives = null;
        _cache.Clear();
    }

    // Broader shared packs, tried after the per-level pack.
    static readonly string[] SharedArchiveNames =
    {
        "SingleModeSharedTextures",
        "SingleModeSharedObjectTextures",
        "CourseSelectTexture",
    };
    static List<byte[]> _sharedArchives;
    static List<byte[]> SharedArchives()
    {
        if (_sharedArchives != null) return _sharedArchives;
        _sharedArchives = new List<byte[]>();
        // Per-level pack first (highest priority), then the broad shared packs.
        var names = new List<string>();
        if (!string.IsNullOrEmpty(_levelTexBase)) names.Add(_levelTexBase + "Texture");
        names.AddRange(SharedArchiveNames);
        foreach (var an in names)
        {
            try
            {
                string p = Path.Combine(Program.RomfsObject, an + ".szs");
                if (!File.Exists(p)) continue;
                var raw = File.ReadAllBytes(p);
                var dec = (raw[0] == 'Y' && raw[1] == 'a') ? Formats.Yaz0Decompress(raw) : raw;
                var files = Formats.SarcRead(dec);
                var bn = files.Keys.FirstOrDefault(n => n.EndsWith(".bfres"));
                if (bn != null) _sharedArchives.Add(files[bn]);
            }
            catch { /* skip a bad archive */ }
        }
        return _sharedArchives;
    }

    public static Model Load(string modelName)
    {
        if (string.IsNullOrEmpty(modelName)) return null;
        if (_cache.TryGetValue(modelName, out var m)) return m;
        Model model = null;
        try
        {
            string path = Path.Combine(Program.RomfsObject, modelName + ".szs");
            if (File.Exists(path))
            {
                var raw = File.ReadAllBytes(path);
                var dec = (raw[0] == 'Y' && raw[1] == 'a') ? Formats.Yaz0Decompress(raw) : raw;
                var files = Formats.SarcRead(dec);
                var bfresName = files.Keys.FirstOrDefault(n => n.EndsWith(".bfres"));
                if (bfresName != null)
                {
                    var bytes = files[bfresName];
                    var md = Bfres.LoadFull(bytes);
                    var meshes = md.Meshes;
                    if (meshes != null && meshes.Count > 0 && meshes[0].Positions.Length > 0)
                    {
                        // decode each distinct material albedo texture once
                        var texes = new Dictionary<string, Bntx.Tex>();
                        foreach (var me in meshes)
                        {
                            if (string.IsNullOrEmpty(me.AlbedoTex) || texes.ContainsKey(me.AlbedoTex)) continue;
                            try
                            {
                                var t = Bntx.DecodeByName(bytes, me.AlbedoTex);
                                if (t == null)
                                    foreach (var sh in SharedArchives())
                                        if ((t = Bntx.DecodeByName(sh, me.AlbedoTex)) != null) break;
                                texes[me.AlbedoTex] = t;
                            }
                            catch { texes[me.AlbedoTex] = null; }
                        }
                        List<Fska.Clip> clips = null;
                        try { clips = Fska.Load(bytes); } catch { }
                        model = new Model { Meshes = meshes, Textures = texes, Skel = md.Skel, Clips = clips, Bytes = bytes };
                    }
                }
            }
        }
        catch { model = null; }
        _cache[modelName] = model;
        return model;
    }

    // Back-compat: meshes only.
    public static List<Bfres.Mesh> Get(string modelName) => Load(modelName)?.Meshes;
}

/// <summary>Software triangle rasterizer with a z-buffer. Renders real meshes into an ARGB buffer.</summary>
public sealed class SoftRaster
{
    int _w, _h;
    int[] _color;
    float[] _depth;

    public void Resize(int w, int h)
    {
        _w = Math.Max(1, w); _h = Math.Max(1, h);
        _color = new int[_w * _h];
        _depth = new float[_w * _h];
    }

    public void Clear()
    {
        // transparent: untouched pixels show the grid/background beneath the blit
        for (int i = 0; i < _color.Length; i++) { _color[i] = 0; _depth[i] = float.MaxValue; }
    }

    static readonly Vector3 Light = Vector3.Normalize(new Vector3(0.4f, 0.8f, 0.5f));

    /// <summary>Draw one mesh. world = model matrix, vp = view*proj. tint = base color.</summary>
    public void DrawMesh(Bfres.Mesh mesh, Matrix4x4 world, Matrix4x4 vp, Color tint)
    {
        var mvp = world * vp;
        int nv = mesh.Positions.Length / 3;
        // transform verts to screen + keep world pos for normals
        var sx = new float[nv]; var sy = new float[nv]; var sz = new float[nv]; var sw = new float[nv];
        var wpos = new Vector3[nv];
        for (int i = 0; i < nv; i++)
        {
            var p = new Vector3(mesh.Positions[i*3], mesh.Positions[i*3+1], mesh.Positions[i*3+2]);
            wpos[i] = Vector3.Transform(p, world);
            var c = Vector4.Transform(new Vector4(p, 1f), mvp);
            sw[i] = c.W;
            if (c.W > 1e-5f)
            {
                sx[i] = (c.X / c.W * 0.5f + 0.5f) * _w;
                sy[i] = (1 - (c.Y / c.W * 0.5f + 0.5f)) * _h;
                sz[i] = c.Z / c.W;
            }
            else sz[i] = 2f;
        }
        float tr = tint.R, tg = tint.G, tb = tint.B;
        var idx = mesh.Indices;
        for (int t = 0; t + 2 < idx.Length; t += 3)
        {
            int a = idx[t], b = idx[t+1], c = idx[t+2];
            if (a >= nv || b >= nv || c >= nv) continue;
            if (sw[a] <= 1e-5f || sw[b] <= 1e-5f || sw[c] <= 1e-5f) continue;
            var n = Vector3.Cross(wpos[b] - wpos[a], wpos[c] - wpos[a]);
            float nl = n.Length(); if (nl < 1e-9f) continue;
            float shade = 0.35f + 0.65f * Math.Abs(Vector3.Dot(n / nl, Light));
            FillTri(sx[a], sy[a], sz[a], sx[b], sy[b], sz[b], sx[c], sy[c], sz[c],
                    (int)(tr*shade), (int)(tg*shade), (int)(tb*shade));
        }
    }

    void FillTri(float x0,float y0,float z0, float x1,float y1,float z1, float x2,float y2,float z2,
                 int r,int g,int bl)
    {
        int minx = Math.Max(0, (int)MathF.Floor(Math.Min(x0, Math.Min(x1, x2))));
        int maxx = Math.Min(_w - 1, (int)MathF.Ceiling(Math.Max(x0, Math.Max(x1, x2))));
        int miny = Math.Max(0, (int)MathF.Floor(Math.Min(y0, Math.Min(y1, y2))));
        int maxy = Math.Min(_h - 1, (int)MathF.Ceiling(Math.Max(y0, Math.Max(y1, y2))));
        if (minx > maxx || miny > maxy) return;
        float area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
        if (MathF.Abs(area) < 1e-6f) return;
        float inv = 1f / area;
        int argb = unchecked((int)0xFF000000) | (Clamp(r) << 16) | (Clamp(g) << 8) | Clamp(bl);
        for (int y = miny; y <= maxy; y++)
        {
            for (int x = minx; x <= maxx; x++)
            {
                float px = x + 0.5f, py = y + 0.5f;
                float w0 = ((x1 - px) * (y2 - py) - (x2 - px) * (y1 - py)) * inv;
                float w1 = ((x2 - px) * (y0 - py) - (x0 - px) * (y2 - py)) * inv;
                float w2 = 1f - w0 - w1;
                if (w0 < 0 || w1 < 0 || w2 < 0) continue;
                float z = w0 * z0 + w1 * z1 + w2 * z2;
                int di = y * _w + x;
                if (z < _depth[di]) { _depth[di] = z; _color[di] = argb; }
            }
        }
    }

    static int Clamp(int v) => v < 0 ? 0 : v > 255 ? 255 : v;

    public void Blit(Graphics g)
    {
        using var bmp = new Bitmap(_w, _h, PixelFormat.Format32bppArgb);
        var bd = bmp.LockBits(new Rectangle(0, 0, _w, _h), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        Marshal.Copy(_color, 0, bd.Scan0, _color.Length);
        bmp.UnlockBits(bd);
        g.DrawImage(bmp, 0, 0);
    }

    public bool Ready => _color != null;
}
