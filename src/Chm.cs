using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HlpToChm
{
    /// <summary>Writes an uncompressed CHM (ITSF v3) archive.</summary>
    public static class ChmWriter
    {
        const int CHUNK = 0x1000;

        static byte[] EncInt(int n)
        {
            if (n == 0) return new byte[] { 0 };
            var parts = new List<int>();
            while (n != 0) { parts.Add(n & 0x7F); n >>= 7; }
            parts.Reverse();
            var r = new byte[parts.Count];
            for (int i = 0; i < parts.Count; i++)
                r[i] = (byte)(i == parts.Count - 1 ? parts[i] : parts[i] | 0x80);
            return r;
        }

        static byte[] Guid(string s) { return new Guid(s).ToByteArray(); }

        static byte[] NameList(string[] sections)
        {
            var body = new MemoryStream();
            var bw = new BinaryWriter(body);
            bw.Write((ushort)sections.Length);
            foreach (var s in sections)
            {
                bw.Write((ushort)s.Length);
                bw.Write(Encoding.Unicode.GetBytes(s));
                bw.Write((ushort)0);
            }
            var b = body.ToArray();
            var outp = new MemoryStream();
            var ow = new BinaryWriter(outp);
            ow.Write((ushort)((b.Length + 2) / 2));
            ow.Write(b);
            return outp.ToArray();
        }

        static byte[] BuildSystem(string defaultTopic, string title, string hhc, string hhk,
                                  string chmName, int lcid)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write((uint)3);
            Action<int, byte[]> add = (code, data) =>
            {
                w.Write((ushort)code); w.Write((ushort)data.Length); w.Write(data);
            };
            Func<string, byte[]> z = (s) =>
            {
                var b = Encoding.UTF8.GetBytes(s ?? "");
                var r = new byte[b.Length + 1]; Array.Copy(b, r, b.Length); return r;
            };
            if (!string.IsNullOrEmpty(hhc)) add(0, z(hhc));
            if (!string.IsNullOrEmpty(hhk)) add(1, z(hhk));
            // the default topic is stored WITHOUT a leading slash, as real CHMs do
            add(2, z(defaultTopic.TrimStart('/')));
            add(3, z(title));
            var flags = new byte[36];          // lcid, then zeros: no DBCS, no full-text index
            flags[0] = (byte)(lcid & 0xFF); flags[1] = (byte)((lcid >> 8) & 0xFF);
            add(4, flags);
            add(6, z(chmName));
            add(9, z("HLP2CHM 1.0"));
            add(10, new byte[4]);
            // No record 13: that is the binary TOC, and a malformed one breaks the
            // navigation pane. The text sitemap named by record 0 is used instead.
            return ms.ToArray();
        }

        class Ent
        {
            public string Name; public int Sec; public int Off; public int Len;
        }

        public static void Write(string path, List<KeyValuePair<string, byte[]>> files,
                                 string defaultTopic, string title, string hhc, string hhk, int lcid)
        {
            if (lcid == 0) lcid = 0x409;
            string chmName = Path.GetFileName(path);

            var all = new List<KeyValuePair<string, byte[]>>(files);
            all.Add(new KeyValuePair<string, byte[]>("/#SYSTEM",
                BuildSystem(defaultTopic, title, hhc, hhk, chmName, lcid)));
            all.Add(new KeyValuePair<string, byte[]>("/#ITBITS", new byte[0]));
            all.Add(new KeyValuePair<string, byte[]>("::DataSpace/NameList",
                NameList(new string[] { "Uncompressed" })));
            all.Add(new KeyValuePair<string, byte[]>(
                "::DataSpace/Storage/Uncompressed/Transform/List",
                Encoding.Unicode.GetBytes("{7FC28940-9D31-11D0-9B27-00A0C91E9C7C}")));
            all.Add(new KeyValuePair<string, byte[]>(
                "::DataSpace/Storage/Uncompressed/SpanInfo", new byte[8]));
            var ctl = new MemoryStream(); var cw = new BinaryWriter(ctl);
            cw.Write((uint)6); cw.Write((uint)0x4C5A5843); cw.Write((uint)2);
            cw.Write((uint)2); cw.Write((uint)1); cw.Write((uint)0); cw.Write((uint)0); cw.Write((uint)0);
            all.Add(new KeyValuePair<string, byte[]>(
                "::DataSpace/Storage/Uncompressed/ControlData", ctl.ToArray()));

            var content = new MemoryStream();
            var ents = new List<Ent>();
            foreach (var kv in all)
            {
                ents.Add(new Ent { Name = kv.Key, Sec = 0, Off = (int)content.Length, Len = kv.Value.Length });
                content.Write(kv.Value, 0, kv.Value.Length);
            }
            ents.Add(new Ent { Name = "/", Sec = 0, Off = 0, Len = 0 });
            ents.Sort((a, b) => CompareNames(a.Name, b.Name));

            // ---- PMGL chunks ----
            var chunks = new List<byte[]>();
            var cur = new MemoryStream();
            int curEntries = 0;
            int usable = CHUNK - 20 - 2;
            Action flush = () =>
            {
                if (curEntries == 0) return;
                var body = cur.ToArray();
                var blk = new byte[CHUNK];
                Encoding.ASCII.GetBytes("PMGL").CopyTo(blk, 0);
                PutI32(blk, 4, usable - body.Length + 2);
                PutI32(blk, 8, 0);
                PutI32(blk, 12, chunks.Count - 1);
                PutI32(blk, 16, -1);
                Array.Copy(body, 0, blk, 20, body.Length);
                blk[CHUNK - 2] = (byte)(curEntries & 0xFF);
                blk[CHUNK - 1] = (byte)((curEntries >> 8) & 0xFF);
                chunks.Add(blk);
                cur = new MemoryStream(); curEntries = 0;
            };
            foreach (var e in ents)
            {
                var nb = Encoding.UTF8.GetBytes(e.Name);
                var rec = new MemoryStream();
                var lenb = EncInt(nb.Length); rec.Write(lenb, 0, lenb.Length);
                rec.Write(nb, 0, nb.Length);
                var a1 = EncInt(e.Sec); rec.Write(a1, 0, a1.Length);
                var a2 = EncInt(e.Off); rec.Write(a2, 0, a2.Length);
                var a3 = EncInt(e.Len); rec.Write(a3, 0, a3.Length);
                var rb = rec.ToArray();
                if (cur.Length + rb.Length > usable) flush();
                cur.Write(rb, 0, rb.Length); curEntries++;
            }
            flush();
            for (int i = 0; i < chunks.Count; i++)
                PutI32(chunks[i], 16, i + 1 < chunks.Count ? i + 1 : -1);

            // ---- ITSP directory header ----
            var dir = new MemoryStream(); var dw = new BinaryWriter(dir);
            dw.Write(Encoding.ASCII.GetBytes("ITSP"));
            dw.Write((uint)1); dw.Write((uint)0x54); dw.Write((uint)0x0A);
            dw.Write((uint)CHUNK); dw.Write((uint)2);
            dw.Write((int)1); dw.Write((int)(-1));
            dw.Write((int)0); dw.Write((int)(chunks.Count - 1));
            dw.Write((int)(-1)); dw.Write((uint)chunks.Count);
            dw.Write((uint)lcid);
            dw.Write(Guid("5D02926A-212E-11D0-9DF9-00A0C922E6EC"));
            dw.Write((uint)0x54); dw.Write((int)(-1)); dw.Write((int)(-1)); dw.Write((int)(-1));
            if (dir.Length != 0x54) throw new Exception("ITSP header length " + dir.Length);
            foreach (var c in chunks) dir.Write(c, 0, c.Length);
            var dirBytes = dir.ToArray();

            int HDRLEN = 0x60;
            long sec0Off = HDRLEN, sec0Len = 0x18;
            long sec1Off = sec0Off + sec0Len, sec1Len = dirBytes.Length;
            long contentOff = sec1Off + sec1Len;
            long fileSize = contentOff + content.Length;

            var hs = new MemoryStream(); var hw = new BinaryWriter(hs);
            hw.Write(Encoding.ASCII.GetBytes("ITSF"));
            hw.Write((uint)3); hw.Write((uint)HDRLEN); hw.Write((uint)1);
            hw.Write((uint)0); hw.Write((uint)lcid);
            hw.Write(Guid("7C01FD10-7BAA-11D0-9E0C-00A0C922E6EC"));
            hw.Write(Guid("7C01FD11-7BAA-11D0-9E0C-00A0C922E6EC"));
            hw.Write(sec0Off); hw.Write(sec0Len);
            hw.Write(sec1Off); hw.Write(sec1Len);
            hw.Write(contentOff);
            if (hs.Length != HDRLEN) throw new Exception("ITSF header length " + hs.Length);

            var s0 = new MemoryStream(); var s0w = new BinaryWriter(s0);
            s0w.Write((uint)0x01FE); s0w.Write((uint)0);
            s0w.Write(fileSize);
            s0w.Write((uint)0); s0w.Write((uint)0);

            using (var f = new FileStream(path, FileMode.Create, FileAccess.Write))
            {
                var h = hs.ToArray(); f.Write(h, 0, h.Length);
                var a = s0.ToArray(); f.Write(a, 0, a.Length);
                f.Write(dirBytes, 0, dirBytes.Length);
                var c = content.ToArray(); f.Write(c, 0, c.Length);
            }
        }

        static void PutI32(byte[] b, int o, int v)
        {
            b[o] = (byte)(v & 0xFF); b[o + 1] = (byte)((v >> 8) & 0xFF);
            b[o + 2] = (byte)((v >> 16) & 0xFF); b[o + 3] = (byte)((v >> 24) & 0xFF);
        }

        static int CompareNames(string a, string b)
        {
            var x = Encoding.UTF8.GetBytes(a); var y = Encoding.UTF8.GetBytes(b);
            int n = Math.Min(x.Length, y.Length);
            for (int i = 0; i < n; i++) if (x[i] != y[i]) return x[i] < y[i] ? -1 : 1;
            return x.Length.CompareTo(y.Length);
        }
    }
}
