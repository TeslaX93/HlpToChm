using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace HlpToChm
{
    public class ConvertResult
    {
        public string ChmPath;
        public int Topics, Paragraphs, Links, IndexEntries, Images, ImageRefs;
        public int UnreliableParagraphs;
        public bool TocFromCnt;
        public string Title;
    }

    public static class Converter
    {
        public static ConvertResult Convert(string hlpPath, string chmPath, Action<string> log)
        {
            if (log == null) log = s => { };
            log("Reading " + Path.GetFileName(hlpPath) + " ...");
            var hlp = new HlpFile(hlpPath);
            log(string.Format("  HC version {0}.{1}, compression: {2}, encoding: {3}",
                hlp.Major, hlp.Minor, hlp.Lz ? "LZ77" : "none", hlp.Enc.WebName));
            log(string.Format("  topics: {0}", hlp.Topics.Count));
            if (hlp.Topics.Count == 0)
                throw new HlpException("No topics found in the HLP file.");

            string title = hlp.Title;
            if (string.IsNullOrEmpty(title))
                title = Path.GetFileNameWithoutExtension(hlpPath);

            // Topics that would render as a blank page get no file at all, so they
            // cannot show up in the contents as an empty entry.
            int skipped = 0;
            foreach (var t in hlp.Topics)
            {
                if (HlpFile.HasContent(t))
                    t.FileName = string.Format("t{0:0000}.htm", t.Index + 1);
                else { t.FileName = null; skipped++; }
            }
            if (skipped > 0) log("  blank topics skipped: " + skipped);
            bool anyContent = false;
            foreach (var t in hlp.Topics) if (t.FileName != null) { anyContent = true; break; }
            if (!anyContent)
                throw new HlpException("Every topic is blank - there is nothing to write.");

            var files = new List<KeyValuePair<string, byte[]>>();

            // Images first, so the topic HTML can reference them with real dimensions.
            var images = new Dictionary<int, ImgInfo>();
            int imgFailed = 0;
            foreach (int bn in hlp.UsedBitmaps)
            {
                byte[] raw = hlp.GetBitmap(bn);
                if (raw == null) { imgFailed++; continue; }
                var pic = Pics.Decode(raw);
                if (pic == null) { imgFailed++; continue; }
                string nm = "bm" + bn + "." + pic.Extension;
                images[bn] = new ImgInfo { Name = nm, W = pic.Width, H = pic.Height };
                files.Add(new KeyValuePair<string, byte[]>("/" + nm, pic.Data));
            }
            if (hlp.UsedBitmaps.Count > 0)
                log(string.Format("  images: {0} of {1}{2}", images.Count, hlp.UsedBitmaps.Count,
                    imgFailed > 0 ? " (" + imgFailed + " unreadable)" : ""));

            int nPara = 0, nLinks = 0, nImgRefs = 0, nTopics = 0;
            foreach (var t in hlp.Topics)
            {
                if (t.FileName == null) continue;
                nTopics++;
                int lk, im;
                string html = BuildTopicHtml(hlp, t, title, images, out lk, out im);
                nLinks += lk; nImgRefs += im;
                nPara += t.Paragraphs.Count;
                files.Add(new KeyValuePair<string, byte[]>("/" + t.FileName,
                    Encoding.UTF8.GetBytes(html)));
            }

            // ---- table of contents ----
            bool fromCnt;
            string hhc = BuildToc(hlp, hlpPath, title, out fromCnt);
            files.Add(new KeyValuePair<string, byte[]>("/toc.hhc", Encoding.UTF8.GetBytes(hhc)));
            log(fromCnt ? "  contents: from the .cnt file (hierarchical)"
                        : "  contents: from topic titles");

            // ---- keyword index ----
            int nIdx;
            string hhk = BuildIndex(hlp, out nIdx);
            if (nIdx > 0)
            {
                files.Add(new KeyValuePair<string, byte[]>("/index.hhk", Encoding.UTF8.GetBytes(hhk)));
                log("  index: " + nIdx + " entries");
            }

            files.Add(new KeyValuePair<string, byte[]>("/hlp2chm.css",
                Encoding.UTF8.GetBytes(BuildCss(hlp))));

            string dir = Path.GetDirectoryName(chmPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);

            string first = null;
            foreach (var t in hlp.Topics) if (t.FileName != null) { first = t.FileName; break; }
            ChmWriter.Write(chmPath, files, "/" + first, title,
                            "toc.hhc", nIdx > 0 ? "index.hhk" : null, hlp.Lcid);
            log("Wrote " + Path.GetFileName(chmPath) + " (" +
                new FileInfo(chmPath).Length.ToString("N0", CultureInfo.InvariantCulture) + " B)");

            return new ConvertResult
            {
                ChmPath = chmPath, Topics = nTopics, Paragraphs = nPara,
                Links = nLinks, IndexEntries = nIdx,
                Images = images.Count, ImageRefs = nImgRefs,
                UnreliableParagraphs = hlp.UnreliableParagraphs,
                TocFromCnt = fromCnt, Title = title
            };
        }

        static string Esc(string s)
        {
            var sb = new StringBuilder(s.Length + 16);
            foreach (char c in s)
            {
                if (c == '&') sb.Append("&amp;");
                else if (c == '<') sb.Append("&lt;");
                else if (c == '>') sb.Append("&gt;");
                else if (c == '"') sb.Append("&quot;");
                else if (c == '\r') { }
                else if (c == '\n') sb.Append("<br>");
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static string BuildCss(HlpFile hlp)
        {
            var sb = new StringBuilder();
            sb.AppendLine("body{font-family:Verdana,Tahoma,sans-serif;font-size:10pt;margin:12px;color:#000;background:#fff}");
            sb.AppendLine("p{margin:0 0 0.6em 0}");
            sb.AppendLine("a{color:#006600}");
            sb.AppendLine("img{border:0;vertical-align:middle;max-width:100%}");
            sb.AppendLine("img.iml{float:left;margin:0 8px 4px 0}");
            sb.AppendLine("img.imr{float:right;margin:0 0 4px 8px}");
            for (int i = 0; i < hlp.Fonts.Count; i++)
            {
                var f = hlp.Fonts[i];
                var st = new StringBuilder();
                if (f.Bold) st.Append("font-weight:bold;");
                if (f.Italic) st.Append("font-style:italic;");
                if (f.Underline || f.StrikeOut)
                {
                    st.Append("text-decoration:");
                    if (f.Underline) st.Append("underline ");
                    if (f.StrikeOut) st.Append("line-through");
                    st.Append(";");
                }
                if (f.HalfPoints > 0 && f.HalfPoints != 20)
                    st.Append("font-size:" + (f.HalfPoints / 2.0).ToString("0.#", CultureInfo.InvariantCulture) + "pt;");
                if (f.Rgb != 0)
                    st.Append("color:#" + f.Rgb.ToString("x6") + ";");
                if (!string.IsNullOrEmpty(f.Face))
                {
                    string fam = f.Face.Replace("\"", "");
                    if (fam.IndexOf("Symbol", StringComparison.OrdinalIgnoreCase) < 0)
                        st.Append("font-family:'" + fam + "',Verdana,sans-serif;");
                }
                if (st.Length > 0) sb.AppendLine(".f" + i + "{" + st + "}");
            }
            return sb.ToString();
        }

        class ImgInfo { public string Name; public int W, H; }

        /// <summary>File name a jump should point at, or null when the target is a blank topic.</summary>
        static string FileFor(HlpFile hlp, int topicOffset)
        {
            int ti = hlp.TopicIndexForOffset(topicOffset);
            if (ti < 0 || ti >= hlp.Topics.Count) return null;
            return hlp.Topics[ti].FileName;
        }

        static string BuildTopicHtml(HlpFile hlp, Topic t, string bookTitle,
                                     Dictionary<int, ImgInfo> images,
                                     out int nLinks, out int nImgRefs)
        {
            nLinks = 0; nImgRefs = 0;
            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE html>");
            sb.AppendLine("<html><head>");
            sb.AppendLine("<meta http-equiv=\"Content-Type\" content=\"text/html; charset=utf-8\">");
            sb.AppendLine("<title>" + Esc(t.Title) + "</title>");
            sb.AppendLine("<link rel=\"stylesheet\" type=\"text/css\" href=\"hlp2chm.css\">");
            sb.AppendLine("</head><body>");

            bool open = false;
            foreach (var p in t.Paragraphs)
            {
                if (!open) { sb.Append("<p>"); open = true; }
                foreach (var r in p.Runs)
                {
                    if (r.IsParaEnd)
                    {
                        if (open) { sb.AppendLine("</p>"); open = false; }
                        continue;
                    }
                    if (r.IsBreak) { sb.Append("<br>"); continue; }
                    if (r.ImageNumber >= 0)
                    {
                        ImgInfo ii;
                        if (!images.TryGetValue(r.ImageNumber, out ii)) continue;
                        if (!open) { sb.Append("<p>"); open = true; }
                        string cls = r.ImageAlign == 1 ? " class=\"iml\""
                                   : r.ImageAlign == 2 ? " class=\"imr\"" : "";
                        string img = "<img src=\"" + ii.Name + "\" width=\"" + ii.W +
                                     "\" height=\"" + ii.H + "\" alt=\"\"" + cls + ">";
                        if (r.LinkTopicOffset >= 0)
                        {
                            string tgt = FileFor(hlp, r.LinkTopicOffset);
                            if (tgt != null)
                            {
                                img = "<a href=\"" + tgt + "\">" + img + "</a>";
                                nLinks++;
                            }
                        }
                        sb.Append(img);
                        nImgRefs++;
                        continue;
                    }
                    if (r.Text == null || r.Text.Length == 0) continue;
                    if (!open) { sb.Append("<p>"); open = true; }
                    string body = Esc(r.Text);
                    bool styled = r.Font >= 0 && r.Font < hlp.Fonts.Count;
                    if (styled) body = "<span class=\"f" + r.Font + "\">" + body + "</span>";
                    if (r.LinkTopicOffset >= 0)
                    {
                        string tgt = FileFor(hlp, r.LinkTopicOffset);
                        if (tgt != null)
                        {
                            body = "<a href=\"" + tgt + "\">" + body + "</a>";
                            nLinks++;
                        }
                    }
                    sb.Append(body);
                }
                if (open) { sb.AppendLine("</p>"); open = false; }
            }
            if (open) sb.AppendLine("</p>");
            sb.AppendLine("</body></html>");
            return sb.ToString();
        }

        // ---------- TOC ----------
        class TocNode
        {
            public string Name;
            public string Local;
            public List<TocNode> Children = new List<TocNode>();
        }

        static string BuildToc(HlpFile hlp, string hlpPath, string title, out bool fromCnt)
        {
            fromCnt = false;
            List<TocNode> roots = null;
            string cnt = Path.ChangeExtension(hlpPath, ".cnt");
            if (File.Exists(cnt))
            {
                try
                {
                    roots = ParseCnt(hlp, cnt);
                    if (roots != null && CountPages(roots) >= 2) fromCnt = true;
                    else roots = null;
                }
                catch (Exception) { roots = null; }
            }
            if (roots == null)
            {
                roots = new List<TocNode>();
                foreach (var t in hlp.Topics)
                    if (t.FileName != null)
                        roots.Add(new TocNode { Name = t.Title, Local = t.FileName });
            }

            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE HTML PUBLIC \"-//IETF//DTD HTML//EN\">");
            sb.AppendLine("<HTML><HEAD>");
            sb.AppendLine("<meta name=\"GENERATOR\" content=\"HLP2CHM\">");
            sb.AppendLine("<!-- Sitemap 1.0 -->");
            sb.AppendLine("</HEAD><BODY>");
            sb.AppendLine("<OBJECT type=\"text/site properties\">");
            sb.AppendLine("<param name=\"ImageType\" value=\"Folder\">");
            sb.AppendLine("</OBJECT>");
            WriteNodes(sb, roots, 0);
            sb.AppendLine("</BODY></HTML>");
            return sb.ToString();
        }

        static int CountPages(List<TocNode> nodes)
        {
            int n = 0;
            foreach (var x in nodes) { if (x.Local != null) n++; n += CountPages(x.Children); }
            return n;
        }

        static void WriteNodes(StringBuilder sb, List<TocNode> nodes, int depth)
        {
            string pad = new string(' ', depth * 2);
            sb.AppendLine(pad + "<UL>");
            foreach (var n in nodes)
            {
                sb.AppendLine(pad + "  <LI><OBJECT type=\"text/sitemap\">");
                sb.AppendLine(pad + "    <param name=\"Name\" value=\"" + EscAttr(n.Name) + "\">");
                if (n.Local != null)
                    sb.AppendLine(pad + "    <param name=\"Local\" value=\"" + n.Local + "\">");
                sb.AppendLine(pad + "  </OBJECT>");
                if (n.Children.Count > 0) WriteNodes(sb, n.Children, depth + 1);
            }
            sb.AppendLine(pad + "</UL>");
        }

        static string EscAttr(string s)
        {
            if (s == null) return "";
            return s.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
        }

        static List<TocNode> ParseCnt(HlpFile hlp, string cntPath)
        {
            var lines = File.ReadAllLines(cntPath, hlp.Enc);
            var roots = new List<TocNode>();
            var stack = new List<TocNode>();
            int resolved = 0, withContext = 0;
            foreach (var raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == ':' || line[0] == ';') continue;
                int sp = line.IndexOf(' ');
                if (sp <= 0) continue;
                int level;
                if (!int.TryParse(line.Substring(0, sp), out level)) continue;
                if (level < 1) level = 1;
                string rest = line.Substring(sp + 1).Trim();
                string name = rest, ctx = null;
                int eq = rest.IndexOf('=');
                if (eq >= 0)
                {
                    name = rest.Substring(0, eq).Trim();
                    ctx = rest.Substring(eq + 1).Trim();
                    int at = ctx.IndexOf('@'); if (at >= 0) ctx = ctx.Substring(0, at);
                    int gt = ctx.IndexOf('>'); if (gt >= 0) ctx = ctx.Substring(0, gt);
                    ctx = ctx.Trim();
                }
                var node = new TocNode { Name = name };
                if (!string.IsNullOrEmpty(ctx))
                {
                    withContext++;
                    int h = HlpFile.ContextHash(ctx);
                    int to;
                    if (hlp.ContextHashToOffset.TryGetValue(h, out to))
                    {
                        int ti = hlp.TopicIndexForOffset(to);
                        if (ti >= 0 && hlp.Topics[ti].FileName != null)
                        { node.Local = hlp.Topics[ti].FileName; resolved++; }
                    }
                }
                while (stack.Count >= level) stack.RemoveAt(stack.Count - 1);
                if (stack.Count == 0) roots.Add(node);
                else stack[stack.Count - 1].Children.Add(node);
                stack.Add(node);
            }
            // Only trust the .cnt tree when most of its pages actually resolved to topics,
            // otherwise the flat title-based list is the safer choice.
            if (withContext == 0 || resolved * 10 < withContext * 6) return null;
            return roots;
        }

        // ---------- index ----------
        static string BuildIndex(HlpFile hlp, out int count)
        {
            count = 0;
            if (hlp.Keywords.Count == 0) return null;
            var keys = new List<string>(hlp.Keywords.Keys);
            keys.Sort(StringComparer.CurrentCultureIgnoreCase);
            var sb = new StringBuilder();
            sb.AppendLine("<!DOCTYPE HTML PUBLIC \"-//IETF//DTD HTML//EN\">");
            sb.AppendLine("<HTML><HEAD>");
            sb.AppendLine("<meta name=\"GENERATOR\" content=\"HLP2CHM\">");
            sb.AppendLine("<!-- Sitemap 1.0 -->");
            sb.AppendLine("</HEAD><BODY>");
            sb.AppendLine("<UL>");
            foreach (var k in keys)
            {
                var targets = new List<string>();
                foreach (int to in hlp.Keywords[k])
                {
                    string fn = FileFor(hlp, to);
                    if (fn != null && !targets.Contains(fn)) targets.Add(fn);
                }
                if (targets.Count == 0) continue;
                sb.AppendLine("  <LI><OBJECT type=\"text/sitemap\">");
                sb.AppendLine("    <param name=\"Name\" value=\"" + EscAttr(k) + "\">");
                foreach (var f in targets)
                    sb.AppendLine("    <param name=\"Local\" value=\"" + f + "\">");
                sb.AppendLine("  </OBJECT>");
                count++;
            }
            sb.AppendLine("</UL>");
            sb.AppendLine("</BODY></HTML>");
            return sb.ToString();
        }
    }
}
