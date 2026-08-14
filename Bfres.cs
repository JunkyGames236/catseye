using System.Buffers.Binary;
using System.Numerics;

namespace Sm3dwEditor;

/// <summary>Switch BFRES v9 mesh extractor. Port of the verified Python pipeline.
/// Pool base = first 0x1000-aligned section (from RLT). Verts = pool + FVTX bufferOffset,
/// positions from _p0 (3xf32). Indices = pool + mesh memOffset, uint16.</summary>
public static class Bfres
{
    public sealed class Mesh
    {
        public string Name = "";
        public float[] Positions = Array.Empty<float>(); // xyz*n
        public float[] Normals = Array.Empty<float>();   // xyz*n authored _n0 (empty => recompute)
        public float[] Uvs = Array.Empty<float>();       // uv*n (0 if none)
        public float[] Colors = Array.Empty<float>();    // rgb*n (empty if no _c0)
        public int[] Indices = Array.Empty<int>();
        public string AlbedoTex = null;                  // BNTX texture name for this shape's material
        public int WrapU = 0, WrapV = 0;                 // sampler wrap: 0=repeat, 1=mirror, 2=clamp
        // skinning (smooth meshes only): per-vertex skeleton bone indices + weights (nv*4)
        public int[] SkinBones = Array.Empty<int>();
        public float[] SkinWeights = Array.Empty<float>();
        public bool Animatable => SkinBones.Length == Positions.Length / 3 * 4;
    }

    /// <summary>Skeleton: bind pose + hierarchy, used to drive skeletal animation.</summary>
    public sealed class Skeleton
    {
        public string[] Names;
        public int[] Parent;
        public Matrix4x4[] BindLocal;
        public Matrix4x4[] BindWorld;
        public Matrix4x4[] InvBind;
        public Dictionary<string, int> Index = new();
    }

    public sealed class ModelData { public List<Mesh> Meshes; public Skeleton Skel; }

    static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o, 2));
    static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4));
    static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o, 8));
    static float F32(byte[] b, int o) => BitConverter.ToSingle(b, o);
    static string Name(byte[] b, long o)
    {
        if (o <= 0 || o >= b.Length) return "";
        int len = U16(b, (int)o);
        return System.Text.Encoding.UTF8.GetString(b, (int)o + 2, len);
    }

    /// <summary>Find the buffer memory pool base from the RLT (first 0x1000-aligned section).</summary>
    static int PoolBase(byte[] b)
    {
        uint rlt = U32(b, 0x18);
        if (rlt + 4 > b.Length || b[rlt] != (byte)'_' || b[rlt + 1] != (byte)'R') // '_RLT'
            throw new InvalidDataException("no RLT");
        uint sectionCount = U32(b, (int)rlt + 8);
        int p = (int)rlt + 0x10;
        // section[1].dataOffset is the first aligned buffer section
        // entry: u64 base, u32 dataOffset, u32 size, u32 entryCount, (0x18 bytes)
        if (sectionCount < 2) throw new InvalidDataException("no buffer section");
        uint dataOff = U32(b, p + 0x18 + 8); // section[1] dataOffset
        return (int)dataOff;
    }

    public static List<Mesh> Load(byte[] b) => LoadFull(b).Meshes;

    public static ModelData LoadFull(byte[] b)
    {
        if (b.Length < 4 || b[0] != 'F' || b[1] != 'R' || b[2] != 'E' || b[3] != 'S')
            throw new InvalidDataException("not FRES");
        int pool = PoolBase(b);

        long fmdl = (long)U64(b, 0x28);
        if (fmdl <= 0 || b[fmdl] != 'F') throw new InvalidDataException("no FMDL");

        var skel = ParseSkeleton(b, (int)fmdl);       // bind pose + hierarchy (null if none)
        var boneWorld = skel?.BindWorld;              // bind-pose world matrix per bone

        long fvtxArr = (long)U64(b, (int)fmdl + 0x20);
        long fshpArr = (long)U64(b, (int)fmdl + 0x28);
        int nfvtx = U16(b, (int)fmdl + 0x68);
        int nfshp = U16(b, (int)fmdl + 0x6A);

        // --- materials: material name -> albedo texture name (FMAT +0x30 = texture-ref array) ---
        var matAlbedo = new Dictionary<string, string>();
        var matWrap = new Dictionary<string, (int u, int v)>(); // sampler wrap (0=repeat,1=mirror,2=clamp)
        long fmatArr = (long)U64(b, (int)fmdl + 0x38);
        int nfmat = U16(b, (int)fmdl + 0x6C);
        if (fmatArr > 0 && nfmat > 0)
        {
            int fmatStride = 0x120;
            int nxt = IndexOf(b, "FMAT", (int)fmatArr + 4);
            if (nfmat > 1 && nxt > fmatArr) fmatStride = nxt - (int)fmatArr;
            for (int mi = 0; mi < nfmat; mi++)
            {
                long fm = fmatArr + (long)mi * fmatStride;
                if (fm < 0 || fm + 0x38 > b.Length) continue;
                string mname = Name(b, (long)U64(b, (int)fm + 0x08));
                long texArr = (long)U64(b, (int)fm + 0x30);
                if (texArr <= 0 || texArr + 8 > b.Length) continue;
                // pick the albedo: prefer a texture named "*_alb", else the first ref. (Coins etc.
                // list their emission/normal map first, so blindly taking [0] grabs the wrong one.)
                string alb = "", first = "";
                for (int t = 0; t < 8; t++)
                {
                    long tp = texArr + (long)t * 8;
                    if (tp + 8 > b.Length) break;
                    string tn = Name(b, (long)U64(b, (int)tp));
                    if (tn.Length == 0) break;
                    if (t == 0) first = tn;
                    if (tn.EndsWith("_alb", StringComparison.Ordinal)) { alb = tn; break; }
                }
                if (alb.Length == 0) alb = first;
                if (mname.Length > 0 && alb.Length > 0) matAlbedo[mname] = alb;
                // sampler array (FMAT+0x40): sampler[0] = albedo; bytes 0/1 = wrap U/V
                long sampArr = (long)U64(b, (int)fm + 0x40);
                if (mname.Length > 0 && sampArr > 0 && sampArr + 2 <= b.Length)
                    matWrap[mname] = (b[(int)sampArr], b[(int)sampArr + 1]);
            }
        }

        // --- parse each FSHP; resolve its FVTX by the FSHP's direct pointer (stride-independent) ---
        var fvtxCache = new Dictionary<long, (float[] pos, float[] nrm, float[] uv, float[] color, int count)>();
        var meshes = new List<Mesh>();
        for (int s = 0; s < nfshp; s++)
        {
            long fs = fshpArr + s * 0x60; // FSHP struct stride (v9)
            if (fs < 0 || fs + 0x20 > b.Length) continue;
            string name = Name(b, (long)U64(b, (int)fs + 0x08));
            if (IsHiddenVariant(name)) continue; // skip non-default face/expression swap shapes
            long fvtxPtr = (long)U64(b, (int)fs + 0x10);

            long meshArr = (long)U64(b, (int)fs + 0x18);
            if (meshArr <= 0 || meshArr + 0x30 > b.Length) continue;
            // mesh(LOD)[0]: memOffset@0x20, primType@0x24, idxFormat@0x28, idxCount@0x2C
            uint memOffset = U32(b, (int)meshArr + 0x20);
            uint idxFormat = U32(b, (int)meshArr + 0x28);
            long idxCountL = U32(b, (int)meshArr + 0x2C);
            if (idxCountL < 0 || idxCountL > 20_000_000) continue;
            int idxCount = (int)idxCountL;
            int idxBase = pool + (int)memOffset;
            bool u32idx = idxFormat == 2; // 1 = uint16, 2 = uint32
            int istep = u32idx ? 4 : 2;
            if (idxBase < 0 || (long)idxBase + (long)idxCount * istep > b.Length) continue;

            if (!fvtxCache.TryGetValue(fvtxPtr, out var vb))
            { vb = ParseFvtx(b, pool, fvtxPtr); fvtxCache[fvtxPtr] = vb; }
            if (vb.count == 0) continue; // vertex buffer failed sanity check
            int nv = vb.count;
            var vbcolor = vb.color;
            float[] positions = vb.pos;
            bool skinned = false;
            int[] skinBonesPerVert = Array.Empty<int>();
            float[] skinWeightsPerVert = Array.Empty<float>();
            if (boneWorld != null && (int)fs + 0x5b <= b.Length)
            {
                int vtxSkin = b[(int)fs + 0x5a];
                long skinListPtr = (long)U64(b, (int)fs + 0x20);
                int skinCnt = U16(b, (int)fs + 0x58);
                int[] skinBones = null;
                if (skinListPtr > 0 && skinCnt > 0 && skinListPtr + (long)skinCnt * 2 <= b.Length)
                {
                    skinBones = new int[skinCnt];
                    for (int j = 0; j < skinCnt; j++) skinBones[j] = U16(b, (int)skinListPtr + j * 2);
                }
                if (vtxSkin <= 1 && skinBones != null)
                {
                    var (rp, rb) = SkinRigid(b, pool, fvtxPtr, vb.pos, boneWorld, skinBones);
                    positions = rp;
                    skinned = true;
                    // rigid parts (eyes/face bound to one bone) must animate WITH that bone, else they
                    // detach when the body moves. Positions are in bind-world space, so weight 1 to the
                    // bone + the standard invBind*animWorld palette animates them correctly.
                    skinBonesPerVert = new int[nv * 4];
                    skinWeightsPerVert = new float[nv * 4];
                    for (int i = 0; i < nv; i++) { skinBonesPerVert[i * 4] = rb[i]; skinWeightsPerVert[i * 4] = 1f; }
                }
                else if (vtxSkin >= 2 && skinBones != null)
                {
                    // smooth skinning: keep bind-pose positions, capture per-vertex bones + weights
                    (skinBonesPerVert, skinWeightsPerVert) = ParseSkin(b, pool, fvtxPtr, skinBones, vtxSkin, nv);
                }
            }
            // Use authored smooth normals for un-skinned shapes; rigid-skinned positions moved, so
            // let the viewport recompute those from the final positions instead.
            float[] normals = skinned ? Array.Empty<float>() : vb.nrm;
            // keep only triangles whose 3 indices are in range; drops "spike to origin" artifacts
            var tri = new List<int>(idxCount);
            for (int i = 0; i + 2 < idxCount; i += 3)
            {
                int a = u32idx ? (int)U32(b, idxBase + i*4)     : U16(b, idxBase + i*2);
                int bb = u32idx ? (int)U32(b, idxBase + (i+1)*4) : U16(b, idxBase + (i+1)*2);
                int c = u32idx ? (int)U32(b, idxBase + (i+2)*4) : U16(b, idxBase + (i+2)*2);
                if (a < nv && bb < nv && c < nv) { tri.Add(a); tri.Add(bb); tri.Add(c); }
            }
            if (tri.Count == 0) continue;
            // shape name "Model__MaterialName" -> material name after the last "__"
            string matName = name;
            int us = name.LastIndexOf("__", StringComparison.Ordinal);
            if (us >= 0) matName = name.Substring(us + 2);
            matAlbedo.TryGetValue(matName, out string albTex);
            matWrap.TryGetValue(matName, out var wrap);
            meshes.Add(new Mesh { Name = name, Positions = positions, Normals = normals, Uvs = vb.uv, Colors = vb.color,
                                  Indices = tri.ToArray(), AlbedoTex = albTex, WrapU = wrap.u, WrapV = wrap.v,
                                  SkinBones = skinBonesPerVert, SkinWeights = skinWeightsPerVert });
        }
        return new ModelData { Meshes = meshes, Skel = skel };
    }

    /// <summary>Read per-vertex bone indices (_i0) + weights (_w0) for a smooth-skinned shape,
    /// mapping local skin indices through skinBones to skeleton bone indices. Returns nv*4 arrays.</summary>
    static (int[] bones, float[] weights) ParseSkin(byte[] b, int pool, long fv, int[] skinBones, int vtxSkin, int nv)
    {
        var bones = new int[nv * 4];
        var weights = new float[nv * 4];
        if (fv <= 0 || fv + 0x54 > b.Length) return (bones, weights);
        long attrArr = (long)U64(b, (int)fv + 0x08);
        long strideArr = (long)U64(b, (int)fv + 0x38);
        uint bufOff = U32(b, (int)fv + 0x48);
        if (strideArr <= 0 || strideArr + 4 > b.Length) return (bones, weights);
        int stride = (int)U32(b, (int)strideArr);
        int baseOff = pool + (int)bufOff;
        int i0off = -1, w0off = -1; uint w0fmt = 0;
        for (int a = 0; a < 16; a++)
        {
            long ao = attrArr + a * 0x10;
            if (ao + 0x10 > b.Length) break;
            string an = Name(b, (long)U64(b, (int)ao));
            if (an.Length == 0) break;
            if (an == "_i0") i0off = U16(b, (int)ao + 0xC);
            else if (an == "_w0") { w0off = U16(b, (int)ao + 0xC); w0fmt = U32(b, (int)ao + 8); }
        }
        // number of weights per vertex comes from the _w0 attribute FORMAT, not vtxSkin:
        // hi 0x0B = 8_8_8_8 (4), 0x0A = 8_8_8 (3), 0x09 = 8_8 (2), else 1. Reading fewer than
        // stored drops a bone's influence and melts the mesh (e.g. Plessie's 4-weight body).
        int w0hi = (int)((w0fmt >> 8) & 0xFF);
        int nw = w0hi >= 0x0B ? 4 : w0hi == 0x0A ? 3 : w0hi == 0x09 ? 2 : Math.Clamp(vtxSkin, 1, 4);
        for (int i = 0; i < nv; i++)
        {
            int o = baseOff + i * stride;
            float wsum = 0f;
            for (int k = 0; k < nw; k++)
            {
                int li = (i0off >= 0 && o + i0off + k < b.Length) ? b[o + i0off + k] : 0; // 8-bit local index
                bones[i * 4 + k] = (li < skinBones.Length) ? skinBones[li] : skinBones[0];
                float w = (w0off >= 0 && o + w0off + k < b.Length) ? b[o + w0off + k] / 255f : 0f;
                weights[i * 4 + k] = w; wsum += w;
            }
            if (wsum < 1e-4f) { weights[i * 4] = 1f; }          // no weights stored -> full bind to first bone
            else for (int k = 0; k < 4; k++) weights[i * 4 + k] /= wsum; // normalize
        }
        return (bones, weights);
    }

    /// <summary>Characters carry alternate face/expression shapes (EyeClose, EyeHalfClose, MouthOpen,
    /// blink frames…) the game shows one at a time. We render statically, so drawing all of them at
    /// once triples the brows/mouth. Hide the non-default blink/closed states; keep the awake face.</summary>
    static bool IsHiddenVariant(string shapeName)
    {
        int u = shapeName.IndexOf("__", StringComparison.Ordinal);
        string grp = (u >= 0 ? shapeName.Substring(0, u) : shapeName).ToLowerInvariant();
        return grp.Contains("close") || grp.Contains("blink") || grp.Contains("wink");
    }

    static int IndexOf(byte[] b, string sig, int start)
    {
        for (int i = Math.Max(0, start); i + sig.Length <= b.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < sig.Length; j++) if (b[i + j] != sig[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }

    static float[] TransformAll(float[] pos, Matrix4x4 m)
    {
        var outp = (float[])pos.Clone();
        for (int i = 0; i + 2 < outp.Length; i += 3)
        {
            var v = Vector3.Transform(new Vector3(pos[i], pos[i + 1], pos[i + 2]), m);
            outp[i] = v.X; outp[i + 1] = v.Y; outp[i + 2] = v.Z;
        }
        return outp;
    }

    /// <summary>Parse one FVTX struct at address fv (points to 'FVTX'): positions, normals, uvs, vertex colors.</summary>
    static (float[] pos, float[] nrm, float[] uv, float[] color, int count) ParseFvtx(byte[] b, int pool, long fv)
    {
        var empty = (Array.Empty<float>(), Array.Empty<float>(), Array.Empty<float>(), Array.Empty<float>(), 0);
        if (fv <= 0 || fv + 0x54 > b.Length) return empty;
        if (b[fv] != 'F' || b[fv+1] != 'V' || b[fv+2] != 'T' || b[fv+3] != 'X') return empty;
        long attrArr = (long)U64(b, (int)fv + 0x08);
        long strideArr = (long)U64(b, (int)fv + 0x38);
        uint bufferOffset = U32(b, (int)fv + 0x48);
        long vcountL = U32(b, (int)fv + 0x50);
        if (attrArr <= 0 || attrArr >= b.Length || strideArr <= 0 || strideArr + 4 > b.Length
            || vcountL < 0 || vcountL > 2_000_000) return empty;
        int vcount = (int)vcountL;
        int stride = (int)U32(b, (int)strideArr);
        if (stride <= 0 || stride > 4096) return empty;
        int dataBase = pool + (int)bufferOffset;
        if (dataBase < 0 || (long)dataBase + (long)vcount * stride > b.Length) return empty;

        int posOff = -1, nrmOff = -1, uvOff = -1, colOff = -1; uint nrmFmt = 0, uvFmt = 0, colFmt = 0;
        for (int a = 0; a < 16; a++)
        {
            long ao = attrArr + a * 0x10;
            if (ao + 0x10 > b.Length) break;
            string an = Name(b, (long)U64(b, (int)ao));
            if (an.Length == 0) break;
            int off = U16(b, (int)ao + 0xC);
            if (an == "_p0") posOff = off;
            else if (an == "_n0") { nrmOff = off; nrmFmt = U32(b, (int)ao + 8); }
            else if (an == "_u0") { uvOff = off; uvFmt = U32(b, (int)ao + 8); }
            else if (an == "_c0") { colOff = off; colFmt = U32(b, (int)ao + 8); }
        }
        if (posOff < 0) return empty;
        var pos = new float[vcount * 3];
        var nrm = nrmOff >= 0 ? new float[vcount * 3] : Array.Empty<float>();
        var uv = new float[vcount * 2];
        var col = colOff >= 0 ? new float[vcount * 3] : Array.Empty<float>();
        for (int i = 0; i < vcount; i++)
        {
            int o = dataBase + i * stride;
            if (o + posOff + 12 <= b.Length)
            {
                pos[i*3+0] = F32(b, o + posOff);
                pos[i*3+1] = F32(b, o + posOff + 4);
                pos[i*3+2] = F32(b, o + posOff + 8);
            }
            if (nrmOff >= 0) ReadNormal(b, o + nrmOff, nrmFmt, nrm, i);
            if (uvOff >= 0)
            {
                uv[i*2+0] = ReadComp(b, o + uvOff, uvFmt, 0);
                uv[i*2+1] = ReadComp(b, o + uvOff, uvFmt, 1);
            }
            if (colOff >= 0)
            {
                col[i*3+0] = ReadComp(b, o + colOff, colFmt, 0);
                col[i*3+1] = ReadComp(b, o + colOff, colFmt, 1);
                col[i*3+2] = ReadComp(b, o + colOff, colFmt, 2);
            }
        }
        return (pos, nrm, uv, col, vcount);
    }

    /// <summary>Decode a normal attribute into nrm[i*3..]. Handles 10_10_10_2 snorm (hi=0x0E, the
    /// common case), 8-bit snorm (0x0B), and falls back to component reads for 16/32-bit formats.</summary>
    static void ReadNormal(byte[] b, int o, uint fmt, float[] nrm, int i)
    {
        int hi = (int)((fmt >> 8) & 0xFF);
        float x, y, z;
        if (hi == 0x0E) // 10_10_10_2
        {
            if (o + 4 > b.Length) return;
            uint p = U32(b, o);
            int xi = (int)(p & 0x3FF), yi = (int)((p >> 10) & 0x3FF), zi = (int)((p >> 20) & 0x3FF);
            if (xi >= 512) xi -= 1024; if (yi >= 512) yi -= 1024; if (zi >= 512) zi -= 1024;
            x = xi / 511f; y = yi / 511f; z = zi / 511f;
        }
        else if (hi == 0x0B) // 8_8_8_8 snorm
        {
            if (o + 3 > b.Length) return;
            x = (sbyte)b[o] / 127f; y = (sbyte)b[o + 1] / 127f; z = (sbyte)b[o + 2] / 127f;
        }
        else // 16/32-bit component formats
        {
            x = ReadComp(b, o, fmt, 0); y = ReadComp(b, o, fmt, 1); z = ReadComp(b, o, fmt, 2);
        }
        float len = MathF.Sqrt(x * x + y * y + z * z);
        if (len > 1e-6f) { x /= len; y /= len; z /= len; }
        nrm[i * 3] = x; nrm[i * 3 + 1] = y; nrm[i * 3 + 2] = z;
    }

    /// <summary>Read component `c` of a vertex attribute, decoding by BFRES format code.
    /// High byte = layout (0x17=32_32 float, 0x18=32_32_32, 0x12=16_16, 0x15=16_16_16_16, 0x0B=8_8_8_8);
    /// low byte = type (05=float/half, 01=unorm, 02=snorm).</summary>
    static float ReadComp(byte[] b, int baseOff, uint fmt, int c)
    {
        int hi = (int)((fmt >> 8) & 0xFF), low = (int)(fmt & 0xFF);
        // component width by layout class: 0x16+ = 32-bit, 0x0F..0x15 = 16-bit, below = 8-bit
        // (0x09=8_8, 0x0B=8_8_8_8 are BOTH one byte per component; 0x12=16_16 is two).
        int compBytes = hi >= 0x16 ? 4 : hi >= 0x0F ? 2 : 1;
        int o = baseOff + c * compBytes;
        if (o + compBytes > b.Length) return 0f;
        if (compBytes == 4) return F32(b, o);                       // 32-bit float
        if (compBytes == 1) return low == 2 ? (sbyte)b[o] / 127f : b[o] / 255f; // 8-bit snorm / unorm
        if (low == 1) return U16(b, o) / 65535f;                    // 16-bit unorm
        if (low == 2) return (short)U16(b, o) / 32767f;             // 16-bit snorm
        return (float)BitConverter.UInt16BitsToHalf(U16(b, o));     // 16-bit half
    }

    // _u0 is commonly 16-bit; read as normalized half. Fallback keeps geometry usable.
    static float HalfOrFloat(byte[] b, int o) => (float)BitConverter.UInt16BitsToHalf(U16(b, o));

    /// <summary>Parse FSKL (FMDL+0x18) into per-bone bind-pose world matrices. Bone struct (0x60):
    /// parent s16@0x2A, Scale(3f)@0x38, Rotation(euler xyz rad, 4f)@0x44, Translate(3f)@0x54.</summary>
    static Skeleton ParseSkeleton(byte[] b, int fmdl)
    {
        try
        {
            long fskl = (long)U64(b, fmdl + 0x18);
            if (fskl <= 0 || fskl + 0x40 > b.Length || b[fskl] != 'F' || b[fskl + 1] != 'S') return null;
            long barr = (long)U64(b, (int)fskl + 0x10);
            int nb = U16(b, (int)fskl + 0x38);
            if (nb <= 0 || nb > 2048 || barr <= 0 || barr + (long)nb * 0x60 > b.Length) return null;

            var sk = new Skeleton
            {
                Names = new string[nb], Parent = new int[nb],
                BindLocal = new Matrix4x4[nb], BindWorld = new Matrix4x4[nb], InvBind = new Matrix4x4[nb],
            };
            for (int i = 0; i < nb; i++)
            {
                int o = (int)barr + i * 0x60;
                sk.Names[i] = Name(b, (long)U64(b, o));
                sk.Parent[i] = (short)U16(b, o + 0x2A);
                if (sk.Names[i].Length > 0) sk.Index[sk.Names[i]] = i;
                float sx = F32(b, o + 0x38), sy = F32(b, o + 0x3C), sz = F32(b, o + 0x40);
                float rx = F32(b, o + 0x44), ry = F32(b, o + 0x48), rz = F32(b, o + 0x4C);
                float tx = F32(b, o + 0x54), ty = F32(b, o + 0x58), tz = F32(b, o + 0x5C);
                sk.BindLocal[i] = Matrix4x4.CreateScale(sx, sy, sz)
                         * Matrix4x4.CreateRotationX(rx)
                         * Matrix4x4.CreateRotationY(ry)
                         * Matrix4x4.CreateRotationZ(rz)
                         * Matrix4x4.CreateTranslation(tx, ty, tz);
            }
            var done = new bool[nb];
            Matrix4x4 W(int i)
            {
                if (done[i]) return sk.BindWorld[i];
                done[i] = true;
                int p = sk.Parent[i];
                sk.BindWorld[i] = (p < 0 || p >= nb || p == i) ? sk.BindLocal[i] : sk.BindLocal[i] * W(p);
                return sk.BindWorld[i];
            }
            for (int i = 0; i < nb; i++) { W(i); Matrix4x4.Invert(sk.BindWorld[i], out sk.InvBind[i]); }
            return sk;
        }
        catch { return null; }
    }

    /// <summary>Transform rigid (&lt;=1 weight) vertex positions by their bone's bind-pose matrix.
    /// Bone per vertex = skinBones[_i0]; falls back to skinBones[0] when there's no _i0.</summary>
    static (float[] pos, int[] bones) SkinRigid(byte[] b, int pool, long fv, float[] pos, Matrix4x4[] world, int[] skinBones)
    {
        var outp = (float[])pos.Clone();
        var perVertBone = new int[pos.Length / 3];
        if (skinBones.Length > 0) Array.Fill(perVertBone, skinBones[0]);
        if (fv <= 0 || fv + 0x54 > b.Length || skinBones.Length == 0) return (outp, perVertBone);
        long attrArr = (long)U64(b, (int)fv + 0x08);
        long strideArr = (long)U64(b, (int)fv + 0x38);
        uint bufOff = U32(b, (int)fv + 0x48);
        if (strideArr <= 0 || strideArr + 4 > b.Length) return (outp, perVertBone);
        int stride = (int)U32(b, (int)strideArr);
        int baseOff = pool + (int)bufOff;
        int i0off = -1;
        for (int a = 0; a < 16; a++)
        {
            long ao = attrArr + a * 0x10;
            if (ao + 0x10 > b.Length) break;
            string an = Name(b, (long)U64(b, (int)ao));
            if (an.Length == 0) break;
            if (an == "_i0") { i0off = U16(b, (int)ao + 0xC); break; }
        }
        int nv = pos.Length / 3;
        int def = skinBones[0];
        for (int i = 0; i < nv; i++)
        {
            int bone = def;
            if (i0off >= 0)
            {
                int p = baseOff + i * stride + i0off;
                if (p >= 0 && p < b.Length) { int idx = b[p]; if (idx < skinBones.Length) bone = skinBones[idx]; }
            }
            if (bone < 0 || bone >= world.Length) continue;
            perVertBone[i] = bone;
            var v = Vector3.Transform(new Vector3(pos[i * 3], pos[i * 3 + 1], pos[i * 3 + 2]), world[bone]);
            outp[i * 3] = v.X; outp[i * 3 + 1] = v.Y; outp[i * 3 + 2] = v.Z;
        }
        return (outp, perVertBone);
    }

    /// <summary>Load a model by ObjectData name from the RomFS (decompress+unpack+parse).</summary>
    public static List<Mesh> LoadObject(string objectDataDir, string modelName)
    {
        string path = Path.Combine(objectDataDir, modelName + ".szs");
        if (!File.Exists(path)) return new();
        var raw = File.ReadAllBytes(path);
        var dec = (raw[0] == 'Y' && raw[1] == 'a') ? Formats.Yaz0Decompress(raw) : raw;
        var files = Formats.SarcRead(dec);
        var bfresName = files.Keys.FirstOrDefault(n => n.EndsWith(".bfres"));
        if (bfresName == null) return new();
        return Load(files[bfresName]);
    }
}
