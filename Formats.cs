using System.Buffers.Binary;
using System.Text;

namespace Sm3dwEditor;

/// <summary>Yaz0, SARC, BYML  (Switch / little-endian). Port of the proven Python pipeline.</summary>
public static class Formats
{
    // ---------------------------------------------------------------- Yaz0
    public static byte[] Yaz0Decompress(byte[] data)
    {
        if (data[0] != 'Y' || data[1] != 'a' || data[2] != 'z' || data[3] != '0')
            throw new InvalidDataException("not Yaz0");
        uint decSize = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4));
        var outp = new byte[decSize];
        int op = 0, src = 16;
        while (op < decSize)
        {
            byte group = data[src++];
            for (int bit = 0; bit < 8 && op < decSize; bit++)
            {
                if ((group & (0x80 >> bit)) != 0)
                {
                    outp[op++] = data[src++];
                }
                else
                {
                    byte b1 = data[src++], b2 = data[src++];
                    int dist = ((b1 & 0x0F) << 8 | b2) + 1;
                    int n = b1 >> 4;
                    if (n == 0) n = data[src++] + 0x12; else n += 2;
                    int start = op - dist;
                    for (int i = 0; i < n; i++) { outp[op] = outp[start + i]; op++; }
                }
            }
        }
        return outp;
    }

    /// <summary>Store mode (all literals) — instant, valid Yaz0. Game decompresses fine.</summary>
    public static byte[] Yaz0Compress(byte[] data, uint align = 0)
    {
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("Yaz0"));
        Span<byte> tmp = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(tmp, (uint)data.Length); ms.Write(tmp);
        BinaryPrimitives.WriteUInt32BigEndian(tmp, align); ms.Write(tmp);
        ms.Write(new byte[4]);
        int pos = 0;
        while (pos < data.Length)
        {
            int n = Math.Min(8, data.Length - pos);
            byte grp = n == 8 ? (byte)0xFF : (byte)((((1 << n) - 1) << (8 - n)) & 0xFF);
            ms.WriteByte(grp);
            ms.Write(data, pos, n);
            pos += n;
        }
        return ms.ToArray();
    }

    // ---------------------------------------------------------------- SARC
    public static Dictionary<string, byte[]> SarcRead(byte[] d)
    {
        if (Encoding.ASCII.GetString(d, 0, 4) != "SARC") throw new InvalidDataException("not SARC");
        uint dataOff = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(12, 4));
        int count = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(0x1A, 2));
        var nodes = new List<(uint nameOff, uint start, uint end)>();
        int p = 0x20;
        for (int i = 0; i < count; i++)
        {
            uint nameOff = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p + 4, 4));
            uint start = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p + 8, 4));
            uint end = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p + 12, 4));
            nodes.Add((nameOff, start, end)); p += 16;
        }
        int nameTbl = p + 8; // after SFNT header
        var files = new Dictionary<string, byte[]>();
        foreach (var (nameOff, start, end) in nodes)
        {
            int so = nameTbl + (int)(nameOff & 0x00FFFFFF) * 4;
            int z = Array.IndexOf(d, (byte)0, so);
            string name = Encoding.UTF8.GetString(d, so, z - so);
            files[name] = d[(int)(dataOff + start)..(int)(dataOff + end)];
        }
        return files;
    }

    static uint SarcHash(string name, uint key = 0x65)
    {
        uint h = 0;
        foreach (byte c in Encoding.UTF8.GetBytes(name)) h = h * key + c;
        return h;
    }

    public static byte[] SarcWrite(Dictionary<string, byte[]> files, int align = 0x2000)
    {
        var names = files.Keys.OrderBy(n => SarcHash(n)).ToList();
        var nameTbl = new List<byte>();
        var nameOffsets = new Dictionary<string, int>();
        foreach (var n in names)
        {
            nameOffsets[n] = nameTbl.Count;
            nameTbl.AddRange(Encoding.UTF8.GetBytes(n)); nameTbl.Add(0);
            while (nameTbl.Count % 4 != 0) nameTbl.Add(0);
        }
        int headerLen = 0x14, sfatLen = 0x0C + 0x10 * names.Count, sfntLen = 0x08 + nameTbl.Count;
        int dataStart = headerLen + sfatLen + sfntLen;
        dataStart = (dataStart + align - 1) & ~(align - 1);
        var fileBlob = new List<byte>();
        var starts = new Dictionary<string, int>();
        foreach (var n in names)
        {
            while ((dataStart + fileBlob.Count) % 4 != 0) fileBlob.Add(0);
            starts[n] = fileBlob.Count;
            fileBlob.AddRange(files[n]);
        }
        var o = new List<byte>();
        void U16(int v) { o.Add((byte)(v & 0xFF)); o.Add((byte)((v >> 8) & 0xFF)); }
        void U32(long v) { o.Add((byte)(v & 0xFF)); o.Add((byte)((v >> 8) & 0xFF)); o.Add((byte)((v >> 16) & 0xFF)); o.Add((byte)((v >> 24) & 0xFF)); }
        o.AddRange(Encoding.ASCII.GetBytes("SARC")); U16(0x14); o.Add(0xFF); o.Add(0xFE);
        U32(dataStart + fileBlob.Count); U32(dataStart); U32(0x0100);
        o.AddRange(Encoding.ASCII.GetBytes("SFAT")); U16(0x0C); U16(names.Count); U32(0x65);
        foreach (var n in names)
        {
            U32(SarcHash(n));
            U32(0x01000000 | (uint)(nameOffsets[n] / 4));
            U32(starts[n]);
            U32(starts[n] + files[n].Length);
        }
        o.AddRange(Encoding.ASCII.GetBytes("SFNT")); U16(0x08); U16(0);
        o.AddRange(nameTbl);
        while (o.Count < dataStart) o.Add(0);
        o.AddRange(fileBlob);
        return o.ToArray();
    }

    // ---------------------------------------------------------------- BYML
    // Value model: Dictionary<string,object>, List<object>, string, bool, int, float, null
    public static object BymlRead(byte[] d) => new BymlReader(d).Root;

    sealed class BymlReader
    {
        readonly byte[] d;
        readonly string[] keys, strs;
        public readonly object Root;
        public BymlReader(byte[] data)
        {
            d = data;
            if (d[0] != 'Y' || d[1] != 'B') throw new InvalidDataException("expected little-endian BYML 'YB'");
            uint keyOff = U32(4), strOff = U32(8), rootOff = U32(12);
            keys = keyOff != 0 ? ReadStrTable((int)keyOff) : Array.Empty<string>();
            strs = strOff != 0 ? ReadStrTable((int)strOff) : Array.Empty<string>();
            Root = rootOff != 0 ? ReadContainer((int)rootOff) : null;
        }
        uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o, 4));
        int I32(int o) => BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(o, 4));
        float F32(int o) => BitConverter.ToSingle(d, o);
        int Count(int o) => d[o + 1] | (d[o + 2] << 8) | (d[o + 3] << 16);

        string[] ReadStrTable(int off)
        {
            int count = Count(off);
            var addrs = new int[count + 1];
            for (int i = 0; i <= count; i++) addrs[i] = off + (int)U32(off + 4 + i * 4);
            var outp = new string[count];
            for (int i = 0; i < count; i++)
            {
                int a = addrs[i], b = addrs[i + 1];
                int z = Array.IndexOf(d, (byte)0, a, b - a);
                if (z < 0) z = b;
                outp[i] = Encoding.UTF8.GetString(d, a, z - a);
            }
            return outp;
        }
        // BYML shares sub-nodes by offset; memoize so a shared/back-referenced offset
        // resolves to the same object instead of recursing forever (stack overflow).
        readonly Dictionary<int, object> _nodes = new();

        object ReadContainer(int off)
        {
            if (_nodes.TryGetValue(off, out var cached)) return cached;
            byte t = d[off]; int count = Count(off);
            if (t == 0xC0)
            {
                int typesOff = off + 4;
                int valsOff = (typesOff + count + 3) & ~3;
                var list = new List<object>(count);
                _nodes[off] = list; // register before recursing so cycles terminate
                for (int i = 0; i < count; i++) list.Add(ReadValue(d[typesOff + i], valsOff + i * 4));
                return list;
            }
            if (t == 0xC1)
            {
                var dict = new Dictionary<string, object>(count);
                _nodes[off] = dict;
                for (int i = 0; i < count; i++)
                {
                    int eo = off + 4 + i * 8;
                    int nameIdx = d[eo] | (d[eo + 1] << 8) | (d[eo + 2] << 16);
                    dict[keys[nameIdx]] = ReadValue(d[eo + 3], eo + 4);
                }
                return dict;
            }
            throw new InvalidDataException($"bad container 0x{t:X2}");
        }
        object ReadValue(byte t, int off) => t switch
        {
            0xC0 or 0xC1 => ReadContainer((int)U32(off)),
            0xA0 => strs[U32(off)],
            0xD0 => U32(off) != 0,
            0xD1 => I32(off),
            0xD2 => F32(off),
            0xFF or 0x00 => null,
            _ => throw new InvalidDataException($"unsupported value 0x{t:X2}")
        };
    }

    static byte TypeOf(object v) => v switch
    {
        Dictionary<string, object> => 0xC1,
        List<object> => 0xC0,
        null => 0xFF,
        bool => 0xD0,
        int => 0xD1,
        float => 0xD2,
        string => 0xA0,
        _ => throw new InvalidOperationException($"unencodable {v.GetType()}")
    };

    public static byte[] BymlWrite(object root)
    {
        var keySet = new SortedSet<string>(StringComparer.Ordinal);
        var strSet = new SortedSet<string>(StringComparer.Ordinal);
        void Collect(object v)
        {
            if (v is Dictionary<string, object> dd) { foreach (var kv in dd) { keySet.Add(kv.Key); Collect(kv.Value); } }
            else if (v is List<object> ll) { foreach (var x in ll) Collect(x); }
            else if (v is string s) strSet.Add(s);
        }
        Collect(root);
        var keys = keySet.ToList(); var strs = strSet.ToList();
        var keyIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < keys.Count; i++) keyIndex[keys[i]] = i;
        var strIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < strs.Count; i++) strIndex[strs[i]] = i;

        var o = new List<byte>();
        void PutU32(long v) { o.Add((byte)(v & 0xFF)); o.Add((byte)((v >> 8) & 0xFF)); o.Add((byte)((v >> 16) & 0xFF)); o.Add((byte)((v >> 24) & 0xFF)); }
        void PatchU32(int at, long v) { o[at] = (byte)(v & 0xFF); o[at + 1] = (byte)((v >> 8) & 0xFF); o[at + 2] = (byte)((v >> 16) & 0xFF); o[at + 3] = (byte)((v >> 24) & 0xFF); }
        void Put3(int v) { o.Add((byte)(v & 0xFF)); o.Add((byte)((v >> 8) & 0xFF)); o.Add((byte)((v >> 16) & 0xFF)); }

        List<byte> BuildStrTable(List<string> items)
        {
            var b = new List<byte>();
            b.Add(0xC2); b.Add((byte)(items.Count & 0xFF)); b.Add((byte)((items.Count >> 8) & 0xFF)); b.Add((byte)((items.Count >> 16) & 0xFF));
            int baseOff = 4 + (items.Count + 1) * 4;
            var blob = new List<byte>(); var offs = new List<int>();
            foreach (var s in items) { offs.Add(baseOff + blob.Count); blob.AddRange(Encoding.UTF8.GetBytes(s)); blob.Add(0); }
            offs.Add(baseOff + blob.Count);
            foreach (var off in offs) { b.Add((byte)(off & 0xFF)); b.Add((byte)((off >> 8) & 0xFF)); b.Add((byte)((off >> 16) & 0xFF)); b.Add((byte)((off >> 24) & 0xFF)); }
            b.AddRange(blob);
            while (b.Count % 4 != 0) b.Add(0);
            return b;
        }

        o.Add((byte)'Y'); o.Add((byte)'B'); o.Add(2); o.Add(0);
        PutU32(0); PutU32(0); PutU32(0); // offsets patched later (at 4,8,12)

        int keyTblOff = keys.Count > 0 ? o.Count : 0;
        if (keys.Count > 0) o.AddRange(BuildStrTable(keys));
        int strTblOff = strs.Count > 0 ? o.Count : 0;
        if (strs.Count > 0) o.AddRange(BuildStrTable(strs));

        void PutScalar(int at, object v)
        {
            byte[] bytes = v switch
            {
                null => new byte[4],
                bool b => BitConverter.GetBytes(b ? 1u : 0u),
                int i => BitConverter.GetBytes(i),
                float f => BitConverter.GetBytes(f),
                string s => BitConverter.GetBytes((uint)strIndex[s]),
                _ => throw new InvalidOperationException()
            };
            for (int i = 0; i < 4; i++) o[at + i] = bytes[i];
        }

        int WriteNode(object v)
        {
            int off = o.Count;
            if (v is Dictionary<string, object> dd)
            {
                o.Add(0xC1); Put3(dd.Count);
                var items = dd.OrderBy(kv => keyIndex[kv.Key]).ToList();
                int entryPos = o.Count;
                for (int i = 0; i < items.Count * 8; i++) o.Add(0);
                var deferred = new List<(int slot, object val)>();
                for (int i = 0; i < items.Count; i++)
                {
                    int ep = entryPos + i * 8;
                    int ki = keyIndex[items[i].Key];
                    o[ep] = (byte)(ki & 0xFF); o[ep + 1] = (byte)((ki >> 8) & 0xFF); o[ep + 2] = (byte)((ki >> 16) & 0xFF);
                    o[ep + 3] = TypeOf(items[i].Value);
                    if (items[i].Value is Dictionary<string, object> || items[i].Value is List<object>)
                        deferred.Add((ep + 4, items[i].Value));
                    else PutScalar(ep + 4, items[i].Value);
                }
                foreach (var (slot, val) in deferred) { int c = WriteNode(val); PatchU32(slot, c); }
                return off;
            }
            if (v is List<object> ll)
            {
                o.Add(0xC0); Put3(ll.Count);
                foreach (var item in ll) o.Add(TypeOf(item));
                while (o.Count % 4 != 0) o.Add(0);
                int valsPos = o.Count;
                for (int i = 0; i < ll.Count * 4; i++) o.Add(0);
                var deferred = new List<(int slot, object val)>();
                for (int i = 0; i < ll.Count; i++)
                {
                    int vp = valsPos + i * 4;
                    if (ll[i] is Dictionary<string, object> || ll[i] is List<object>) deferred.Add((vp, ll[i]));
                    else PutScalar(vp, ll[i]);
                }
                foreach (var (slot, item) in deferred) { int c = WriteNode(item); PatchU32(slot, c); }
                return off;
            }
            throw new InvalidOperationException("container expected");
        }

        int rootOff = (root is Dictionary<string, object> || root is List<object>) ? WriteNode(root) : 0;
        PatchU32(4, keyTblOff); PatchU32(8, strTblOff); PatchU32(12, rootOff);
        return o.ToArray();
    }
}
