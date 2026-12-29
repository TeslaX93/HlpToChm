using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace HlpToChm
{
    public class MainForm : Form
    {
        ListBox list;
        TextBox logBox;
        Button btnAdd, btnGo, btnOut;
        Label lblOut, lblDrop;
        ProgressBar bar;
        string outDir = null;
        readonly List<string> inputs = new List<string>();

        const string DropIdle = "Drop .hlp files here  —  or click “Add files…”";

        public MainForm()
        {
            Text = "HLP → CHM";
            Width = 720; Height = 520;
            MinimumSize = new Size(560, 420);
            StartPosition = FormStartPosition.CenterScreen;
            Font = new Font("Segoe UI", 9f);
            AllowDrop = true;
            DragEnter += OnDragEnter;
            DragDrop += OnDragDrop;

            lblDrop = new Label
            {
                Text = DropIdle,
                Dock = DockStyle.Top, Height = 46, TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.FromArgb(235, 241, 248),
                BorderStyle = BorderStyle.FixedSingle
            };
            Controls.Add(lblDrop);

            var top = new Panel { Dock = DockStyle.Top, Height = 38 };
            btnAdd = new Button { Text = "Add files…", Left = 8, Top = 6, Width = 110 };
            btnAdd.Click += (s, e) => PickFiles();
            btnOut = new Button { Text = "Output folder…", Left = 124, Top = 6, Width = 130 };
            btnOut.Click += (s, e) => PickOut();
            lblOut = new Label
            {
                Left = 262, Top = 10, Width = 420, Height = 20,
                Text = "Saving next to the source files", ForeColor = Color.DimGray
            };
            top.Controls.Add(btnAdd); top.Controls.Add(btnOut); top.Controls.Add(lblOut);
            Controls.Add(top);

            list = new ListBox { Dock = DockStyle.Top, Height = 120, AllowDrop = true };
            list.DragEnter += OnDragEnter; list.DragDrop += OnDragDrop;
            list.KeyDown += (s, e) =>
            {
                if (e.KeyCode == Keys.Delete && list.SelectedIndex >= 0)
                {
                    inputs.RemoveAt(list.SelectedIndex);
                    RefreshList();
                }
            };
            Controls.Add(list);

            var mid = new Panel { Dock = DockStyle.Top, Height = 44 };
            btnGo = new Button
            {
                Text = "Convert", Left = 8, Top = 6, Width = 140, Height = 30,
                Enabled = false
            };
            btnGo.Click += (s, e) => Run();
            bar = new ProgressBar { Left = 158, Top = 11, Width = 520, Height = 20, Visible = false };
            mid.Controls.Add(btnGo); mid.Controls.Add(bar);
            Controls.Add(mid);

            logBox = new TextBox
            {
                Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
                ScrollBars = ScrollBars.Vertical, BackColor = Color.White,
                Font = new Font("Consolas", 8.5f)
            };
            Controls.Add(logBox);

            // keep stacking order sane
            Controls.SetChildIndex(logBox, 0);
            Controls.SetChildIndex(mid, 1);
            Controls.SetChildIndex(list, 2);
            Controls.SetChildIndex(top, 3);
            Controls.SetChildIndex(lblDrop, 4);
        }

        void OnDragEnter(object s, DragEventArgs e)
        {
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        void OnDragDrop(object s, DragEventArgs e)
        {
            var paths = (string[])e.Data.GetData(DataFormats.FileDrop);
            foreach (var p in paths)
            {
                if (Directory.Exists(p))
                {
                    foreach (var f in Directory.GetFiles(p, "*.hlp", SearchOption.TopDirectoryOnly)) Add(f);
                }
                else Add(p);
            }
            RefreshList();
        }

        void Add(string p)
        {
            if (!File.Exists(p)) return;
            if (!p.EndsWith(".hlp", StringComparison.OrdinalIgnoreCase)) return;
            foreach (var q in inputs) if (string.Equals(q, p, StringComparison.OrdinalIgnoreCase)) return;
            inputs.Add(p);
        }

        void PickFiles()
        {
            using (var d = new OpenFileDialog())
            {
                d.Filter = "WinHelp files (*.hlp)|*.hlp|All files (*.*)|*.*";
                d.Multiselect = true;
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    foreach (var f in d.FileNames) Add(f);
                    RefreshList();
                }
            }
        }

        void PickOut()
        {
            using (var d = new FolderBrowserDialog())
            {
                d.Description = "Where should the .chm files go?";
                if (d.ShowDialog(this) == DialogResult.OK)
                {
                    outDir = d.SelectedPath;
                    lblOut.Text = "Saving to: " + outDir;
                }
            }
        }

        void RefreshList()
        {
            list.Items.Clear();
            foreach (var p in inputs) list.Items.Add(p);
            btnGo.Enabled = inputs.Count > 0;
            lblDrop.Text = inputs.Count == 0
                ? DropIdle
                : inputs.Count + " file(s) queued  —  press Delete to remove the selected one";
        }

        void Log(string s)
        {
            logBox.AppendText(s + Environment.NewLine);
            logBox.SelectionStart = logBox.TextLength;
            logBox.ScrollToCaret();
            Application.DoEvents();
        }

        void Run()
        {
            btnGo.Enabled = false; btnAdd.Enabled = false; btnOut.Enabled = false;
            bar.Visible = true; bar.Minimum = 0; bar.Maximum = inputs.Count; bar.Value = 0;
            logBox.Clear();
            int ok = 0, fail = 0;
            string lastChm = null;
            foreach (var src in inputs)
            {
                try
                {
                    string dir = outDir ?? Path.GetDirectoryName(src);
                    string dst = Path.Combine(dir, Path.GetFileNameWithoutExtension(src) + ".chm");
                    var r = Converter.Convert(src, dst, Log);
                    Log(string.Format(
                        "  OK: {0} topics, {1} paragraphs, {2} links, {3} images, {4} index entries",
                        r.Topics, r.Paragraphs, r.Links, r.Images, r.IndexEntries));
                    if (r.UnreliableParagraphs > 0)
                        Log("  note: " + r.UnreliableParagraphs +
                            " paragraphs without reliable formatting (text kept)");
                    Log("");
                    lastChm = dst; ok++;
                }
                catch (Exception ex)
                {
                    Log("  ERROR: " + ex.Message);
                    Log("");
                    fail++;
                }
                bar.Value = Math.Min(bar.Maximum, bar.Value + 1);
            }
            Log(string.Format("Done: {0} succeeded, {1} failed.", ok, fail));
            btnGo.Enabled = true; btnAdd.Enabled = true; btnOut.Enabled = true;
            bar.Visible = false;

            if (ok > 0 && lastChm != null)
            {
                var ans = MessageBox.Show(this,
                    "Converted " + ok + " file(s).\n\nOpen the result now?",
                    "HLP → CHM", MessageBoxButtons.YesNo, MessageBoxIcon.Information);
                if (ans == DialogResult.Yes)
                {
                    try { System.Diagnostics.Process.Start(lastChm); }
                    catch (Exception ex) { MessageBox.Show(this, ex.Message); }
                }
            }
        }

        [STAThread]
        public static int Main(string[] args)
        {
            var files = new List<string>();
            foreach (var a in args) if (!a.StartsWith("-")) files.Add(a);

            if (files.Count > 0)
            {
                // batch mode: no window, log next to each output
                int bad = 0;
                foreach (var src in files)
                {
                    string dst = Path.ChangeExtension(src, ".chm");
                    var sb = new StringBuilder();
                    try
                    {
                        var r = Converter.Convert(src, dst, s => { sb.AppendLine(s); Console.WriteLine(s); });
                        string line = string.Format(
                            "OK topics={0} paragraphs={1} links={2} images={3} imgrefs={4} " +
                            "index={5} unreliable={6} toc={7}",
                            r.Topics, r.Paragraphs, r.Links, r.Images, r.ImageRefs,
                            r.IndexEntries, r.UnreliableParagraphs, r.TocFromCnt ? "cnt" : "titles");
                        sb.AppendLine(line); Console.WriteLine(line);
                    }
                    catch (Exception ex)
                    {
                        sb.AppendLine("ERROR " + ex.Message);
                        Console.WriteLine("ERROR " + ex.Message);
                        bad++;
                    }
                    try { File.WriteAllText(Path.ChangeExtension(dst, ".log"), sb.ToString()); }
                    catch (Exception) { }
                }
                return bad == 0 ? 0 : 1;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }
    }
}
