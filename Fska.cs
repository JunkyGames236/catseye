using System.Buffers.Binary;
using System.Numerics;

namespace Sm3dwEditor;

/// <summary>Switch BFRES skeletal animation (FSKA). Decodes per-bone animation curves
/// (quantized frames/keys, cubic-hermite / linear / step) and evaluates them to a per-bone
/// local SRT at any frame. Verified against Kuribo/Rabbit/Bird idle + walk clips.</summary>
public static class Fska
{
    static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o, 2));
    static short S16(byte[] b, int o) => BinaryPrimitives.ReadInt16LittleEndian(b.AsSpan(o, 2));
    static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4));
    static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o, 8));
    static float F32(byte[] b, int o) => BitConverter.ToSingle(b, o);
    static string Name(byte[] b, long o)
    {
        if (o <= 0 || o + 2 > b.Length) return "";
        int len = U16(b, (int)o);
        if ((int)o + 2 + len > b.Length) return "";
        return System.Text.Encoding.ASCII.GetString(b, (int)o + 2, len);
    }

    // one animated curve for a single scalar component of a bone's transform
    internal sealed class Curve
    {
        public int Target;             // component: byte-offset code (4/8/12=scale xyz, 16/20/24=trans, 32/36/40=rot)
        public int FrameType, KeyType, CurveType, NumKeys;
        public int FrameBase, KeyBase; // byte offsets into the bfres
        public float Scale, Offset;
        public float[] Frames;
    }

    public sealed class BoneAnim
    {
        public string Bone;
        public float[] Base;           // 10 floats: scale(0-2), rotEuler(3-5), (6), translate(7-9)
        internal List<Curve> Curves = new();
    }

    public sealed class Clip
    {
        public string Name;
        public int FrameCount;
        public List<BoneAnim> Bones = new();
    }

    /// <summary>Parse every FSKA clip in a bfres (by scanning for the magic — the header array
    /// pointer varies, but each clip is a self-describing 'FSKA' block).</summary>
    public static List<Clip> Load(byte[] b)
    {
        var clips = new List<Clip>();
        int p = 0;
        while (true)
        {
            int m = IndexOf(b, "FSKA", p);
            if (m < 0) break;
            p = m + 4;
            try { var c = ParseClip(b, m); if (c != null) clips.Add(c); } catch { }
        }
        return clips;
    }

    static Clip ParseClip(byte[] b, int o)
    {
        var clip = new Clip
        {
            Name = Name(b, (long)U64(b, o + 0x08)),
            FrameCount = (int)U32(b, o + 0x40),
        };
        int nBone = U16(b, o + 0x4C);
        long boneArr = (long)U64(b, o + 0x28);
        if (clip.Name.Length == 0 || nBone <= 0 || nBone > 512 || boneArr <= 0) return null;

        for (int bi = 0; bi < nBone; bi++)
        {
            int bo = (int)boneArr + bi * 0x38;
            if (bo + 0x38 > b.Length) break;
            var ba = new BoneAnim { Bone = Name(b, (long)U64(b, bo)) };
            long baseOff = (long)U64(b, bo + 0x10);
            ba.Base = new float[10];
            if (baseOff > 0 && baseOff + 40 <= b.Length)
                for (int k = 0; k < 10; k++) ba.Base[k] = F32(b, (int)baseOff + k * 4);

            long curveArr = (long)U64(b, bo + 0x08);
            if (curveArr > 0)
            {
                for (int ci = 0; ci < 16; ci++)
                {
                    int co = (int)curveArr + ci * 0x30;
                    if (co + 0x30 > b.Length) break;
                    long fb = (long)U64(b, co);
                    if (fb <= 0 || fb > b.Length) break;         // end of this bone's curves
                    var cv = new Curve
                    {
                        FrameBase = (int)fb,
                        KeyBase = (int)(long)U64(b, co + 0x08),
                        NumKeys = U16(b, co + 0x12),
                        Target = (int)U32(b, co + 0x14),
                        Scale = F32(b, co + 0x20),
                        Offset = F32(b, co + 0x24),
                    };
                    int flags = U16(b, co + 0x10);
                    cv.FrameType = flags & 3; cv.KeyType = (flags >> 2) & 3; cv.CurveType = (flags >> 4) & 7;
                    if (cv.NumKeys <= 0 || cv.NumKeys > 4096) break;
                    cv.Frames = new float[cv.NumKeys];
                    for (int i = 0; i < cv.NumKeys; i++) cv.Frames[i] = ReadFrame(b, cv.FrameBase, i, cv.FrameType);
                    ba.Curves.Add(cv);
                }
            }
            clip.Bones.Add(ba);
        }
        return clip;
    }

    static float ReadFrame(byte[] b, int fb, int i, int ftype) => ftype switch
    {
        0 => F32(b, fb + i * 4),          // float
        2 => b[fb + i],                   // byte
        _ => S16(b, fb + i * 2),          // int16
    };

    static int KeyElemSize(int ktype) => ktype == 0 ? 4 : ktype == 1 ? 2 : 1;
    static int KeysPerFrame(int ctype) => ctype == 0 ? 4 : ctype == 1 ? 2 : 1; // cubic / linear / step

    // comp 0 = value (gets scale+offset when quantized); higher comps = polynomial coefficients (scale only)
    static float KeyVal(byte[] b, Curve cv, int keyIdx, int comp)
    {
        int esz = KeyElemSize(cv.KeyType);
        int o = cv.KeyBase + (keyIdx * KeysPerFrame(cv.CurveType) + comp) * esz;
        if (o < 0 || o + esz > b.Length) return 0f;
        if (cv.KeyType == 0) return F32(b, o);          // float: stored directly
        float raw = cv.KeyType == 1 ? S16(b, o) : (sbyte)b[o];
        return comp == 0 ? raw * cv.Scale + cv.Offset : raw * cv.Scale;
    }

    static float EvalCurve(byte[] b, Curve cv, float t)
    {
        int n = cv.NumKeys;
        if (n == 1) return KeyVal(b, cv, 0, 0);
        if (t <= cv.Frames[0]) return KeyVal(b, cv, 0, 0);
        if (t >= cv.Frames[n - 1]) return KeyVal(b, cv, n - 1, 0);
        int idx = 0;
        while (idx < n - 1 && cv.Frames[idx + 1] <= t) idx++;

        float f0 = cv.Frames[idx], f1 = cv.Frames[idx + 1];
        float tn = (t - f0) / (f1 > f0 ? f1 - f0 : 1f);   // normalized 0..1 within segment
        if (cv.CurveType == 0) // cubic: 4 polynomial coefficients, evaluated on normalized t
        {
            float c0 = KeyVal(b, cv, idx, 0), c1 = KeyVal(b, cv, idx, 1),
                  c2 = KeyVal(b, cv, idx, 2), c3 = KeyVal(b, cv, idx, 3);
            return ((c3 * tn + c2) * tn + c1) * tn + c0;
        }
        if (cv.CurveType == 1) // linear
        {
            float v0 = KeyVal(b, cv, idx, 0), v1 = KeyVal(b, cv, idx + 1, 0);
            return v0 + (v1 - v0) * tn;
        }
        return KeyVal(b, cv, idx, 0); // step
    }

    // target byte-offset -> index into the 10-float base array
    static int TargetToBase(int target) => target switch
    {
        4 => 0, 8 => 1, 12 => 2,          // scale x y z
        32 => 3, 36 => 4, 40 => 5, 44 => 6, // rotate x y z (w)
        16 => 7, 20 => 8, 24 => 9,        // translate x y z
        _ => -1,
    };

    /// <summary>Evaluate a clip at frame t into a local SRT matrix per bone-name.</summary>
    public static Dictionary<string, Matrix4x4> Evaluate(byte[] b, Clip clip, float t)
    {
        var outp = new Dictionary<string, Matrix4x4>(clip.Bones.Count);
        foreach (var ba in clip.Bones)
        {
            var v = (float[])ba.Base.Clone();
            foreach (var cv in ba.Curves)
            {
                int bidx = TargetToBase(cv.Target);
                if (bidx >= 0) v[bidx] = EvalCurve(b, cv, t);
            }
            var m = Matrix4x4.CreateScale(v[0], v[1], v[2])
                  * Matrix4x4.CreateRotationX(v[3]) * Matrix4x4.CreateRotationY(v[4]) * Matrix4x4.CreateRotationZ(v[5])
                  * Matrix4x4.CreateTranslation(v[7], v[8], v[9]);
            outp[ba.Bone] = m;
        }
        return outp;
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
}
