using System.Buffers.Binary;

namespace Sm3dwEditor;

/// <summary>BNTX texture decode (Switch). Port of verified Python: parse BNTX, deswizzle
/// (Tegra block-linear), decode BC1/BC3 -> RGBA. Picks a model's albedo texture.</summary>
public static class Bntx
{
    static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o, 2));
    static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o, 4));
    static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o, 8));

    public sealed class Tex { public byte[] Rgba; public int W, H; public bool Gray; }

    /// <summary>Find the albedo (BC1 sRGB preferred) texture in a BFRES and decode it.</summary>
    public static Tex DecodeAlbedo(byte[] b)
    {
        int bn = Find(b, "BNTX", 0);
        if (bn < 0) return null;
        int nx = Find(b, "NX  ", bn);
        if (nx < 0 || nx > bn + 0x80) return null;
        int count = (int)U32(b, nx + 4);
        long infoArr = bn + (long)U64(b, nx + 8);
        int best = -1; int bestScore = -1;
        for (int t = 0; t < count; t++)
        {
            long brti = bn + (long)U64(b, (int)infoArr + t * 8);
            if (brti <= 0 || brti + 0x74 > b.Length) continue;
            uint fmt = U32(b, (int)brti + 0x1C);
            int hi = (int)(fmt >> 8);
            int score = fmt == 0x1A06 ? 3 : (hi == 0x1A || hi == 0x1C) ? 2 : 0; // BC1 srgb best, else BC1/BC3
            if (score > bestScore) { bestScore = score; best = t; }
        }
        if (best < 0 || bestScore == 0) return null;
        return DecodeAt(b, bn, (int)(bn + (long)U64(b, (int)infoArr + best * 8)));
    }

    static string NameAt(byte[] b, int o)
    {
        if (o <= 0 || o + 2 > b.Length) return null;
        int ln = U16(b, o);
        if (ln <= 0 || ln > 128 || o + 2 + ln > b.Length) return null;
        return System.Text.Encoding.ASCII.GetString(b, o + 2, ln);
    }

    /// <summary>Decode a specific texture by its name (via the BNTX _DIC dictionary).</summary>
    public static Tex DecodeByName(byte[] b, string name)
    {
        if (string.IsNullOrEmpty(name)) return null;
        int bn = Find(b, "BNTX", 0);
        if (bn < 0) return null;
        int nx = Find(b, "NX  ", bn);
        if (nx < 0 || nx > bn + 0x80) return null;
        int count = (int)U32(b, nx + 4);
        long infoArr = bn + (long)U64(b, nx + 8);
        long dic = bn + (long)U64(b, nx + 0x18);
        for (int i = 0; i < count; i++)
        {
            long key = (long)U64(b, (int)dic + 8 + (i + 1) * 0x10 + 8); // _DIC node[i+1].keyOffset (bn-relative)
            if (NameAt(b, bn + (int)key) == name)
                return DecodeAt(b, bn, (int)(bn + (long)U64(b, (int)infoArr + i * 8)));
        }
        return null;
    }

    static Tex DecodeAt(byte[] b, int bn, int brti)
    {
        uint fmt = U32(b, brti + 0x1C);
        int w = (int)U32(b, brti + 0x24), h = (int)U32(b, brti + 0x28);
        int bhLog2 = (int)U32(b, brti + 0x34);
        long ptrs = (long)U64(b, brti + 0x70);       // bn-relative offset of the mip-pointer array
        int mip0 = bn + (int)U64(b, bn + (int)ptrs);  // first mip's data offset (bn-relative)
        int hi = (int)(fmt >> 8);
        int bpe = (hi == 0x1A || hi == 0x1D) ? 8 : 16; // BC1/BC4 = 8, BC3/BC5 = 16
        int wb = (w + 3) / 4, hb = (h + 3) / 4;
        int need = wb * hb * bpe;
        if (mip0 < 0 || mip0 + need > b.Length) return null;

        int blockHeight = 1 << bhLog2;
        while (blockHeight > 1 && hb <= blockHeight * 4) blockHeight >>= 1; // per-mip clamp

        var raw = new byte[need];
        Array.Copy(b, mip0, raw, 0, need);
        var blocks = Deswizzle(wb, hb, bpe, blockHeight, raw);

        var rgba = new byte[w * h * 4];
        if (hi == 0x1A) Bc1(blocks, wb, hb, w, h, rgba);
        else if (hi == 0x1C) Bc3(blocks, wb, hb, w, h, rgba);
        else if (hi == 0x1D) Bc4(blocks, wb, hb, w, h, rgba); // single-channel -> grayscale
        else return null;
        return new Tex { Rgba = rgba, W = w, H = h, Gray = hi == 0x1D };
    }

    // ---- Tegra block-linear deswizzle (element = one BC block) ----
    static int Addr(int bx, int by, int widthBytes, int bpe, int bh)
    {
        int x = bx * bpe;
        int gobW = (widthBytes + 63) / 64;
        int gob = (by / (8 * bh)) * 512 * bh * gobW
                + (x / 64) * 512 * bh
                + (by % (8 * bh) / 8) * 512;
        return gob + ((x % 64) / 32) * 256 + ((by % 8) / 2) * 64 + ((x % 32) / 16) * 32 + (by % 2) * 16 + (x % 16);
    }

    static byte[] Deswizzle(int wb, int hb, int bpe, int bh, byte[] data)
    {
        int widthBytes = wb * bpe;
        var outp = new byte[wb * hb * bpe];
        for (int by = 0; by < hb; by++)
            for (int bx = 0; bx < wb; bx++)
            {
                int a = Addr(bx, by, widthBytes, bpe, bh);
                int lin = (by * wb + bx) * bpe;
                if (a + bpe <= data.Length) Array.Copy(data, a, outp, lin, bpe);
            }
        return outp;
    }

    // ---- block decoders ----
    static void Rgb565(ushort c, out int r, out int g, out int bl)
    {
        int r5 = (c >> 11) & 0x1F, g6 = (c >> 5) & 0x3F, b5 = c & 0x1F;
        r = r5 << 3 | r5 >> 2; g = g6 << 2 | g6 >> 4; bl = b5 << 3 | b5 >> 2;
    }

    static void Bc1Color(byte[] blk, int o, int[] pr, int[] pg, int[] pb, int[] pa)
    {
        ushort c0 = U16(blk, o), c1 = U16(blk, o + 2);
        Rgb565(c0, out int r0, out int g0, out int b0);
        Rgb565(c1, out int r1, out int g1, out int b1);
        pr[0]=r0; pg[0]=g0; pb[0]=b0; pa[0]=255;
        pr[1]=r1; pg[1]=g1; pb[1]=b1; pa[1]=255;
        if (c0 > c1)
        {
            pr[2]=(2*r0+r1)/3; pg[2]=(2*g0+g1)/3; pb[2]=(2*b0+b1)/3; pa[2]=255;
            pr[3]=(r0+2*r1)/3; pg[3]=(g0+2*g1)/3; pb[3]=(b0+2*b1)/3; pa[3]=255;
        }
        else
        {
            pr[2]=(r0+r1)/2; pg[2]=(g0+g1)/2; pb[2]=(b0+b1)/2; pa[2]=255;
            pr[3]=0; pg[3]=0; pb[3]=0; pa[3]=0;
        }
    }

    static void Bc1(byte[] blocks, int wb, int hb, int W, int H, byte[] img)
    {
        int[] pr=new int[4],pg=new int[4],pb=new int[4],pa=new int[4];
        for (int by = 0; by < hb; by++)
            for (int bx = 0; bx < wb; bx++)
            {
                int o = (by*wb+bx)*8;
                Bc1Color(blocks, o, pr, pg, pb, pa);
                uint bits = U32(blocks, o + 4);
                for (int py = 0; py < 4; py++)
                    for (int px = 0; px < 4; px++)
                    {
                        int idx = (int)((bits >> (2*(py*4+px))) & 3);
                        int X = bx*4+px, Y = by*4+py;
                        if (X>=W||Y>=H) continue;
                        int p = (Y*W+X)*4;
                        img[p]=(byte)pr[idx]; img[p+1]=(byte)pg[idx]; img[p+2]=(byte)pb[idx]; img[p+3]=(byte)pa[idx];
                    }
            }
    }

    static void Bc3(byte[] blocks, int wb, int hb, int W, int H, byte[] img)
    {
        int[] pr=new int[4],pg=new int[4],pb=new int[4],pa=new int[4];
        for (int by = 0; by < hb; by++)
            for (int bx = 0; bx < wb; bx++)
            {
                int o = (by*wb+bx)*16;
                // alpha block (8 bytes): a0,a1 then 16*3-bit indices
                int a0 = blocks[o], a1 = blocks[o+1];
                ulong abits = 0; for (int k = 0; k < 6; k++) abits |= (ulong)blocks[o+2+k] << (8*k);
                Bc1Color(blocks, o + 8, pr, pg, pb, pa);
                uint bits = U32(blocks, o + 12);
                for (int py = 0; py < 4; py++)
                    for (int px = 0; px < 4; px++)
                    {
                        int t = py*4+px;
                        int idx = (int)((bits >> (2*t)) & 3);
                        int ai = (int)((abits >> (3*t)) & 7);
                        int av = a0 > a1
                            ? (ai==0?a0:ai==1?a1:((8-ai)*a0+(ai-1)*a1)/7)
                            : (ai==0?a0:ai==1?a1:ai==6?0:ai==7?255:((6-ai)*a0+(ai-1)*a1)/5);
                        int X = bx*4+px, Y = by*4+py;
                        if (X>=W||Y>=H) continue;
                        int p = (Y*W+X)*4;
                        img[p]=(byte)pr[idx]; img[p+1]=(byte)pg[idx]; img[p+2]=(byte)pb[idx]; img[p+3]=(byte)av;
                    }
            }
    }

    // BC4: one channel (8 bytes/block: two endpoints + 16 x 3-bit indices). Output as grayscale.
    static void Bc4(byte[] blocks, int wb, int hb, int W, int H, byte[] img)
    {
        for (int by = 0; by < hb; by++)
            for (int bx = 0; bx < wb; bx++)
            {
                int o = (by*wb+bx)*8;
                int r0 = blocks[o], r1 = blocks[o+1];
                ulong bits = 0; for (int k = 0; k < 6; k++) bits |= (ulong)blocks[o+2+k] << (8*k);
                for (int t = 0; t < 16; t++)
                {
                    int ri = (int)((bits >> (3*t)) & 7);
                    int v = r0 > r1
                        ? (ri==0?r0:ri==1?r1:((7-ri)*r0+(ri-1)*r1)/7)
                        : (ri==0?r0:ri==1?r1:ri==6?0:ri==7?255:((5-ri)*r0+(ri-1)*r1)/5);
                    int X = bx*4 + t%4, Y = by*4 + t/4;
                    if (X>=W||Y>=H) continue;
                    int p = (Y*W+X)*4;
                    img[p]=(byte)v; img[p+1]=(byte)v; img[p+2]=(byte)v; img[p+3]=255;
                }
            }
    }

    static int Find(byte[] b, string sig, int start)
    {
        for (int i = Math.Max(0, start); i + sig.Length <= b.Length; i++)
        {
            bool ok = true;
            for (int j = 0; j < sig.Length; j++) if (b[i+j] != sig[j]) { ok = false; break; }
            if (ok) return i;
        }
        return -1;
    }
}
