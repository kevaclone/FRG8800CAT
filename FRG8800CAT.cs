// FRG-8800 CAT Controller. Builds with the C# compiler included in Windows (.NET Framework 4.x).
// Keep to C# 5 syntax: that compiler supports nothing newer.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace Frg8800Cat
{
    // ---------------------------------------------------------------- colours (edit here)
    static class Theme
    {
        public static readonly Color Case = Color.FromArgb(52, 52, 50);
        public static readonly Color Panel = Color.FromArgb(38, 38, 37);
        public static readonly Color Key = Color.FromArgb(78, 78, 75);
        public static readonly Color KeyHover = Color.FromArgb(98, 98, 94);
        public static readonly Color Silver = Color.FromArgb(206, 204, 196);
        public static readonly Color Accent = Color.FromArgb(214, 122, 40);
        public static readonly Color Lcd = Color.FromArgb(232, 164, 62);
        public static readonly Color LcdInk = Color.FromArgb(34, 22, 8);
        public static readonly Color LcdGhost = Color.FromArgb(214, 148, 52);

        public static Button MakeButton(string text, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text;
            b.SetBounds(x, y, w, h);
            Style(b, Key, Silver);
            return b;
        }

        public static void Style(Button b, Color back, Color fore)
        {
            b.FlatStyle = FlatStyle.Flat;
            b.FlatAppearance.BorderColor = Color.FromArgb(20, 20, 20);
            b.FlatAppearance.MouseOverBackColor = back == Key ? KeyHover : ControlPaint.Light(back, 0.2f);
            b.BackColor = back;
            b.ForeColor = fore;
            b.Font = new Font("Segoe UI", 9f, FontStyle.Bold);
            b.UseVisualStyleBackColor = false;
        }

        public static void Setup(Form f, int w, int h)
        {
            f.AutoScaleMode = AutoScaleMode.None;   // scaled once by Finish()
            f.ClientSize = new Size(w, h);
            f.BackColor = Case;
            f.ForeColor = Silver;
            f.Font = new Font("Segoe UI", 9f);
        }
    }

    static class Dpi
    {
        public static readonly float Factor = Read();

        static float Read()
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) return g.DpiX / 96f;
        }

        public static int S(int value) { return (int)Math.Round(value * Factor); }

        // Call after all controls have been added at their 96 DPI positions.
        public static void Finish(Form f)
        {
            f.ResumeLayout(false);
            f.PerformLayout();
            if (Factor != 1f) f.Scale(new SizeF(Factor, Factor));
        }

        public static Label Caption(Control parent, string text, int x, int y)
        {
            Label l = new Label();
            l.Text = text;
            l.AutoSize = true;
            l.Location = new Point(x, y);
            parent.Controls.Add(l);
            l.SendToBack();
            return l;
        }
    }

    // ---------------------------------------------------------------- radio protocol
    static class Cat
    {
        public const int MinHz = 150000;
        public const int MaxHz = 29999975;

        public static readonly string[] ModeNames = { "AM", "AM-N", "LSB", "USB", "CW", "CW-N", "FM", "FM-N" };
        static readonly byte[] ModeCodes = { 0x00, 0x08, 0x01, 0x02, 0x03, 0x0B, 0x04, 0x0C };

        public static int ModeIndex(string name)
        {
            for (int i = 0; i < ModeNames.Length; i++)
                if (string.Equals(ModeNames[i], (name ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) return i;
            return -1;
        }

        public static int Snap(long hz)
        {
            long v = (hz + 12) / 25 * 25;
            if (v < MinHz) v = MinHz;
            if (v > MaxHz) v = MaxHz;
            return (int)v;
        }

        static byte Bcd(int twoDigits) { return (byte)(((twoDigits / 10) << 4) | (twoDigits % 10)); }

        // Byte 1: 100 Hz digit + 25 Hz flag (1,2,4,8). Bytes 2-4: BCD, low digits first. Byte 5: 01.
        public static byte[] Frequency(int hz)
        {
            int quarter = (hz % 100) / 25;
            byte first = (byte)((((hz / 100) % 10) << 4) | (1 << quarter));
            return new byte[] { first, Bcd((hz / 1000) % 100), Bcd((hz / 100000) % 100), Bcd((hz / 10000000) % 100), 0x01 };
        }

        public static byte[] Mode(int index) { return new byte[] { 0, 0, 0, ModeCodes[index], 0x80 }; }
        public static byte[] CatOn() { return new byte[] { 0, 0, 0, 0x00, 0x00 }; }
        public static byte[] CatOff() { return new byte[] { 0, 0, 0, 0x80, 0x00 }; }
        public static byte[] PowerOn() { return new byte[] { 0, 0, 0, 0xFE, 0x80 }; }
        public static byte[] PowerOff() { return new byte[] { 0, 0, 0, 0xFF, 0x80 }; }
    }

    // Sends on a background thread so the window never stalls. While tuning fast,
    // an unsent frequency is replaced by the newer one.
    class Link
    {
        class Item { public string Kind; public byte[] Data; }

        SerialPort port;
        Thread worker;
        readonly List<Item> queue = new List<Item>();
        readonly object gate = new object();
        volatile bool stopping;
        public int ByteDelayMs = 5;
        public volatile string LastSent = "";
        public event Action<string> Failed;

        public bool IsOpen { get { return port != null; } }

        public void Open(string name, bool dtr, bool rts)
        {
            Close();
            SerialPort p = new SerialPort(name, 4800, Parity.None, 8, StopBits.Two);
            p.Handshake = Handshake.None;
            p.WriteTimeout = 1000;
            p.DtrEnable = dtr;
            p.RtsEnable = rts;
            p.Open();
            port = p;
            stopping = false;
            lock (gate) queue.Clear();
            worker = new Thread(Run);
            worker.IsBackground = true;
            worker.Start();
        }

        public void Send(string kind, byte[] data)
        {
            if (port == null) return;
            lock (gate)
            {
                if (kind == "freq" || kind == "mode") queue.RemoveAll(delegate(Item i) { return i.Kind == kind; });
                Item item = new Item();
                item.Kind = kind;
                item.Data = data;
                queue.Add(item);
                Monitor.Pulse(gate);
            }
        }

        void Run()
        {
            SerialPort p = port;
            while (true)
            {
                Item item;
                lock (gate)
                {
                    while (queue.Count == 0 && !stopping) Monitor.Wait(gate);
                    if (queue.Count == 0) return;   // stopping, and everything has been sent
                    item = queue[0];
                    queue.RemoveAt(0);
                }
                try
                {
                    for (int i = 0; i < 5; i++)
                    {
                        p.Write(item.Data, i, 1);
                        if (ByteDelayMs > 0) Thread.Sleep(ByteDelayMs);
                    }
                    LastSent = BitConverter.ToString(item.Data).Replace('-', ' ');
                    Thread.Sleep(70);
                }
                catch (Exception ex)
                {
                    lock (gate) queue.Clear();
                    if (Failed != null) Failed(ex.Message);
                    return;
                }
            }
        }

        public void Close()
        {
            if (port == null) return;
            lock (gate) { stopping = true; Monitor.Pulse(gate); }
            if (worker != null) worker.Join(1500);
            try { port.Close(); }
            catch (IOException) { }               // USB adapter already unplugged
            catch (UnauthorizedAccessException) { }
            port = null;
        }
    }

    // ---------------------------------------------------------------- storage
    class Memory
    {
        public int Hz;
        public string Mode = "USB", Group = "", Callsign = "", Location = "", Description = "";
        public Memory Copy() { return (Memory)MemberwiseClone(); }
    }

    static class Store
    {
        public static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FRG8800CAT");
        public static string MemoryFile { get { return Path.Combine(Folder, "memories.csv"); } }
        static string SettingsFile { get { return Path.Combine(Folder, "settings.txt"); } }
        const string Header = "Frequency_kHz,Mode,Group,Callsign,Location,Description";

        static List<string[]> ParseCsv(string text)
        {
            List<string[]> rows = new List<string[]>();
            List<string> row = new List<string>();
            StringBuilder field = new StringBuilder();
            bool quoted = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (quoted)
                {
                    if (c != '"') field.Append(c);
                    else if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else quoted = false;
                }
                else if (c == '"' && field.Length == 0) quoted = true;
                else if (c == ',') { row.Add(field.ToString()); field.Length = 0; }
                else if (c == '\n')
                {
                    row.Add(field.ToString()); field.Length = 0;
                    rows.Add(row.ToArray()); row.Clear();
                }
                else if (c != '\r') field.Append(c);
            }
            if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row.ToArray()); }
            return rows;
        }

        public static bool TryKHz(string s, out int hz)
        {
            hz = 0;
            double khz;
            if (!double.TryParse((s ?? "").Trim().Replace(',', '.'), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out khz)) return false;
            if (khz < Cat.MinHz / 1000.0 || khz > Cat.MaxHz / 1000.0) return false;
            hz = Cat.Snap((long)Math.Round(khz * 1000));
            return true;
        }

        public static string KHz(int hz) { return (hz / 1000.0).ToString("0.0##", CultureInfo.InvariantCulture); }

        public static List<Memory> Read(string text, out int skipped)
        {
            skipped = 0;
            List<Memory> list = new List<Memory>();
            List<string[]> rows = ParseCsv(text.TrimStart('\uFEFF'));
            for (int i = 0; i < rows.Count; i++)
            {
                string[] r = rows[i];
                if (r.Length == 1 && r[0].Trim().Length == 0) continue;
                int hz;
                if (r.Length < 6 || !TryKHz(r[0], out hz)) { if (i > 0) skipped++; continue; }
                Memory m = new Memory();
                m.Hz = hz;
                int mode = Cat.ModeIndex(r[1]);
                m.Mode = Cat.ModeNames[mode < 0 ? 3 : mode];
                m.Group = r[2]; m.Callsign = r[3]; m.Location = r[4]; m.Description = r[5];
                list.Add(m);
            }
            return list;
        }

        static string Quote(string s)
        {
            if (s.IndexOfAny(new char[] { ',', '"', '\r', '\n' }) < 0) return s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        public static void Write(string path, List<Memory> list)
        {
            StringBuilder sb = new StringBuilder(Header + "\r\n");
            foreach (Memory m in list)
                sb.Append(KHz(m.Hz) + "," + m.Mode + "," + Quote(m.Group) + "," + Quote(m.Callsign) + "," + Quote(m.Location) + "," + Quote(m.Description) + "\r\n");
            string temp = path + ".tmp";
            File.WriteAllText(temp, sb.ToString(), new UTF8Encoding(true));
            if (File.Exists(path)) File.Replace(temp, path, path + ".bak");
            else File.Move(temp, path);
        }

        // Reads even while Excel has the file open.
        public static string ReadShared(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader r = new StreamReader(fs, Encoding.UTF8))
                return r.ReadToEnd();
        }

        public static List<Memory> Defaults()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("memories.csv"))
            using (StreamReader r = new StreamReader(s, Encoding.UTF8))
            {
                int skipped;
                return Read(r.ReadToEnd(), out skipped);
            }
        }

        public static List<Memory> Load()
        {
            Directory.CreateDirectory(Folder);
            if (!File.Exists(MemoryFile))
            {
                List<Memory> fresh = Defaults();
                Write(MemoryFile, fresh);
                return fresh;
            }
            int skipped;
            List<Memory> list = Read(ReadShared(MemoryFile), out skipped);
            if (skipped > 0)
            {
                string keep = MemoryFile + ".unread-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(MemoryFile, keep, true);
                MessageBox.Show(skipped + " memory line(s) could not be read. A copy of the original file was kept at:\n" + keep, "FRG-8800 CAT");
            }
            return list;
        }

        public static Dictionary<string, string> LoadSettings()
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            if (File.Exists(SettingsFile))
                foreach (string line in File.ReadAllLines(SettingsFile))
                {
                    int at = line.IndexOf('=');
                    if (at > 0) d[line.Substring(0, at)] = line.Substring(at + 1);
                }
            return d;
        }

        public static void SaveSettings(Dictionary<string, string> d)
        {
            Directory.CreateDirectory(Folder);
            List<string> lines = new List<string>();
            foreach (KeyValuePair<string, string> p in d) lines.Add(p.Key + "=" + p.Value);
            File.WriteAllLines(SettingsFile, lines.ToArray());
        }
    }

    // ---------------------------------------------------------------- LCD display
    class Lcd : Control
    {
        public int Hz = 7110000;
        public string Mode = "LSB", Label = "", Status = "OFFLINE", Entry = "";

        public bool Compact;

        public Lcd() { DoubleBuffered = true; }

        // Mini view: mode, UTC (or OFFLINE) and units on top, frequency below.
        void PaintCompact(Graphics g, float w, float h)
        {
            using (Pen bezel = new Pen(Theme.Silver, 2f)) g.DrawRectangle(bezel, 1, 1, w - 2, h - 2);
            string text = Entry.Length > 0 ? Entry + "_" : (Hz / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
            using (Font small = new Font("Segoe UI", h * 0.21f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (Brush ink = new SolidBrush(Theme.LcdInk))
            using (StringFormat line = new StringFormat())
            {
                line.FormatFlags = StringFormatFlags.NoWrap;
                RectangleF top = new RectangleF(2, 2, w - 4, h * 0.3f);
                g.DrawString(Mode, small, ink, top, line);
                line.Alignment = StringAlignment.Center;
                g.DrawString(Status == "OFFLINE" ? Status : DateTime.UtcNow.ToString("HH:mm") + "z", small, ink, top, line);
                line.Alignment = StringAlignment.Far;
                g.DrawString("kHz", small, ink, top, line);

                // largest size up to half the height that still fits the width
                float size = h * 0.54f;
                using (Font probe = new Font("Consolas", size, FontStyle.Bold, GraphicsUnit.Pixel))
                {
                    float wide = g.MeasureString(text, probe).Width;
                    if (wide > w - 4) size *= (w - 4) / wide;
                }
                line.Alignment = StringAlignment.Center;
                line.LineAlignment = StringAlignment.Center;
                using (Font big = new Font("Consolas", size, FontStyle.Bold, GraphicsUnit.Pixel))
                    g.DrawString(text, big, ink, new RectangleF(0, h * 0.3f, w, h * 0.68f), line);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            float w = Width, h = Height;
            g.Clear(Theme.Lcd);
            if (Compact) { PaintCompact(g, w, h); return; }
            using (Pen bezel = new Pen(Theme.Silver, 3f)) g.DrawRectangle(bezel, 1, 1, w - 3, h - 3);
            using (Font small = new Font("Segoe UI", h * 0.12f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (Font big = new Font("Consolas", h * 0.44f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (Brush ink = new SolidBrush(Theme.LcdInk))
            using (StringFormat right = new StringFormat())
            using (StringFormat centre = new StringFormat())
            {
                right.Alignment = StringAlignment.Far;
                right.FormatFlags = StringFormatFlags.NoWrap;
                centre.Alignment = StringAlignment.Center;
                centre.Trimming = StringTrimming.EllipsisCharacter;
                centre.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawString(Status, small, ink, 8, 5);
                g.DrawString(DateTime.UtcNow.ToString("HH:mm") + " UTC", small, ink, new RectangleF(0, 5, w - 8, h * 0.18f), right);
                g.DrawString(Mode, small, ink, new RectangleF(0, 5, w, h * 0.18f), centre);
                string text = Entry.Length > 0 ? Entry + "_" : (Hz / 1000.0).ToString("0.000", CultureInfo.InvariantCulture);
                g.DrawString(text, big, ink, new RectangleF(0, h * 0.2f, w - h * 0.3f, h * 0.55f), right);
                g.DrawString("kHz", small, ink, w - h * 0.32f, h * 0.55f);
                g.DrawString(Entry.Length > 0 ? "ENT = kHz    MHz = MHz    CLR = cancel" : Label, small, ink, new RectangleF(6, h * 0.79f, w - 12, h * 0.18f), centre);
            }
        }
    }

    // ---------------------------------------------------------------- main window
    class MainForm : Form
    {
        static readonly int[] Steps = { 25, 100, 1000, 5000, 9000, 10000, 100000, 1000000 };

        readonly Link link = new Link();
        readonly Dictionary<string, string> settings;
        readonly List<Memory> memories;
        readonly Lcd lcd = new Lcd();
        readonly System.Windows.Forms.Timer clock = new System.Windows.Forms.Timer();
        readonly System.Windows.Forms.Timer repeat = new System.Windows.Forms.Timer();
        Button stepButton;
        bool mini;
        Point fullPlace, grab;
        bool dragging;
        readonly ContextMenuStrip miniMenu = new ContextMenuStrip();
        Form modeForm;
        Button[] modeButtons;
        SetupForm setupForm;
        MemoryForm memoryForm;
        EditForm storeForm;
        int mode = 2, step = 2, direction;

        public MainForm()
        {
            SuspendLayout();
            Theme.Setup(this, 380, 374);
            Text = "FRG-8800 CAT";
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            KeyPreview = true;

            settings = Store.LoadSettings();
            memories = Store.Load();
            int saved;
            if (int.TryParse(Get("hz", ""), out saved)) lcd.Hz = Cat.Snap(saved);
            int m = Cat.ModeIndex(Get("mode", "LSB"));
            if (m >= 0) mode = m;
            int s;
            if (int.TryParse(Get("step", ""), out s) && s >= 0 && s < Steps.Length) step = s;
            int delay;
            if (int.TryParse(Get("bytedelay", "5"), out delay)) link.ByteDelayMs = Math.Max(0, Math.Min(50, delay));
            lcd.Mode = Cat.ModeNames[mode];
            lcd.Label = Get("label", "");
            lcd.SetBounds(10, 10, 360, 110);
            Controls.Add(lcd);

            // keypad
            string[] keys = { "7", "8", "9", "4", "5", "6", "1", "2", "3", ".", "0", "CLR" };
            for (int i = 0; i < keys.Length; i++)
            {
                string key = keys[i];
                Button b = Add(Theme.MakeButton(key, 10 + (i % 3) * 66, 130 + (i / 3) * 40, 62, 36));
                b.Font = new Font("Segoe UI", 11f, FontStyle.Bold);
                b.Click += delegate { Press(key); };
            }
            Button ent = Add(Theme.MakeButton("ENT  (kHz)", 10, 290, 128, 34));
            Theme.Style(ent, Theme.Accent, Color.Black);
            ent.Click += delegate { EnterFrequency(1000.0); };
            Button mhz = Add(Theme.MakeButton("MHz", 142, 290, 62, 34));
            mhz.Click += delegate { EnterFrequency(1000000.0); };

            // tuning
            Button up = Add(Theme.MakeButton("\u25B2  UP", 214, 130, 156, 60));
            Button down = Add(Theme.MakeButton("\u25BC  DOWN", 214, 230, 156, 60));
            stepButton = Add(Theme.MakeButton("", 214, 194, 156, 32));
            ShowStep();
            stepButton.Click += delegate { step = (step + 1) % Steps.Length; ShowStep(); };
            HoldToRepeat(up, 1);
            HoldToRepeat(down, -1);
            repeat.Tick += delegate { repeat.Interval = 90; Tune(direction); };
            Button small = Add(Theme.MakeButton("MINI DISPLAY", 214, 290, 156, 34));
            small.Click += delegate { SetMini(true); };
            lcd.DoubleClick += delegate { SetMini(!mini); };
            miniMenu.Items.Add("Full window", null, delegate { SetMini(false); });
            miniMenu.Items.Add("Minimise", null, delegate { WindowState = FormWindowState.Minimized; });
            miniMenu.Items.Add("Exit", null, delegate { Close(); });
            lcd.MouseDown += delegate(object o, MouseEventArgs e)
            {
                dragging = mini && e.Button == MouseButtons.Left && e.Clicks == 1;
                grab = e.Location;
            };
            lcd.MouseMove += delegate(object o, MouseEventArgs e)
            {
                if (dragging && e.Button == MouseButtons.Left)
                    Location = new Point(Location.X + e.X - grab.X, Location.Y + e.Y - grab.Y);
            };
            lcd.MouseUp += delegate { dragging = false; };

            // popups
            string[] names = { "MEMORY", "STORE", "MODE", "SETUP" };
            for (int i = 0; i < names.Length; i++)
                Add(Theme.MakeButton(names[i], 10 + i * 91, 332, 87, 32)).Name = names[i];
            Controls["MEMORY"].Click += delegate { OpenMemories(); };
            Controls["STORE"].Click += delegate { StoreCurrent(); };
            Controls["MODE"].Click += delegate { OpenModes(); };
            Controls["SETUP"].Click += delegate { OpenSetup(); };

            link.Failed += delegate(string why)
            {
                if (IsHandleCreated) BeginInvoke((MethodInvoker)delegate
                {
                    link.Close();
                    ShowStatus();
                    MessageBox.Show(this, "Serial link lost: " + why, Text);
                });
            };
            clock.Interval = 1000;
            clock.Tick += delegate { lcd.Invalidate(); };
            clock.Start();
            MouseWheel += delegate(object o, MouseEventArgs e) { if (e.Delta != 0) Tune(Math.Sign(e.Delta)); };
            Shown += delegate
            {
                string p = Get("port", "");
                if (p.Length > 0 && Get("autoconnect", "0") == "1") Connect(p);
                ActiveControl = null;
            };
            FormClosing += delegate
            {
                Disconnect();
                Remember();
            };
            Dpi.Finish(this);
        }

        // Mini view: just the display, no title bar, always on top. Double-click to go back.
        void SetMini(bool on)
        {
            if (on == mini) return;
            if (on) fullPlace = Location;
            else
            {
                settings["minix"] = Location.X.ToString();
                settings["miniy"] = Location.Y.ToString();
            }
            mini = on;
            dragging = false;
            repeat.Stop();
            ActiveControl = null;
            SuspendLayout();
            foreach (Control c in Controls) if (c != lcd) c.Visible = !on;
            lcd.Compact = on;
            FormBorderStyle = on ? FormBorderStyle.None : FormBorderStyle.FixedSingle;
            lcd.ContextMenuStrip = on ? miniMenu : null;
            if (on)
            {
                lcd.SetBounds(0, 0, Dpi.S(134), Dpi.S(46));
                ClientSize = new Size(Dpi.S(134), Dpi.S(46));
            }
            else
            {
                lcd.SetBounds(Dpi.S(10), Dpi.S(10), Dpi.S(360), Dpi.S(110));
                ClientSize = new Size(Dpi.S(380), Dpi.S(374));
            }
            ResumeLayout(true);
            Text = on ? "FRG-8800" : "FRG-8800 CAT";
            TopMost = on;
            if (on)
            {
                int x, y;
                if (int.TryParse(Get("minix", ""), out x) && int.TryParse(Get("miniy", ""), out y))
                    Location = OnScreen(new Point(x, y), Size);
            }
            else Location = OnScreen(fullPlace, Size);
            lcd.Invalidate();
        }

        static Point OnScreen(Point p, Size size)
        {
            Rectangle area = Screen.FromPoint(p).WorkingArea;
            int x = Math.Max(area.Left, Math.Min(p.X, area.Right - size.Width));
            int y = Math.Max(area.Top, Math.Min(p.Y, area.Bottom - size.Height));
            return new Point(x, y);
        }

        // Opens a non-blocking popup beside the main window, kept on screen.
        void ShowBeside(Form f, bool preferLeft, int down)
        {
            Rectangle area = Screen.FromControl(this).WorkingArea;
            int right = Right + 4, left = Left - f.Width - 4;
            bool fitsRight = right + f.Width <= area.Right, fitsLeft = left >= area.Left;
            int x = preferLeft ? (fitsLeft || !fitsRight ? left : right) : (fitsRight || !fitsLeft ? right : left);
            if (f.FormBorderStyle == FormBorderStyle.Sizable)
            {
                // shrink the memory window to fit small or highly scaled screens
                f.MinimumSize = new Size(Math.Min(f.MinimumSize.Width, area.Width), Math.Min(f.MinimumSize.Height, area.Height));
                f.Size = new Size(Math.Min(f.Width, area.Width), Math.Min(f.Height, area.Height));
                right = Right + 4; left = Left - f.Width - 4;
                fitsRight = right + f.Width <= area.Right; fitsLeft = left >= area.Left;
                x = preferLeft ? (fitsLeft || !fitsRight ? left : right) : (fitsRight || !fitsLeft ? right : left);
            }
            f.StartPosition = FormStartPosition.Manual;
            f.Location = OnScreen(new Point(x, Top + Dpi.S(down)), f.Size);
            f.Show(this);
        }

        Button Add(Button b)
        {
            b.TabStop = false;
            Controls.Add(b);
            return b;
        }

        string Get(string key, string fallback)
        {
            string v;
            return settings.TryGetValue(key, out v) ? v : fallback;
        }

        void Remember()
        {
            if (mini)
            {
                Point at = WindowState == FormWindowState.Normal ? Location : RestoreBounds.Location;
                settings["minix"] = at.X.ToString();
                settings["miniy"] = at.Y.ToString();
            }
            settings["hz"] = lcd.Hz.ToString();
            settings["mode"] = Cat.ModeNames[mode];
            settings["step"] = step.ToString();
            settings["label"] = lcd.Label;
            try { Store.SaveSettings(settings); }
            catch (IOException ex) { MessageBox.Show("Settings not saved: " + ex.Message, Text); }
            catch (UnauthorizedAccessException ex) { MessageBox.Show("Settings not saved: " + ex.Message, Text); }
        }

        void HoldToRepeat(Button b, int dir)
        {
            b.Font = new Font("Segoe UI", 14f, FontStyle.Bold);
            b.MouseDown += delegate(object o, MouseEventArgs e)
            {
                if (e.Button != MouseButtons.Left) return;
                direction = dir;
                Tune(dir);
                repeat.Interval = 400;
                repeat.Start();
            };
            b.MouseUp += delegate { repeat.Stop(); };
            b.MouseCaptureChanged += delegate { repeat.Stop(); };
        }

        void ShowStep()
        {
            int s = Steps[step];
            stepButton.Text = "STEP  " + (s >= 1000000 ? (s / 1000000) + " MHz" : s >= 1000 ? (s / 1000) + " kHz" : s + " Hz");
        }

        void Tune(int dir)
        {
            lcd.Entry = "";
            SetFrequency(Cat.Snap((long)lcd.Hz + (long)dir * Steps[step]), "");
        }

        void SetFrequency(int hz, string label)
        {
            lcd.Hz = hz;
            lcd.Label = label;
            lcd.Invalidate();
            link.Send("freq", Cat.Frequency(hz));
        }

        void SetMode(int index)
        {
            mode = index;
            lcd.Mode = Cat.ModeNames[index];
            lcd.Invalidate();
            PaintModes();
            link.Send("mode", Cat.Mode(index));
        }

        void Press(string key)
        {
            if (key == "CLR") lcd.Entry = "";
            else if (key == ".") { if (lcd.Entry.IndexOf('.') < 0) lcd.Entry += lcd.Entry.Length == 0 ? "0." : "."; }
            else if (lcd.Entry.Length < 9) lcd.Entry += key;
            lcd.Invalidate();
        }

        void EnterFrequency(double unit)
        {
            if (lcd.Entry.Length == 0) return;
            double v;
            bool ok = double.TryParse(lcd.Entry, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out v);
            double hz = v * unit;
            lcd.Entry = "";
            if (ok && hz >= Cat.MinHz && hz <= Cat.MaxHz) SetFrequency(Cat.Snap((long)Math.Round(hz)), "");
            else
            {
                System.Media.SystemSounds.Beep.Play();
                lcd.Label = "Out of range: 150 to 29999.975 kHz";
                lcd.Invalidate();
            }
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData >= Keys.D0 && keyData <= Keys.D9) Press(((int)(keyData - Keys.D0)).ToString());
            else if (keyData >= Keys.NumPad0 && keyData <= Keys.NumPad9) Press(((int)(keyData - Keys.NumPad0)).ToString());
            else if (keyData == Keys.Decimal || keyData == Keys.OemPeriod) Press(".");
            else if (keyData == Keys.Escape) Press("CLR");
            else if (keyData == Keys.Back)
            {
                if (lcd.Entry.Length > 0) lcd.Entry = lcd.Entry.Substring(0, lcd.Entry.Length - 1);
                lcd.Invalidate();
            }
            else if (keyData == Keys.Enter) EnterFrequency(1000.0);
            else if (keyData == Keys.M) EnterFrequency(1000000.0);
            else if (keyData == Keys.Up) Tune(1);
            else if (keyData == Keys.Down) Tune(-1);
            else return base.ProcessCmdKey(ref msg, keyData);
            return true;
        }

        public bool Connected { get { return link.IsOpen; } }
        public string LastSent { get { return link.LastSent; } }

        void ShowStatus()
        {
            lcd.Status = link.IsOpen ? "CAT " + Get("port", "") : "OFFLINE";
            lcd.Invalidate();
        }

        public void Connect(string name)
        {
            try
            {
                link.Open(name, Get("dtr", "0") == "1", Get("rts", "0") == "1");
                settings["port"] = name;
                link.Send("cat", Cat.CatOn());
                link.Send("mode", Cat.Mode(mode));
                link.Send("freq", Cat.Frequency(lcd.Hz));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "Cannot open " + name + ": " + ex.Message, Text);
            }
            ShowStatus();
        }

        public void Disconnect()
        {
            if (link.IsOpen) link.Send("cat", Cat.CatOff());
            link.Close();
            ShowStatus();
        }

        public void Power(bool on)
        {
            link.Send("power", on ? Cat.PowerOn() : Cat.PowerOff());
            if (on)
            {
                link.Send("cat", Cat.CatOn());
                link.Send("mode", Cat.Mode(mode));
                link.Send("freq", Cat.Frequency(lcd.Hz));
            }
        }

        void OpenModes()
        {
            if (modeForm != null) { modeForm.Activate(); return; }
            Form f = new Form();
            f.SuspendLayout();
            Theme.Setup(f, 250, 190);
            Popup(f, "Mode");
            modeButtons = new Button[Cat.ModeNames.Length];
            for (int i = 0; i < Cat.ModeNames.Length; i++)
            {
                int index = i;
                Button b = Theme.MakeButton(Cat.ModeNames[i], 10 + (i % 2) * 117, 10 + (i / 2) * 44, 113, 40);
                b.Click += delegate { SetMode(index); };
                modeButtons[i] = b;
                f.Controls.Add(b);
            }
            Dpi.Finish(f);
            modeForm = f;
            PaintModes();
            f.FormClosed += delegate { modeForm = null; };
            ShowBeside(f, false, 0);
        }

        void PaintModes()
        {
            if (modeForm == null) return;
            for (int i = 0; i < modeButtons.Length; i++)
            {
                modeButtons[i].BackColor = i == mode ? Theme.Accent : Theme.Key;
                modeButtons[i].ForeColor = i == mode ? Color.Black : Theme.Silver;
                modeButtons[i].FlatAppearance.MouseOverBackColor = i == mode ? Theme.Accent : Theme.KeyHover;
            }
        }

        static void Popup(Form f, string title)
        {
            f.Text = title;
            f.FormBorderStyle = FormBorderStyle.FixedDialog;
            f.MaximizeBox = false;
            f.MinimizeBox = false;
            f.ShowInTaskbar = false;
            f.StartPosition = FormStartPosition.CenterParent;
            f.KeyPreview = true;
            f.KeyDown += delegate(object o, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) f.Close(); };
        }

        void OpenSetup()
        {
            if (setupForm != null) { setupForm.Activate(); return; }
            setupForm = new SetupForm(this, settings, link);
            Popup(setupForm, "Setup");
            setupForm.FormClosed += delegate { setupForm = null; Remember(); };
            ShowBeside(setupForm, true, 0);
        }

        void OpenMemories()
        {
            if (memoryForm != null) { memoryForm.Activate(); return; }
            memoryForm = new MemoryForm(memories, delegate(Memory m)
            {
                lcd.Entry = "";
                SetMode(Cat.ModeIndex(m.Mode));
                SetFrequency(m.Hz, m.Callsign + "  -  " + m.Location);
            });
            memoryForm.FormClosed += delegate { memoryForm = null; };
            ShowBeside(memoryForm, false, 0);
        }

        void StoreCurrent()
        {
            if (storeForm != null) { storeForm.Activate(); return; }
            Memory m = new Memory();
            m.Hz = lcd.Hz;
            m.Mode = Cat.ModeNames[mode];
            m.Group = "My memories";
            storeForm = new EditForm(m, MemoryForm.GroupsOf(memories), "Store memory", delegate(Memory result)
            {
                memories.Add(result);
                MemoryForm.Save(memories);
                if (memoryForm != null) memoryForm.Reload(result);
                if (lcd.Hz == result.Hz)
                {
                    lcd.Label = result.Callsign + "  -  " + result.Location;
                    lcd.Invalidate();
                }
            });
            storeForm.FormClosed += delegate { storeForm = null; };
            ShowBeside(storeForm, false, 40);
        }
    }

    // ---------------------------------------------------------------- setup popup
    class SetupForm : Form
    {
        public SetupForm(MainForm main, Dictionary<string, string> settings, Link link)
        {
            SuspendLayout();
            Theme.Setup(this, 340, 300);
            Dpi.Caption(this, "COM port", 12, 15);
            ComboBox ports = new ComboBox();
            ports.DropDownStyle = ComboBoxStyle.DropDownList;
            ports.SetBounds(90, 12, 140, 24);
            Controls.Add(ports);
            Action fill = delegate
            {
                ports.Items.Clear();
                foreach (string p in SerialPort.GetPortNames()) ports.Items.Add(p);
                string want;
                if (settings.TryGetValue("port", out want) && ports.Items.Contains(want)) ports.SelectedItem = want;
                else if (ports.Items.Count > 0) ports.SelectedIndex = 0;
            };
            fill();
            Button refresh = AddButton("Refresh", 240, 11, 88);
            refresh.Click += delegate { fill(); };

            Button connect = AddButton("Connect", 12, 46, 154);
            Button disconnect = AddButton("Disconnect", 174, 46, 154);
            connect.Click += delegate
            {
                if (ports.SelectedItem == null) MessageBox.Show(this, "No COM port found. Plug in the USB interface, then press Refresh.");
                else main.Connect((string)ports.SelectedItem);
            };
            disconnect.Click += delegate { main.Disconnect(); };

            Button on = AddButton("Receiver ON", 12, 82, 154);
            Button off = AddButton("Receiver OFF", 174, 82, 154);
            on.Click += delegate { main.Power(true); };
            off.Click += delegate { main.Power(false); };

            AddCheck("Connect automatically at start", "autoconnect", settings, 12, 122);
            AddCheck("Assert DTR (only if your interface needs it)", "dtr", settings, 12, 146);
            AddCheck("Assert RTS (only if your interface needs it)", "rts", settings, 12, 170);

            Dpi.Caption(this, "Delay between bytes (ms)", 12, 203);
            NumericUpDown delay = new NumericUpDown();
            delay.Minimum = 0;
            delay.Maximum = 50;
            delay.Value = link.ByteDelayMs;
            delay.SetBounds(190, 200, 60, 24);
            delay.ValueChanged += delegate
            {
                link.ByteDelayMs = (int)delay.Value;
                settings["bytedelay"] = link.ByteDelayMs.ToString();
            };
            Controls.Add(delay);

            Label state = new Label();
            state.SetBounds(12, 236, 316, 52);
            Controls.Add(state);
            System.Windows.Forms.Timer t = new System.Windows.Forms.Timer();
            t.Interval = 250;
            t.Tick += delegate
            {
                state.Text = (main.Connected ? "Port open (4800 baud, 8N2). DTR/RTS changes apply on reconnect." : "Not connected.")
                    + "\nLast bytes sent: " + (main.LastSent.Length == 0 ? "none" : main.LastSent);
            };
            t.Start();
            Disposed += delegate { t.Dispose(); };
            Dpi.Finish(this);
        }

        Button AddButton(string text, int x, int y, int w)
        {
            Button b = Theme.MakeButton(text, x, y, w, 28);
            Controls.Add(b);
            return b;
        }

        void AddCheck(string text, string key, Dictionary<string, string> settings, int x, int y)
        {
            CheckBox c = new CheckBox();
            c.Text = text;
            c.SetBounds(x, y, 316, 22);
            string v;
            c.Checked = settings.TryGetValue(key, out v) && v == "1";
            c.CheckedChanged += delegate { settings[key] = c.Checked ? "1" : "0"; };
            Controls.Add(c);
        }
    }

    // ---------------------------------------------------------------- memory popup
    class MemoryForm : Form
    {
        const string All = "All groups";
        readonly List<Memory> memories;
        readonly ListBox groups = new ListBox();
        readonly TextBox search = new TextBox();
        readonly DataGridView grid = new DataGridView();
        readonly Label count = new Label();
        bool filling;
        readonly Action<Memory> tune;
        EditForm editor;

        public static List<string> GroupsOf(List<Memory> list)
        {
            List<string> g = new List<string>();
            foreach (Memory m in list) if (!g.Contains(m.Group)) g.Add(m.Group);
            g.Sort();
            return g;
        }

        public static void Save(List<Memory> list)
        {
            try { Store.Write(Store.MemoryFile, list); }
            catch (IOException ex) { Warn(ex.Message); }
            catch (UnauthorizedAccessException ex) { Warn(ex.Message); }
        }

        static void Warn(string why)
        {
            MessageBox.Show("Memories could not be saved (is memories.csv open in Excel?)\n\n" + why, "FRG-8800 CAT");
        }

        public void Reload(Memory select)
        {
            FillGroups(Group);
            if (select != null) Fill(select);
        }

        public MemoryForm(List<Memory> list, Action<Memory> onTune)
        {
            memories = list;
            tune = onTune;
            SuspendLayout();
            Theme.Setup(this, 1020, 620);
            Text = "Memories";
            ShowInTaskbar = false;

            groups.SetBounds(10, 10, 180, 558);
            groups.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left;
            groups.BackColor = Theme.Panel;
            groups.ForeColor = Theme.Silver;
            groups.Font = new Font("Segoe UI", 10f);
            groups.IntegralHeight = false;
            Controls.Add(groups);

            Dpi.Caption(this, "Search", 200, 13);
            search.SetBounds(256, 10, 300, 24);
            Controls.Add(search);
            count.SetBounds(570, 13, 300, 20);
            Controls.Add(count);

            grid.SetBounds(200, 42, 810, 526);
            grid.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            grid.ReadOnly = true;
            grid.AllowUserToAddRows = false;
            grid.AllowUserToDeleteRows = false;
            grid.AllowUserToResizeRows = false;
            grid.RowHeadersVisible = false;
            grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize;
            grid.MultiSelect = false;
            grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill;
            grid.BackgroundColor = Theme.Panel;
            grid.GridColor = Theme.Key;
            grid.BorderStyle = BorderStyle.None;
            grid.EnableHeadersVisualStyles = false;
            grid.ColumnHeadersDefaultCellStyle.BackColor = Theme.Key;
            grid.ColumnHeadersDefaultCellStyle.ForeColor = Theme.Silver;
            grid.DefaultCellStyle.BackColor = Theme.Panel;
            grid.DefaultCellStyle.ForeColor = Theme.Silver;
            grid.DefaultCellStyle.SelectionBackColor = Theme.Lcd;
            grid.DefaultCellStyle.SelectionForeColor = Theme.LcdInk;
            Column("kHz", 70, typeof(double));
            Column("Mode", 45, typeof(string));
            Column("Callsign", 130, typeof(string));
            Column("Location", 140, typeof(string));
            Column("Description", 320, typeof(string));
            Column("Group", 100, typeof(string));
            grid.Columns[0].DefaultCellStyle.Format = "0.0##";
            Controls.Add(grid);

            Button go = Bar("TUNE", 200, delegate { Choose(); });
            Theme.Style(go, Theme.Accent, Color.Black);
            Bar("Add", 302, delegate { AddNew(); });
            Bar("Edit", 404, delegate { Edit(); });
            Bar("Delete", 506, delegate { Delete(); });
            Bar("Import...", 608, delegate { Import(); });
            Bar("Export...", 710, delegate { Export(); });
            Bar("Restore list", 812, delegate { Restore(); });

            groups.SelectedIndexChanged += delegate { if (!filling) Fill(null); };
            search.TextChanged += delegate { Fill(null); };
            grid.CellDoubleClick += delegate(object o, DataGridViewCellEventArgs e) { if (e.RowIndex >= 0) Choose(); };
            grid.KeyDown += delegate(object o, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Enter) { e.Handled = true; Choose(); }
                else if (e.KeyCode == Keys.Delete) Delete();
            };
            KeyPreview = true;
            KeyDown += delegate(object o, KeyEventArgs e) { if (e.KeyCode == Keys.Escape) Close(); };
            Dpi.Finish(this);
            MinimumSize = new Size(Dpi.S(760), Dpi.S(420));
            FillGroups(All);
        }

        void Column(string title, int weight, Type type)
        {
            DataGridViewTextBoxColumn c = new DataGridViewTextBoxColumn();
            c.HeaderText = title;
            c.FillWeight = weight;
            c.ValueType = type;
            grid.Columns.Add(c);
        }

        Button Bar(string text, int x, EventHandler click)
        {
            Button b = Theme.MakeButton(text, x, 578, 96, 32);
            b.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
            b.Click += click;
            Controls.Add(b);
            return b;
        }

        string Group { get { return groups.SelectedItem == null ? All : (string)groups.SelectedItem; } }

        void FillGroups(string select)
        {
            filling = true;
            groups.Items.Clear();
            groups.Items.Add(All);
            foreach (string g in GroupsOf(memories)) groups.Items.Add(g);
            groups.SelectedItem = groups.Items.Contains(select) ? select : All;
            filling = false;
            Fill(null);
        }

        void Fill(Memory select)
        {
            string find = search.Text.Trim();
            string group = Group;
            List<Memory> shown = memories.FindAll(delegate(Memory m)
            {
                if (group != All && m.Group != group) return false;
                string hay = Store.KHz(m.Hz) + " " + m.Callsign + " " + m.Location + " " + m.Description + " " + m.Group + " " + m.Mode;
                return find.Length == 0 || hay.IndexOf(find, StringComparison.OrdinalIgnoreCase) >= 0;
            });
            shown.Sort(delegate(Memory a, Memory b) { return a.Hz.CompareTo(b.Hz); });
            grid.Rows.Clear();
            foreach (Memory m in shown)
            {
                int i = grid.Rows.Add(m.Hz / 1000.0, m.Mode, m.Callsign, m.Location, m.Description, m.Group);
                grid.Rows[i].Tag = m;
                grid.Rows[i].Cells[4].ToolTipText = m.Description;
                if (m == select) grid.CurrentCell = grid.Rows[i].Cells[0];
            }
            count.Text = shown.Count + " of " + memories.Count + " memories";
        }

        Memory Selected { get { return grid.CurrentRow == null ? null : (Memory)grid.CurrentRow.Tag; } }

        void Choose()
        {
            if (Selected != null) tune(Selected);
        }

        void AddNew()
        {
            Memory m = new Memory();
            m.Hz = 7110000;
            m.Group = Group == All ? "My memories" : Group;
            OpenEditor(m, "Add memory", delegate(Memory result)
            {
                memories.Add(result);
                Save(memories);
                search.Text = "";
                FillGroups(result.Group);
                Fill(result);
            });
        }

        void Edit()
        {
            Memory old = Selected;
            if (old == null) return;
            OpenEditor(old.Copy(), "Edit memory", delegate(Memory result)
            {
                int at = memories.IndexOf(old);
                if (at < 0) memories.Add(result);   // deleted or restored while being edited
                else memories[at] = result;
                Save(memories);
                FillGroups(Group);
                Fill(result);
            });
        }

        void OpenEditor(Memory m, string title, Action<Memory> save)
        {
            if (editor != null) { editor.Activate(); return; }
            editor = new EditForm(m, GroupsOf(memories), title, save);
            editor.FormClosed += delegate { editor = null; };
            editor.StartPosition = FormStartPosition.Manual;
            editor.Location = new Point(Left + (Width - editor.Width) / 2, Top + (Height - editor.Height) / 2);
            editor.Show(this);
        }

        void Delete()
        {
            Memory m = Selected;
            if (m == null) return;
            if (MessageBox.Show(this, "Delete " + Store.KHz(m.Hz) + " kHz " + m.Callsign + "?", Text, MessageBoxButtons.YesNo) != DialogResult.Yes) return;
            memories.Remove(m);
            Save(memories);
            FillGroups(Group);
        }

        void Import()
        {
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Filter = "CSV files (*.csv)|*.csv";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try
                {
                    int skipped;
                    List<Memory> incoming = Store.Read(Store.ReadShared(d.FileName), out skipped);
                    int added = 0;
                    foreach (Memory n in incoming)
                    {
                        if (memories.Exists(delegate(Memory m) { return m.Hz == n.Hz && m.Callsign == n.Callsign && m.Group == n.Group; })) continue;
                        memories.Add(n);
                        added++;
                    }
                    Save(memories);
                    FillGroups(All);
                    MessageBox.Show(this, added + " added, " + (incoming.Count - added) + " already present, " + skipped + " unreadable.", Text);
                }
                catch (IOException ex) { MessageBox.Show(this, ex.Message, Text); }
                catch (UnauthorizedAccessException ex) { MessageBox.Show(this, ex.Message, Text); }
            }
        }

        void Export()
        {
            using (SaveFileDialog d = new SaveFileDialog())
            {
                d.Filter = "CSV files (*.csv)|*.csv";
                d.FileName = "frg8800-memories.csv";
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { Store.Write(d.FileName, memories); }
                catch (IOException ex) { MessageBox.Show(this, ex.Message, Text); }
                catch (UnauthorizedAccessException ex) { MessageBox.Show(this, ex.Message, Text); }
            }
        }

        void Restore()
        {
            if (MessageBox.Show(this, "Replace ALL memories with the built-in list? Your additions and edits will be removed (the previous file is kept as memories.csv.bak).",
                Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            memories.Clear();
            memories.AddRange(Store.Defaults());
            Save(memories);
            FillGroups(All);
        }
    }

    // ---------------------------------------------------------------- add / edit popup
    class EditForm : Form
    {
        public EditForm(Memory m, List<string> groupNames, string title, Action<Memory> save)
        {
            SuspendLayout();
            Theme.Setup(this, 400, 270);
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;

            TextBox freq = Box("Frequency (kHz)", 0, Store.KHz(m.Hz));
            ComboBox mode = Combo("Mode", 1, Cat.ModeNames, ComboBoxStyle.DropDownList);
            mode.SelectedItem = m.Mode;
            ComboBox group = Combo("Group", 2, groupNames.ToArray(), ComboBoxStyle.DropDown);
            group.Text = m.Group;
            TextBox call = Box("Callsign", 3, m.Callsign);
            TextBox location = Box("Location", 4, m.Location);
            TextBox description = Box("Description", 5, m.Description);

            Button ok = Theme.MakeButton("Save", 190, 224, 95, 32);
            Theme.Style(ok, Theme.Accent, Color.Black);
            Button cancel = Theme.MakeButton("Cancel", 293, 224, 95, 32);
            cancel.Click += delegate { Close(); };
            ok.Click += delegate
            {
                int hz;
                if (!Store.TryKHz(freq.Text, out hz))
                {
                    MessageBox.Show(this, "Enter a frequency from 150 to 29999.975 kHz.", Text);
                    return;
                }
                Memory result = m.Copy();
                result.Hz = hz;
                result.Mode = (string)mode.SelectedItem;
                result.Group = group.Text.Trim().Length == 0 ? "My memories" : group.Text.Trim();
                result.Callsign = call.Text.Trim();
                result.Location = location.Text.Trim();
                result.Description = description.Text.Trim();
                save(result);
                Close();
            };
            Controls.Add(ok);
            Controls.Add(cancel);
            AcceptButton = ok;
            CancelButton = cancel;
            Dpi.Finish(this);
        }

        TextBox Box(string caption, int row, string value)
        {
            Dpi.Caption(this, caption, 12, 15 + row * 34);
            TextBox t = new TextBox();
            t.Text = value;
            t.SetBounds(128, 12 + row * 34, 260, 24);
            Controls.Add(t);
            return t;
        }

        ComboBox Combo(string caption, int row, string[] items, ComboBoxStyle style)
        {
            Dpi.Caption(this, caption, 12, 15 + row * 34);
            ComboBox c = new ComboBox();
            c.DropDownStyle = style;
            c.Items.AddRange(items);
            c.SetBounds(128, 12 + row * 34, 260, 24);
            Controls.Add(c);
            return c;
        }
    }

    static class Program
    {
        [DllImport("user32.dll")]
        static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            try { Application.Run(new MainForm()); }
            catch (Exception ex) { MessageBox.Show(ex.ToString(), "FRG-8800 CAT could not start"); }
        }
    }
}
