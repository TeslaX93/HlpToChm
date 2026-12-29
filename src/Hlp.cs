using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HlpToChm
{
    /// <summary>One run of text with its font, plus an optional hyperlink target.</summary>
    public class Run
    {
        public string Text;
        public int Font;
        public int LinkTopicOffset = -1;   // -1 = no link
        public string LinkExternal;        // non-null = jump into another file
        public bool IsBreak;               // <br>
        public bool IsParaEnd;             // end of paragraph
        public int ImageNumber = -1;       // |bmNN referenced here
        public int ImageAlign;             // 0 inline, 1 left, 2 right
    }

    public class Paragraph
    {
        public List<Run> Runs = new List<Run>();
        public bool Reliable;              // formatting stream was located unambiguously
    }

    public class Topic
    {
        public int Index;
        public int TopicPos;               // position of its TOPICHEADER
        public int TopicOffset = -1;       // from |TTLBTREE
        public string Title = "";
        public List<Paragraph> Paragraphs = new List<Paragraph>();
        public string FileName;            // inside the CHM
    }

    public class FontDesc
    {
        public bool Bold, Italic, Underline, StrikeOut;
        public int HalfPoints = 20;
        public int FaceIndex;
        public int Rgb = 0;
        public string Face = "";
    }

    public class HlpException : Exception
    {
        public HlpException(string m) : base(m) { }
    }

    public class HlpFile
    {
        byte[] d;
        public Dictionary<string, int> Files = new Dictionary<string, int>(StringComparer.Ordinal);
        public int Minor, Major, SysFlags, TopicBlockSize;
        public bool Lz;
        public string Title = "", Copyright = "";
        public int Lcid = 0;
        public int CharsetByte = -1;
        public List<Topic> Topics = new List<Topic>();
        public List<FontDesc> Fonts = new List<FontDesc>();
        public Dictionary<string, List<int>> Keywords = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        public Dictionary<int, int> ContextHashToOffset = new Dictionary<int, int>();
        public Encoding Enc = Encoding.Default;
        public int UnreliableParagraphs = 0;
        public HashSet<int> UsedBitmaps = new HashSet<int>();

        /// <summary>Raw contents of the |bmNN internal file, or null.</summary>
        public byte[] GetBitmap(int n)
        {
            string key = "|bm" + n;
            if (!Files.ContainsKey(key)) return null;
            try { return FileData(key); }
            catch (Exception) { return null; }
        }

        List<byte[]> blocks = new List<byte[]>();
        List<int[]> blockHdrs = new List<int[]>();
        List<byte[]> phrases;
        bool hallMode;

        // ---------- little helpers ----------
        static ushort U16(byte[] b, int o) { return (ushort)(b[o] | (b[o + 1] << 8)); }
        static short I16(byte[] b, int o) { return (short)(b[o] | (b[o + 1] << 8)); }
        static int I32(byte[] b, int o)
        {
            return b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);
        }

        public static byte[] Lz77(byte[] src, int from, int len)
        {
            var outp = new List<byte>(len * 3);
            int i = from, end = from + len;
            while (i < end)
            {
                int bits = src[i++];
                for (int k = 0; k < 8; k++)
                {
                    if (i >= end) break;
                    if ((bits & (1 << k)) != 0)
                    {
                        if (i + 1 >= end) break;
                        int w = src[i] | (src[i + 1] << 8); i += 2;
                        int length = (w >> 12) + 3;
                        int off = (w & 0xFFF) + 1;
                        if (off > outp.Count) return outp.ToArray();
                        int bas = outp.Count - off;
                        for (int q = 0; q < length; q++) outp.Add(outp[bas + q]);
                    }
                    else outp.Add(src[i++]);
                }
            }
            return outp.ToArray();
        }

        // ---------- open ----------
        public HlpFile(string path)
        {
            d = File.ReadAllBytes(path);
            if (d.Length < 16 || I32(d, 0) != 0x00035F3F)
                throw new HlpException("Not a WinHelp (HLP) file - the 0x00035F3F signature is missing.");
            int dirStart = I32(d, 4);
            ReadDirectory(dirStart);
            if (!Files.ContainsKey("|SYSTEM")) throw new HlpException("Internal file |SYSTEM is missing.");
            ReadSystem();
            PickEncoding();
            if (!Files.ContainsKey("|TOPIC")) throw new HlpException("Internal file |TOPIC is missing - there is no content.");
            LoadPhrases();
            LoadTopicBlocks();
            LoadFonts();
            ReadTitles();
            ReadContext();
            ReadKeywords();
            WalkTopics();
        }

        byte[] FileData(string name)
        {
            int off = Files[name];
            int used = I32(d, off + 4);
            if (used < 0 || off + 9 + used > d.Length) used = Math.Max(0, d.Length - off - 9);
            var r = new byte[used];
            Array.Copy(d, off + 9, r, 0, used);
            return r;
        }

        /// <summary>Walks the leaf pages of an internal B+ tree, returning (pageDataOffset, nEntries).</summary>
        List<int[]> BtreeLeaves(int fileOff, out string structure)
        {
            int bas = fileOff + 9;
            if (U16(d, bas) != 0x293B) throw new HlpException("Damaged B-tree in the HLP file.");
            int pageSize = U16(d, bas + 4);
            int e = bas + 6;
            int z = e; while (z < bas + 22 && d[z] != 0) z++;
            structure = Encoding.ASCII.GetString(d, e, z - e);
            short rootPage = I16(d, bas + 26);
            short nLevels = I16(d, bas + 32);
            int pageStart = bas + 38;
            int page = rootPage;
            for (int i = 0; i < nLevels - 1; i++)
            {
                int po = pageStart + page * pageSize;
                if (po + 6 > d.Length) throw new HlpException("Damaged B-tree (page points past the end of the file).");
                page = I16(d, po + 4);
            }
            var res = new List<int[]>();
            var guard = new HashSet<int>();
            while (page != -1 && page >= 0)
            {
                if (!guard.Add(page)) break;
                int po = pageStart + page * pageSize;
                if (po + 8 > d.Length) break;
                int n = I16(d, po + 2);
                int next = I16(d, po + 6);
                res.Add(new int[] { po + 8, n });
                page = next;
            }
            return res;
        }

        int ReadStringZ(int p, out string s)
        {
            int e = p; while (e < d.Length && d[e] != 0) e++;
            s = Enc.GetString(d, p, e - p);
            return e + 1;
        }

        void ReadDirectory(int dirStart)
        {
            string st;
            foreach (var pg in BtreeLeaves(dirStart, out st))
            {
                int p = pg[0];
                for (int i = 0; i < pg[1]; i++)
                {
                    int e = p; while (e < d.Length && d[e] != 0) e++;
                    string name = Encoding.ASCII.GetString(d, p, e - p);
                    p = e + 1;
                    if (p + 4 > d.Length) return;
                    Files[name] = I32(d, p);
                    p += 4;
                }
            }
        }

        void ReadSystem()
        {
            byte[] s = FileData("|SYSTEM");
            if (s.Length < 12) throw new HlpException("Damaged |SYSTEM.");
            Minor = I16(s, 2); Major = I16(s, 4);
            SysFlags = U16(s, 10);
            if (Minor <= 16)
            {
                int z = 12; while (z < s.Length && s[z] != 0) z++;
                Title = Encoding.ASCII.GetString(s, 12, Math.Max(0, z - 12));
                Lz = false; TopicBlockSize = 2048;
            }
            else
            {
                int p = 12;
                while (p + 4 <= s.Length)
                {
                    int rt = I16(s, p); int sz = U16(s, p + 2); p += 4;
                    if (sz < 0 || p + sz > s.Length) break;
                    if (rt == 1) Title = AsciiZ(s, p, sz);
                    else if (rt == 2) Copyright = AsciiZ(s, p, sz);
                    else if (rt == 9 && sz >= 10) Lcid = U16(s, p + 8);
                    else if (rt == 11 && sz >= 3) CharsetByte = s[p + 2];
                    p += sz;
                }
                Lz = (SysFlags == 4 || SysFlags == 8);
                TopicBlockSize = (SysFlags == 8) ? 2048 : 4096;
            }
        }

        static string AsciiZ(byte[] b, int off, int len)
        {
            int z = off; int end = off + len;
            while (z < end && b[z] != 0) z++;
            return Encoding.Default.GetString(b, off, z - off);
        }

        void PickEncoding()
        {
            int cp = 0;
            if (Lcid != 0)
            {
                switch (Lcid & 0x3FF)
                {
                    case 0x09: case 0x07: case 0x0C: case 0x0A: case 0x10:
                    case 0x13: case 0x16: case 0x1D: case 0x0B: case 0x06:
                    case 0x14: case 0x0F: case 0x2D: case 0x3E: cp = 1252; break;
                    case 0x05: case 0x0E: case 0x15: case 0x18: case 0x1A:
                    case 0x1B: case 0x24: case 0x1C: case 0x27: cp = 1250; break;
                    case 0x19: case 0x22: case 0x23: case 0x1F2: cp = 1251; break;
                    case 0x08: cp = 1253; break;
                    case 0x1F: cp = 1254; break;
                    case 0x0D: cp = 1255; break;
                    case 0x01: cp = 1256; break;
                    case 0x25: case 0x26: case 0x27 + 0x100: cp = 1257; break;
                    case 0x11: cp = 932; break;
                    case 0x04: cp = 936; break;
                    case 0x12: cp = 949; break;
                    case 0x1E: cp = 874; break;
                    case 0x2A: cp = 1258; break;
                }
            }
            if (cp == 0 && CharsetByte >= 0)
            {
                switch (CharsetByte)
                {
                    case 0: cp = 1252; break;
                    case 238: cp = 1250; break;
                    case 204: cp = 1251; break;
                    case 161: cp = 1253; break;
                    case 162: cp = 1254; break;
                    case 177: cp = 1255; break;
                    case 178: cp = 1256; break;
                    case 186: cp = 1257; break;
                    case 222: cp = 874; break;
                    case 128: cp = 932; break;
                    case 134: cp = 936; break;
                    case 129: cp = 949; break;
                    case 136: cp = 950; break;
                }
            }
            if (cp == 0) { Enc = Encoding.Default; return; }
            try { Enc = Encoding.GetEncoding(cp); }
            catch { Enc = Encoding.Default; }
        }

        // ---------- phrases ----------
        void LoadPhrases()
        {
            phrases = null; hallMode = false;
            if (Files.ContainsKey("|PhrIndex") && Files.ContainsKey("|PhrImage"))
            {
                byte[] idx = FileData("|PhrIndex");
                byte[] img = FileData("|PhrImage");
                if (idx.Length < 28) return;
                int entries = I32(idx, 4);
                int imgSize = I32(idx, 12);
                int imgCompSize = I32(idx, 16);
                int bits = U16(idx, 24) & 0x0F;
                if (entries <= 0 || entries > 1000000) return;
                if (imgCompSize != imgSize) img = Lz77(img, 0, img.Length);
                int pos = 28, mask = 0, val = 0;
                Func<int> getbit = () =>
                {
                    if (mask == 0) { val = pos < idx.Length ? idx[pos] : 0; pos++; mask = 1; }
                    int b = ((val & mask) != 0) ? 1 : 0;
                    mask = (mask << 1) & 0xFF;
                    return b;
                };
                var offs = new int[entries + 1];
                int off = 0;
                for (int i = 0; i < entries; i++)
                {
                    int n = 1;
                    while (getbit() != 0) n += 1 << bits;
                    if (getbit() != 0) n += 1;
                    if (getbit() != 0) n += 2;
                    if (bits > 2 && getbit() != 0) n += 4;
                    if (bits > 3 && getbit() != 0) n += 8;
                    if (bits > 4 && getbit() != 0) n += 16;
                    off += n; offs[i + 1] = off;
                }
                if (off != imgSize) return;             // integrity check
                var ph = new List<byte[]>(entries);
                for (int i = 0; i < entries; i++)
                {
                    int a = offs[i], b2 = offs[i + 1];
                    if (b2 > img.Length) return;
                    var piece = new byte[b2 - a];
                    Array.Copy(img, a, piece, 0, b2 - a);
                    ph.Add(piece);
                }
                phrases = ph; hallMode = true;
                return;
            }
            if (Files.ContainsKey("|Phrases"))
            {
                byte[] s = FileData("|Phrases");
                if (s.Length < 4) return;
                int n = U16(s, 0); int mark = U16(s, 2);
                byte[] tbl; byte[] text;
                if (mark == 0x0100)
                {
                    if (s.Length < 8 + 2 * (n + 1)) return;
                    tbl = new byte[2 * (n + 1)];
                    Array.Copy(s, 8, tbl, 0, tbl.Length);
                    text = Lz77(s, 8 + 2 * (n + 1), s.Length - 8 - 2 * (n + 1));
                }
                else
                {
                    if (s.Length < 2 + 2 * (n + 1)) return;
                    tbl = new byte[2 * (n + 1)];
                    Array.Copy(s, 2, tbl, 0, tbl.Length);
                    text = new byte[s.Length - 2 - 2 * (n + 1)];
                    Array.Copy(s, 2 + 2 * (n + 1), text, 0, text.Length);
                }
                int bas = U16(tbl, 0);
                var ph = new List<byte[]>(n);
                for (int i = 0; i < n; i++)
                {
                    int a = U16(tbl, 2 * i) - bas, b2 = U16(tbl, 2 * (i + 1)) - bas;
                    if (a < 0 || b2 < a || b2 > text.Length) return;
                    var piece = new byte[b2 - a];
                    Array.Copy(text, a, piece, 0, b2 - a);
                    ph.Add(piece);
                }
                phrases = ph; hallMode = false;
            }
        }

        /// <summary>Expands phrase-compressed LinkData2. Returns null on failure.</summary>
        byte[] Expand(byte[] data)
        {
            if (phrases == null) return null;
            var o = new List<byte>(data.Length * 3);
            int i = 0, n = data.Length;
            if (hallMode)
            {
                while (i < n)
                {
                    int c = data[i++]; int k;
                    if ((c & 1) == 0) k = c >> 1;
                    else if ((c & 7) == 3)
                    {
                        int cnt = (c >> 3) + 1;
                        if (i + cnt > n) return null;
                        for (int q = 0; q < cnt; q++) o.Add(data[i + q]);
                        i += cnt; continue;
                    }
                    else if ((c & 0x0F) == 0x07)
                    { int cnt = (c >> 4) + 1; for (int q = 0; q < cnt; q++) o.Add((byte)' '); continue; }
                    else if ((c & 0x0F) == 0x0F)
                    { int cnt = (c >> 4) + 1; for (int q = 0; q < cnt; q++) o.Add(0); continue; }
                    else
                    {
                        if (i >= n) return null;
                        int j = data[i++];
                        k = 128 + 256 * (c >> 2) + j;
                    }
                    if (k < 0 || k >= phrases.Count) return null;
                    o.AddRange(phrases[k]);
                }
            }
            else
            {
                while (i < n)
                {
                    int c = data[i++];
                    if (c == 0) { o.Add(0); continue; }
                    if (c >= 0x10) { o.Add((byte)c); continue; }
                    if (i >= n) break;
                    int j = data[i++];
                    int k = (c - 1) * 128 + (j >> 1);
                    if (k < 0 || k >= phrases.Count) return null;
                    o.AddRange(phrases[k]);
                    if ((j & 1) != 0) o.Add((byte)' ');
                }
            }
            return o.ToArray();
        }

        // ---------- |TOPIC address space ----------
        void LoadTopicBlocks()
        {
            byte[] raw = FileData("|TOPIC");
            int p = 0;
            while (p + 12 <= raw.Length)
            {
                var hdr = new int[] { I32(raw, p), I32(raw, p + 4), I32(raw, p + 8) };
                int bodyLen = Math.Min(TopicBlockSize, raw.Length - p) - 12;
                if (bodyLen <= 0) break;
                byte[] body;
                if (Lz) body = Lz77(raw, p + 12, bodyLen);
                else { body = new byte[bodyLen]; Array.Copy(raw, p + 12, body, 0, bodyLen); }
                blocks.Add(body); blockHdrs.Add(hdr);
                p += TopicBlockSize;
            }
            if (blocks.Count == 0) throw new HlpException("Internal file |TOPIC is empty.");
        }

        /// <summary>Reads `length` bytes from TopicPos; block headers occupy 12 bytes of each 0x4000 slot.</summary>
        byte[] ReadAt(int pos, int length)
        {
            var o = new List<byte>(length);
            int guard = 0;
            while (length > 0 && guard++ < 200000)
            {
                int bn = pos / 0x4000, bo = pos % 0x4000 - 12;
                if (bn < 0 || bn >= blocks.Count) break;
                if (bo < 0) { pos = bn * 0x4000 + 12; continue; }
                byte[] body = blocks[bn];
                if (bo >= body.Length) { pos = (bn + 1) * 0x4000 + 12; continue; }
                int take = Math.Min(length, body.Length - bo);
                for (int q = 0; q < take; q++) o.Add(body[bo + q]);
                length -= take; pos += take;
            }
            return o.ToArray();
        }

        // ---------- metadata ----------
        void LoadFonts()
        {
            if (!Files.ContainsKey("|FONT")) return;
            byte[] s = FileData("|FONT");
            if (s.Length < 8) return;
            int nFace = U16(s, 0), nDesc = U16(s, 2), faceOff = U16(s, 4), descOff = U16(s, 6);
            if (nFace <= 0 || nDesc <= 0 || descOff <= faceOff || descOff > s.Length) return;
            int faceLen = (descOff - faceOff) / nFace;
            var faces = new List<string>();
            for (int i = 0; i < nFace; i++)
            {
                int a = faceOff + i * faceLen;
                if (a + faceLen > s.Length) break;
                int z = a; int end = a + faceLen;
                while (z < end && s[z] != 0) z++;
                faces.Add(Enc.GetString(s, a, z - a).Trim());
            }
            int descLen = (s.Length - descOff) / nDesc;
            for (int i = 0; i < nDesc; i++)
            {
                int a = descOff + i * descLen;
                if (a + Math.Min(descLen, 11) > s.Length) break;
                var fd = new FontDesc();
                if (descLen >= 11)
                {
                    int attr = s[a];
                    fd.Bold = (attr & 1) != 0;
                    fd.Italic = (attr & 2) != 0;
                    fd.Underline = (attr & 4) != 0;
                    fd.StrikeOut = (attr & 8) != 0;
                    fd.HalfPoints = s[a + 1];
                    fd.FaceIndex = U16(s, a + 3);
                    fd.Rgb = (s[a + 5] << 16) | (s[a + 6] << 8) | s[a + 7];
                }
                if (fd.FaceIndex >= 0 && fd.FaceIndex < faces.Count) fd.Face = faces[fd.FaceIndex];
                Fonts.Add(fd);
            }
        }

        List<int[]> titleOffsets = new List<int[]>();   // {topicOffset}
        List<string> titleTexts = new List<string>();

        void ReadTitles()
        {
            if (!Files.ContainsKey("|TTLBTREE")) return;
            try
            {
                string st;
                foreach (var pg in BtreeLeaves(Files["|TTLBTREE"], out st))
                {
                    int p = pg[0];
                    for (int i = 0; i < pg[1]; i++)
                    {
                        if (p + 4 > d.Length) return;
                        int to = I32(d, p); p += 4;
                        string s; p = ReadStringZ(p, out s);
                        titleOffsets.Add(new int[] { to });
                        titleTexts.Add(s);
                    }
                }
            }
            catch (Exception) { titleOffsets.Clear(); titleTexts.Clear(); }
        }

        void ReadContext()
        {
            if (!Files.ContainsKey("|CONTEXT")) return;
            try
            {
                string st;
                foreach (var pg in BtreeLeaves(Files["|CONTEXT"], out st))
                {
                    int p = pg[0];
                    for (int i = 0; i < pg[1]; i++)
                    {
                        if (p + 8 > d.Length) return;
                        int h = I32(d, p); int to = I32(d, p + 4); p += 8;
                        ContextHashToOffset[h] = to;
                    }
                }
            }
            catch (Exception) { }
        }

        void ReadKeywords()
        {
            if (!Files.ContainsKey("|KWBTREE") || !Files.ContainsKey("|KWDATA")) return;
            try
            {
                byte[] kw = FileData("|KWDATA");
                string st;
                foreach (var pg in BtreeLeaves(Files["|KWBTREE"], out st))
                {
                    int p = pg[0];
                    for (int i = 0; i < pg[1]; i++)
                    {
                        string word; p = ReadStringZ(p, out word);
                        if (p + 6 > d.Length) return;
                        int count = I16(d, p); int dataOff = I32(d, p + 2); p += 6;
                        if (word.Length == 0 || count <= 0 || count > 10000) continue;
                        var lst = new List<int>();
                        for (int q = 0; q < count; q++)
                        {
                            int a = dataOff + q * 4;
                            if (a + 4 > kw.Length) break;
                            lst.Add(I32(kw, a));
                        }
                        if (lst.Count > 0) Keywords[word] = lst;
                    }
                }
            }
            catch (Exception) { Keywords.Clear(); }
        }

        // ---------- compressed numbers ----------
        static int CWord(byte[] b, ref int p)
        {
            if (p >= b.Length) throw new IndexOutOfRangeException();
            if ((b[p] & 1) != 0) { int v = U16(b, p) >> 1; p += 2; return v; }
            int w = b[p] >> 1; p += 1; return w;
        }
        static int CLong(byte[] b, ref int p)
        {
            if (p >= b.Length) throw new IndexOutOfRangeException();
            if ((b[p] & 1) != 0)
            {
                int v = (int)((uint)I32(b, p) >> 1); p += 4; return v;
            }
            int w = U16(b, p) >> 1; p += 2; return w;
        }

        class SCmd { public int Code; public int Arg; public byte[] Data; public bool Breaks; }

        /// <summary>Strictly parses the formatting-command stream. Returns null if it does not fit exactly.</summary>
        static List<SCmd> ParseStream(byte[] a, int start, out int breaks)
        {
            breaks = 0;
            var cmds = new List<SCmd>();
            int p = start, n = a.Length, br = 0;
            while (p < n)
            {
                int c = a[p++];
                if (c == 0xFF) { if (p != n) return null; breaks = br; return cmds; }
                switch (c)
                {
                    case 0x80:
                        if (p + 2 > n) return null;
                        cmds.Add(new SCmd { Code = c, Arg = I16(a, p), Breaks = true }); p += 2; br++; break;
                    case 0x81: case 0x82: case 0x83: case 0x89:
                        cmds.Add(new SCmd { Code = c, Breaks = true }); br++; break;
                    case 0x8B: case 0x8C:
                        cmds.Add(new SCmd { Code = c }); break;
                    case 0x20:
                        if (p + 4 > n) return null;
                        cmds.Add(new SCmd { Code = c, Breaks = true }); p += 4; br++; break;
                    case 0x21:
                        if (p + 2 > n) return null;
                        cmds.Add(new SCmd { Code = c }); p += 2; break;
                    case 0x86: case 0x87: case 0x88:
                        {
                            if (p + 1 > n) return null;
                            int op = p - 1;               // offset of the opcode itself
                            if (a[p] == 0x22)
                            {
                                // Reference to an embedded |bmNN: the whole command is
                                // 9 bytes and the bitmap number is a u16 at offset 7.
                                if (op + 9 > n) return null;
                                cmds.Add(new SCmd
                                {
                                    Code = c, Breaks = true,
                                    Arg = U16(a, op + 7)
                                });
                                p = op + 9; br++; break;
                            }
                            p += 1;                       // some other picture flavour
                            int sz;
                            try { sz = CLong(a, ref p); } catch (Exception) { return null; }
                            if (sz < 0 || p + sz > n) return null;
                            cmds.Add(new SCmd { Code = c, Breaks = true, Arg = -1 });
                            p += sz; br++; break;
                        }
                    case 0xC8: case 0xCC:
                        {
                            if (p + 2 > n) return null;
                            int sz = U16(a, p); p += 2;
                            if (p + sz > n) return null;
                            var dat = new byte[sz]; Array.Copy(a, p, dat, 0, sz);
                            cmds.Add(new SCmd { Code = c, Data = dat, Breaks = true });
                            p += sz; br++; break;
                        }
                    case 0xE0: case 0xE1: case 0xE2: case 0xE3: case 0xE6: case 0xE7:
                        if (p + 4 > n) return null;
                        cmds.Add(new SCmd { Code = c, Arg = I32(a, p), Breaks = true }); p += 4; br++; break;
                    case 0xEA: case 0xEB: case 0xEE: case 0xEF:
                        {
                            if (p + 2 > n) return null;
                            int sz = U16(a, p);
                            if (sz < 2 || p + sz > n) return null;
                            var dat = new byte[sz - 2]; Array.Copy(a, p + 2, dat, 0, sz - 2);
                            cmds.Add(new SCmd { Code = c, Data = dat, Breaks = true });
                            p += sz; br++; break;
                        }
                    default:
                        return null;
                }
            }
            return null;    // must terminate with 0xFF
        }

        /// <summary>Self-validating search for the start of the command stream.</summary>
        static List<SCmd> FindStream(byte[] ld1, int wantBreaks, out bool reliable)
        {
            reliable = false;
            List<SCmd> found = null; int hits = 0;
            int lim = Math.Min(ld1.Length, 80);
            for (int s = 0; s < lim; s++)
            {
                int br;
                var c = ParseStream(ld1, s, out br);
                if (c != null && br == wantBreaks)
                {
                    hits++;
                    // Keep the LAST match. Ambiguity only arises from the commands that
                    // consume no text segment (non-break space / hyphen), so an earlier
                    // start is one that mistook paragraph-attribute bytes for commands
                    // and would inject characters that are not in the topic.
                    found = c;
                }
            }
            if (hits == 1) { reliable = true; return found; }
            if (hits > 1) return found;
            // last resort: any exact parse, ignoring the segment count
            for (int s = 0; s < lim; s++)
            {
                int br;
                var c = ParseStream(ld1, s, out br);
                if (c != null) return c;
            }
            return null;
        }

        // ---------- topic walk ----------
        void WalkTopics()
        {
            Topic cur = null;
            int bn = 0, pos = 12;
            while (bn < blocks.Count)
            {
                int blkEnd = bn * 0x4000 + 12 + blocks[bn].Length;
                while (pos < blkEnd)
                {
                    byte[] raw = ReadAt(pos, 21);
                    if (raw.Length < 21) break;
                    int bs = I32(raw, 0), dl2 = I32(raw, 4), next = I32(raw, 12), dl1 = I32(raw, 16);
                    int rt = raw[20];
                    if (!(dl1 >= 21 && bs >= dl1 && bs <= (1 << 20)) || next != pos + bs) break;
                    byte[] blk = ReadAt(pos, bs);
                    if (blk.Length < bs) break;
                    var ld1 = new byte[dl1 - 21]; Array.Copy(blk, 21, ld1, 0, dl1 - 21);
                    var ld2 = new byte[bs - dl1]; Array.Copy(blk, dl1, ld2, 0, bs - dl1);

                    if (rt == 0x02 || rt == 0x01)
                    {
                        cur = new Topic { Index = Topics.Count, TopicPos = pos };
                        Topics.Add(cur);
                    }
                    else if ((rt == 0x20 || rt == 0x23) && cur != null)
                    {
                        if (ld2.Length < dl2)
                        {
                            var ex = Expand(ld2);
                            if (ex != null && ex.Length == dl2) ld2 = ex;
                        }
                        try { RenderParagraph(cur, ld1, ld2); }
                        catch (Exception) { }
                    }
                    pos += bs;
                }
                // recover at the next block using its FirstTopicLink
                int nb = bn + 1;
                while (nb < blocks.Count)
                {
                    int flt = blockHdrs[nb][1];
                    if (flt / 0x4000 == nb && flt > pos) break;
                    nb++;
                }
                if (nb >= blocks.Count) break;
                bn = nb; pos = blockHdrs[nb][1];
            }
            AssignTitles();
        }

        static List<byte[]> SplitSegments(byte[] ld2)
        {
            var segs = new List<byte[]>();
            int start = 0;
            for (int i = 0; i < ld2.Length; i++)
            {
                if (ld2[i] == 0)
                {
                    var s = new byte[i - start]; Array.Copy(ld2, start, s, 0, i - start);
                    segs.Add(s); start = i + 1;
                }
            }
            if (start < ld2.Length)
            {
                var s = new byte[ld2.Length - start]; Array.Copy(ld2, start, s, 0, ld2.Length - start);
                segs.Add(s);
            }
            return segs;
        }

        void RenderParagraph(Topic t, byte[] ld1, byte[] ld2)
        {
            var segs = SplitSegments(ld2);
            int wantBreaks = segs.Count - 1;
            bool reliable;
            var cmds = FindStream(ld1, wantBreaks, out reliable);
            if (!reliable) UnreliableParagraphs++;

            var para = new Paragraph { Reliable = reliable };
            int si = 0, font = 0;

            // A jump command PRECEDES its hotspot; the hotspot text is whatever is
            // emitted until the matching 0x89 (end of hotspot).
            int pendingLink = -1;
            bool pendingExternal = false;

            Action<string> addText = (s) =>
            {
                if (s.Length == 0) return;
                para.Runs.Add(new Run
                {
                    Text = s, Font = font,
                    LinkTopicOffset = pendingExternal ? -1 : pendingLink,
                    LinkExternal = pendingExternal ? "?" : null
                });
            };

            if (cmds == null)
            {
                // fallback: plain text only, no formatting
                var sb = new StringBuilder();
                foreach (var s in segs) sb.Append(Enc.GetString(s));
                para.Runs.Add(new Run { Text = sb.ToString(), Font = 0 });
                t.Paragraphs.Add(para);
                return;
            }

            foreach (var c in cmds)
            {
                if (c.Breaks)
                {
                    if (si < segs.Count) addText(Enc.GetString(segs[si++]));
                }
                switch (c.Code)
                {
                    case 0x80: font = c.Arg; break;
                    case 0x81: para.Runs.Add(new Run { IsBreak = true }); break;
                    case 0x82:
                        para.Runs.Add(new Run { IsParaEnd = true });
                        pendingLink = -1; pendingExternal = false;
                        break;
                    case 0x83: addText("    "); break;
                    case 0x8B: addText(" "); break;
                    case 0x8C: addText("‑"); break;
                    case 0x89:                        // end of hotspot
                        pendingLink = -1; pendingExternal = false;
                        break;
                    case 0x86: case 0x87: case 0x88:
                        if (c.Arg >= 0 && Files.ContainsKey("|bm" + c.Arg))
                        {
                            para.Runs.Add(new Run
                            {
                                ImageNumber = c.Arg,
                                ImageAlign = (c.Code == 0x87) ? 1 : (c.Code == 0x88 ? 2 : 0),
                                LinkTopicOffset = pendingExternal ? -1 : pendingLink
                            });
                            UsedBitmaps.Add(c.Arg);
                        }
                        break;
                    case 0xE0: case 0xE1: case 0xE2: case 0xE3: case 0xE6: case 0xE7:
                        {
                            // 0xE2/0xE3/0xE6/0xE7 carry a |CONTEXT hash, not a TopicOffset.
                            int off;
                            pendingLink = ContextHashToOffset.TryGetValue(c.Arg, out off) ? off : c.Arg;
                            pendingExternal = false;
                            break;
                        }
                    case 0xEA: case 0xEB: case 0xEE: case 0xEF:
                        pendingLink = -1; pendingExternal = true;
                        break;
                }
            }
            while (si < segs.Count) addText(Enc.GetString(segs[si++]));
            t.Paragraphs.Add(para);
        }

        void AssignTitles()
        {
            // |TTLBTREE normally has one entry per topic (plus one extra); map them in order.
            for (int i = 0; i < Topics.Count; i++)
            {
                if (i < titleTexts.Count)
                {
                    Topics[i].TopicOffset = titleOffsets[i][0];
                    Topics[i].Title = (titleTexts[i] ?? "").Trim();
                }
            }
            foreach (var t in Topics)
            {
                if (t.Title.Length > 0) continue;
                // No title of its own (typically a glossary popup): take the opening
                // words of the body, kept short enough to read in the contents pane.
                string s = FirstTextOf(t);
                if (s.Length == 0) { t.Title = "Topic " + (t.Index + 1); continue; }
                if (s.Length > 60)
                {
                    int cut = s.LastIndexOf(' ', 60);
                    if (cut < 25) cut = 60;
                    s = s.Substring(0, cut).TrimEnd() + "…";
                }
                t.Title = s;
            }
        }

        /// <summary>First run that actually reads as words, so a stray dash never becomes a title.</summary>
        static string FirstTextOf(Topic t)
        {
            foreach (var p in t.Paragraphs)
                foreach (var r in p.Runs)
                    if (r.Text != null)
                    {
                        string s = r.Text.Trim();
                        if (s.Length == 0) continue;
                        foreach (char c in s)
                            if (char.IsLetterOrDigit(c)) return s;
                    }
            return "";
        }

        /// <summary>True when the topic would render as a blank page.</summary>
        public static bool HasContent(Topic t)
        {
            foreach (var p in t.Paragraphs)
                foreach (var r in p.Runs)
                {
                    if (r.ImageNumber >= 0) return true;
                    if (r.Text != null && r.Text.Trim().Length > 0) return true;
                }
            return false;
        }

        /// <summary>Maps a link TopicOffset to a topic index (largest TTLBTREE offset &lt;= target).</summary>
        public int TopicIndexForOffset(int topicOffset)
        {
            int best = -1, bestOff = int.MinValue;
            foreach (var t in Topics)
            {
                if (t.TopicOffset >= 0 && t.TopicOffset <= topicOffset && t.TopicOffset > bestOff)
                { bestOff = t.TopicOffset; best = t.Index; }
            }
            return best;
        }

        /// <summary>WinHelp context-string hash (base 43).</summary>
        public static int ContextHash(string name)
        {
            if (name.Length == 0) return 1;
            uint h = 0;
            foreach (char ch in name)
            {
                int v = 0;
                if (ch >= '0' && ch <= '9') v = ch - '0' + 1;
                else if (ch == '.') v = 12;
                else if (ch == '_') v = 13;
                else if (ch >= 'A' && ch <= 'Z') v = ch - 'A' + 14;
                else if (ch >= 'a' && ch <= 'z') v = ch - 'a' + 14;
                else v = 0;
                h = h * 43u + (uint)v;
            }
            return unchecked((int)h);
        }
    }
}
