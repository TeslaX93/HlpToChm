using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;

namespace HlpToChm
{
    /// <summary>
    /// Decodes WinHelp |bmXX containers (MRB / SHG) into web-usable images.
    /// Container: "lP"/"lp", u16 pictureCount, u32 offsets[count].
    /// Each picture: u8 type (6 = DIB), u8 packing, then compressed numbers
    /// xdpi, ydpi, planes, bitCount, width, height, colorsUsed, colorsImportant,
    /// compressedSize, hotspotSize, then u32 bitsOffset, u32 hotspotOffset,
    /// then the palette (colorsUsed RGBQUADs), then the packed bits at bitsOffset.
    /// Packing: 0 = none, 1 = RLE, 2 = LZ77, 3 = LZ77 then RLE.
    /// </summary>
    public static class Pics
    {
        public class Picture
        {
            public int Width, Height, Bits;
            public byte[] Data;          // ready-to-serve file bytes
            public string Extension;     // "png" or "bmp"
        }

        static ushort U16(byte[] b, int o) { return (ushort)(b[o] | (b[o + 1] << 8)); }
        static int I32(byte[] b, int o)
        {
            return b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);
        }

        static int CLong(byte[] b, ref int p)
        {
            if ((b[p] & 1) != 0) { int v = (int)((uint)I32(b, p) >> 1); p += 4; return v; }
            int w = U16(b, p) >> 1; p += 2; return w;
        }
        static int CWord(byte[] b, ref int p)
        {
            if ((b[p] & 1) != 0) { int v = U16(b, p) >> 1; p += 2; return v; }
            int w = b[p] >> 1; p += 1; return w;
        }

        /// <summary>RLE used by WinHelp: high bit set = copy n literal bytes, else repeat one byte n times.</summary>
        static byte[] Rle(byte[] d)
        {
            var o = new List<byte>(d.Length * 3);
            int i = 0;
            while (i < d.Length)
            {
                int b = d[i++];
                if ((b & 0x80) != 0)
                {
                    int n = b & 0x7F;
                    for (int q = 0; q < n && i < d.Length; q++) o.Add(d[i++]);
                }
                else
                {
                    if (i >= d.Length) break;
                    byte v = d[i++];
                    for (int q = 0; q < b; q++) o.Add(v);
                }
            }
            return o.ToArray();
        }

        class Raw
        {
            public int Type, Pack, Bits, Width, Height, ColorsUsed, CompressedSize;
            public int PaletteAt, BitsAt;
        }

        static List<Raw> Parse(byte[] d)
        {
            var res = new List<Raw>();
            if (d == null || d.Length < 8 || d[0] != 0x6C) return res;
            int n = U16(d, 2);
            if (n < 1 || n > 32) return res;
            if (4 + 4 * n > d.Length) return res;
            for (int i = 0; i < n; i++)
            {
                int o = I32(d, 4 + 4 * i);
                if (o < 0 || o + 2 > d.Length) continue;
                var r = new Raw { Type = d[o], Pack = d[o + 1] };
                int p = o + 2;
                try
                {
                    CLong(d, ref p); CLong(d, ref p);          // xdpi, ydpi
                    CWord(d, ref p);                           // planes
                    r.Bits = CWord(d, ref p);
                    r.Width = CLong(d, ref p);
                    r.Height = CLong(d, ref p);
                    r.ColorsUsed = CLong(d, ref p);
                    CLong(d, ref p);                           // colorsImportant
                    r.CompressedSize = CLong(d, ref p);
                    CLong(d, ref p);                           // hotspotSize
                    int bitsOff = I32(d, p); p += 4;
                    I32(d, p); p += 4;                         // hotspot offset
                    r.PaletteAt = p;
                    r.BitsAt = o + bitsOff;
                }
                catch (Exception) { continue; }
                if (r.Width <= 0 || r.Height <= 0 || r.Width > 20000 || r.Height > 20000) continue;
                if (r.Bits != 1 && r.Bits != 4 && r.Bits != 8 && r.Bits != 16
                    && r.Bits != 24 && r.Bits != 32) continue;
                if (r.CompressedSize < 0 || r.BitsAt < 0 || r.BitsAt > d.Length) continue;
                res.Add(r);
            }
            return res;
        }

        /// <summary>Decodes the best picture in a |bmXX container, or null.</summary>
        public static Picture Decode(byte[] container)
        {
            var cands = Parse(container);
            if (cands.Count == 0) return null;
            Raw best = null;
            foreach (var c in cands)
                if (c.Type == 6 && (best == null || (long)c.Width * c.Height > (long)best.Width * best.Height))
                    best = c;
            if (best == null) return null;

            int avail = Math.Min(best.CompressedSize, container.Length - best.BitsAt);
            if (avail <= 0) return null;
            var packed = new byte[avail];
            Array.Copy(container, best.BitsAt, packed, 0, avail);

            byte[] bits;
            try
            {
                switch (best.Pack)
                {
                    case 0: bits = packed; break;
                    case 1: bits = Rle(packed); break;
                    case 2: bits = HlpFile.Lz77(packed, 0, packed.Length); break;
                    case 3: bits = Rle(HlpFile.Lz77(packed, 0, packed.Length)); break;
                    default: return null;
                }
            }
            catch (Exception) { return null; }

            int stride = ((best.Width * best.Bits + 31) / 32) * 4;
            int need = stride * best.Height;
            if (bits.Length < need)
            {
                // tolerate a short tail rather than dropping the picture
                if (bits.Length < stride) return null;
                var padded = new byte[need];
                Array.Copy(bits, padded, bits.Length);
                bits = padded;
            }

            int palCount = best.ColorsUsed;
            if (best.Bits > 8) palCount = 0;
            if (palCount < 0 || palCount > 256) palCount = (best.Bits <= 8) ? (1 << best.Bits) : 0;
            int palBytes = palCount * 4;
            if (best.PaletteAt + palBytes > container.Length) palBytes = 0;

            var bmp = BuildBmp(best, container, palCount, palBytes, bits, need, stride);

            var pic = new Picture
            {
                Width = best.Width, Height = best.Height, Bits = best.Bits,
                Data = bmp, Extension = "bmp"
            };
            var png = ToPng(bmp);
            if (png != null) { pic.Data = png; pic.Extension = "png"; }
            return pic;
        }

        static byte[] BuildBmp(Raw r, byte[] container, int palCount, int palBytes,
                               byte[] bits, int need, int stride)
        {
            int offBits = 14 + 40 + palBytes;
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write((byte)'B'); w.Write((byte)'M');
            w.Write((uint)(offBits + need));
            w.Write((ushort)0); w.Write((ushort)0);
            w.Write((uint)offBits);
            w.Write((uint)40);
            w.Write((int)r.Width);
            w.Write((int)r.Height);        // positive: bottom-up, as DIBs are stored
            w.Write((ushort)1);
            w.Write((ushort)r.Bits);
            w.Write((uint)0);              // BI_RGB
            w.Write((uint)need);
            w.Write((int)0); w.Write((int)0);
            w.Write((uint)palCount);
            w.Write((uint)0);
            if (palBytes > 0) w.Write(container, r.PaletteAt, palBytes);
            w.Write(bits, 0, need);
            return ms.ToArray();
        }

        static byte[] ToPng(byte[] bmpBytes)
        {
            try
            {
                using (var inp = new MemoryStream(bmpBytes))
                using (var img = Image.FromStream(inp))
                using (var outp = new MemoryStream())
                {
                    img.Save(outp, ImageFormat.Png);
                    return outp.ToArray();
                }
            }
            catch (Exception) { return null; }
        }
    }
}
