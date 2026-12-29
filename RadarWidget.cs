// RadarWidget.cs - the Device Radar zone: pinned network devices with live status and one-click VNC / SSH / web /
// remote desktop. "Scan" looks around the local network and lists what it finds, ready to be pinned.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace DesktopFences
{
    class RadarWidget : Form
    {
        class State
        {
            public bool Known, Online, Busy, Replaced, Probed;
            public int Ms = -1, Fails;
            public DateTime LastSeen;
        }

        class Row { public DeviceDef Def; public FoundDevice Found; public string Header; public Rectangle R; }
        class Pill { public Rectangle R; public int Port; public Row Row; public bool Add; public string Text; }

        readonly App app;
        readonly IntPtr owner;
        readonly float scale;
        readonly Font headFont, nameFont, smallFont, iconFont, pillFont;
        readonly Timer checkTimer, animTimer;
        readonly Dictionary<DeviceDef, State> states = new Dictionary<DeviceDef, State>();

        public const int SpanX = 5, MaxSpanY = 5;
        public int W, H;
        int titleH, rowH, headerH, scroll, maxScroll;
        List<FoundDevice> found;                 // null = no scan results on show
        bool scanning;
        volatile float progress;                 // written by the scan's worker threads
        readonly List<Row> rows = new List<Row>();
        readonly List<Pill> pills = new List<Pill>();
        Rectangle rScan;
        Pill hot; Row hotRow; bool hotScan;
        bool dragging; Point dragStart, dragFrom, dragPos;
        string message = "";

        static readonly Color Accent = Color.FromArgb(255, 64, 224, 190);
        static readonly Color Good = Color.FromArgb(255, 52, 211, 120), Bad = Color.FromArgb(255, 255, 99, 99);

        public RadarWidget(App app, IntPtr owner)
        {
            this.app = app; this.owner = owner; scale = app.Scale;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            headFont = new Font("Segoe UI Semibold", 9f * scale, FontStyle.Regular, GraphicsUnit.Point);
            nameFont = new Font("Segoe UI Semibold", 9.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            smallFont = new Font("Segoe UI", 8f * scale, FontStyle.Regular, GraphicsUnit.Point);
            pillFont = new Font("Segoe UI Semibold", 7.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            iconFont = new Font(MediaWidget.IconFontName(), 13f * scale, FontStyle.Regular, GraphicsUnit.Point);
            titleH = S(28); rowH = S(42); headerH = S(26);
            ComputeLayout();

            checkTimer = new Timer(); checkTimer.Interval = 10000; checkTimer.Tick += delegate { CheckAll(); };
            animTimer = new Timer(); animTimer.Interval = 40; animTimer.Tick += delegate { Redraw(); };
        }

        int S(float v) { return (int)Math.Round(v * scale); }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) { }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (owner != IntPtr.Zero)
            {
                Native.SetWindowLongPtr(Handle, -8 /*owner*/, owner);
                Native.SetWindowPos(Handle, (IntPtr)1 /*HWND_BOTTOM*/, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            Redraw();
            checkTimer.Start();
            CheckAll();
        }

        // ---------- status of the pinned devices
        State StateOf(DeviceDef d)
        {
            State s;
            if (!states.TryGetValue(d, out s)) states[d] = s = new State();
            return s;
        }

        void CheckAll()
        {
            if (app.Cfg.Devices.Count == 0) { Redraw(); return; } // still follows screen changes
            foreach (DeviceDef d in app.Cfg.Devices.ToArray()) Check(d);
        }

        async void Check(DeviceDef d)
        {
            State s = StateOf(d);
            if (s.Busy) return;
            s.Busy = true;
            try
            {
                CheckResult r = await Lan.Check(d.Host, d.Mac, new List<int>(d.Ports), !s.Probed);
                if (IsDisposed || !app.Cfg.Devices.Contains(d)) return;
                bool save = false;
                if (r.MovedTo != null)
                {
                    d.Host = r.MovedTo; save = true; // same device, new address (DHCP): follow it
                    r.Online = true; r.Replaced = false;
                }
                if (r.Online && r.Mac != null && string.IsNullOrEmpty(d.Mac)) { d.Mac = r.Mac; save = true; }
                if (r.Ports != null)
                {
                    s.Probed = true;
                    foreach (int p in r.Ports) if (!d.Ports.Contains(p)) { d.Ports.Add(p); save = true; }
                }
                // One lost ping is not an outage: it takes two misses in a row to call a device offline.
                s.Fails = r.Online ? 0 : s.Fails + 1;
                if (r.Online) { s.Online = true; s.Ms = r.Ms; s.LastSeen = DateTime.Now; s.Known = true; }
                else if (s.Fails >= 2 || !s.Known || r.Replaced) { s.Online = false; s.Known = true; }
                s.Replaced = r.Replaced;
                if (save) app.Save();
                Relayout();
            }
            catch (Exception ex) { Debug.WriteLine(ex); } // network adapters can vanish mid-check; retried in 10 s
            finally { s.Busy = false; }
        }

        // ---------- scan
        async void Scan()
        {
            if (scanning) return;
            scanning = true; progress = 0; message = "";
            animTimer.Start();
            try
            {
                List<FoundDevice> f = await Lan.Scan(p => progress = p);
                if (IsDisposed) return;
                foreach (FoundDevice x in f) // names given in VNC at home say more than ours
                {
                    SavedLogin known = SavedLogin.Find(x.Mac, x.Ip);
                    if (known != null && known.Name.Length > 0) x.Name = known.Name;
                }
                found = f;
                bool save = false;
                foreach (FoundDevice x in f)
                    foreach (DeviceDef d in app.Cfg.Devices)
                        if (x.Mac.Length > 0 && d.Mac == x.Mac && d.Host != x.Ip && !f.Exists(y => y.Ip == d.Host && y.Mac == d.Mac))
                        { d.Host = x.Ip; save = true; } // pinned device got a new address
                if (save) app.Save();
            }
            catch (Exception ex) { message = "Scan failed: " + ex.Message; }
            finally
            {
                scanning = false;
                if (!IsDisposed) { animTimer.Stop(); scroll = 0; Relayout(); CheckAll(); }
            }
        }

        bool Pinned(FoundDevice f)
        {
            return app.Cfg.Devices.Exists(d => d.Host == f.Ip || (f.Mac.Length > 0 && d.Mac == f.Mac));
        }

        void Pin(FoundDevice f)
        {
            DeviceDef d = new DeviceDef();
            d.Name = f.Name; d.Host = f.Ip; d.Mac = f.Mac; d.Kind = f.Kind; d.Ports = new List<int>(f.Ports);
            app.Cfg.Devices.Add(d);
            State s = StateOf(d);
            s.Known = s.Online = s.Probed = true; s.Ms = f.Ms; s.LastSeen = DateTime.Now;
            app.Save();
            Relayout();
        }

        // ---------- layout: the zone grows with the number of devices, in whole desktop-grid cells
        void ComputeLayout()
        {
            rows.Clear(); pills.Clear();
            foreach (DeviceDef d in app.Cfg.Devices) { Row r = new Row(); r.Def = d; rows.Add(r); }
            if (found != null)
            {
                List<FoundDevice> fresh = found.FindAll(f => !Pinned(f));
                Row h = new Row();
                h.Header = fresh.Count == 0 ? "Nothing new on the network" : "Found on the network (" + fresh.Count + ")";
                rows.Add(h);
                foreach (FoundDevice f in fresh) { Row r = new Row(); r.Found = f; rows.Add(r); }
            }

            int content = 0;
            foreach (Row r in rows) content += HeightOf(r);
            int need = titleH + S(4) + Math.Max(content, S(50)) + S(6);
            int spanY = Math.Max(1, Math.Min(MaxSpanY, (int)Math.Ceiling((need + app.Gap) / (double)app.GridY)));
            W = SpanX * app.GridX - app.Gap;
            H = spanY * app.GridY - app.Gap;
            int view = H - titleH - S(4) - S(6);

            // scroll by whole rows: the last position is the first one from which the rest fits
            maxScroll = 0;
            int sum = 0;
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                sum += HeightOf(rows[i]);
                if (sum > view) { maxScroll = i + 1; break; }
            }
            scroll = Math.Max(0, Math.Min(scroll, maxScroll));

            rScan = new Rectangle(W - S(10) - S(56), (titleH - S(18)) / 2, S(56), S(18));
            int y = titleH + S(4);
            bool full = false;
            for (int i = 0; i < rows.Count; i++)
            {
                Row r = rows[i];
                if (i >= scroll && y + HeightOf(r) > H - S(6)) full = true;
                if (i < scroll || full) { r.R = Rectangle.Empty; continue; }
                r.R = new Rectangle(S(6), y, W - S(12), HeightOf(r));
                y += r.R.Height;
                if (r.Header == null) AddPills(r);
            }
        }

        int HeightOf(Row r) { return r.Header != null ? headerH : rowH; }

        static string Service(int port)
        {
            switch (port) { case 22: return "SSH"; case 5900: return "VNC"; case 3389: return "RDP"; default: return "WEB"; }
        }

        void AddPills(Row r)
        {
            int bw = S(36), bh = S(20), x = r.R.Right - S(6), y = r.R.Y + (r.R.Height - bh) / 2;
            if (r.Found != null)
            {
                Pill b = new Pill(); b.Row = r; b.Add = true; b.Text = "+ Pin"; b.R = new Rectangle(x - S(46), y, S(46), bh);
                pills.Add(b);
                return;
            }
            for (int i = Lan.Services.Length - 1; i >= 0; i--)
            {
                int p = Lan.Services[i];
                if (!r.Def.Ports.Contains(p)) continue;
                if (p == 443 && r.Def.Ports.Contains(80)) continue; // one web button is enough
                Pill b = new Pill(); b.Row = r; b.Port = p; b.Text = Service(p); b.R = new Rectangle(x - bw, y, bw, bh);
                pills.Add(b);
                x -= bw + S(4);
            }
        }

        void Relayout() { hot = null; hotRow = null; ComputeLayout(); Redraw(); }

        // The saved place is where the user (or the first run) put it; while scan results make the zone taller it may
        // be nudged up to stay on screen, without changing that place.
        Point Position()
        {
            if (dragging) return dragPos;
            if (app.Cfg.RadarX == FenceDef.Unplaced)
            {
                Point f = app.FreeSpot(SpanX, 4, false);
                app.Cfg.RadarX = f.X; app.Cfg.RadarY = f.Y;
                app.Save();
            }
            return app.Snap(app.Cfg.RadarX, app.Cfg.RadarY, W, H);
        }

        // ---------- drawing
        static string GlyphOf(string kind)
        {
            switch (kind)
            {
                case "pi": return "";
                case "industrial": return "";
                case "camera": return "";
                case "pc": return "";
                case "router": return "";
                case "phone": return "";
                default: return "";
            }
        }

        void DrawPill(Graphics g, Rectangle r, string text, Color c, bool isHot, bool enabled)
        {
            using (GraphicsPath p = MediaWidget.Round(r, r.Height / 2f))
            {
                using (Brush b = new SolidBrush(Color.FromArgb(isHot ? 110 : 40, c))) g.FillPath(b, p);
                using (Pen pen = new Pen(Color.FromArgb(enabled ? 170 : 60, c))) g.DrawPath(pen, p);
            }
            using (StringFormat sf = new StringFormat())
            using (Brush b = new SolidBrush(Color.FromArgb(enabled ? 240 : 110, 255, 255, 255)))
            {
                sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center; sf.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawString(text, pillFont, b, r, sf);
            }
        }

        void DrawRadarIcon(Graphics g)
        {
            float d = S(16), x = S(9), y = (titleH - d) / 2f;
            using (Pen p = new Pen(Color.FromArgb(200, Accent), Math.Max(1f, scale)))
            {
                g.DrawEllipse(p, x, y, d, d);
                g.DrawEllipse(p, x + d * 0.3f, y + d * 0.3f, d * 0.4f, d * 0.4f);
            }
            float angle = scanning ? (Environment.TickCount & 0x7FFFFFFF) % 1500 * 0.24f : 300;
            using (Brush b = new SolidBrush(Color.FromArgb(150, Accent))) g.FillPie(b, x, y, d, d, angle, 55);
        }

        Bitmap Render()
        {
            Bitmap bmp = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            using (StringFormat one = new StringFormat())
            using (Brush dim = new SolidBrush(Color.FromArgb(170, 255, 255, 255)))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                one.FormatFlags = StringFormatFlags.NoWrap; one.Trimming = StringTrimming.EllipsisCharacter; one.LineAlignment = StringAlignment.Center;

                using (GraphicsPath gp = MediaWidget.Round(new RectangleF(0.5f, 0.5f, W - 1.5f, H - 1.5f), S(8)))
                {
                    using (Brush b = new SolidBrush(Color.FromArgb(185, 14, 22, 30))) g.FillPath(b, gp);
                    g.SetClip(gp);
                    using (Brush b = new SolidBrush(Color.FromArgb(110, 0, 0, 0))) g.FillRectangle(b, 0, 0, W, titleH);
                    if (scanning)
                        using (Brush b = new SolidBrush(Accent)) g.FillRectangle(b, 0, titleH - S(2), W * progress, S(2));
                    g.ResetClip();
                    using (Pen p = new Pen(Color.FromArgb(70, 255, 255, 255))) g.DrawPath(p, gp);
                }

                // title
                DrawRadarIcon(g);
                g.DrawString("Device Radar", headFont, Brushes.White, new RectangleF(S(30), 0, S(110), titleH), one);
                int online = app.Cfg.Devices.FindAll(d => StateOf(d).Online).Count;
                one.Alignment = StringAlignment.Far;
                string status = scanning ? "scanning the network" : message.Length > 0 ? message
                    : app.Cfg.Devices.Count > 0 ? online + " of " + app.Cfg.Devices.Count + " online" : "";
                g.DrawString(status, smallFont, dim, new RectangleF(S(140), 0, rScan.X - S(8) - S(140), titleH), one);
                one.Alignment = StringAlignment.Near;
                DrawPill(g, rScan, scanning ? (int)(progress * 100) + "%" : found != null ? "Done" : "Scan", Accent, hotScan && !scanning, !scanning);

                if (rows.Count == 0)
                    using (StringFormat c = new StringFormat())
                    {
                        c.Alignment = StringAlignment.Center; c.LineAlignment = StringAlignment.Center;
                        g.DrawString(scanning ? "Looking for devices..." : "No devices yet. Click Scan to look around your\nnetwork, or right-click to add one by address.",
                            smallFont, dim, new RectangleF(S(10), titleH, W - S(20), H - titleH), c);
                    }

                foreach (Row r in rows) if (!r.R.IsEmpty) DrawRow(g, r, one, dim);
                foreach (Pill b in pills)
                    DrawPill(g, b.R, b.Text, b.Add ? Accent : Color.White, b == hot, b.Add || StateOf(b.Row.Def).Online);

                if (maxScroll > 0) // slim scroll bar
                {
                    float track = H - titleH - S(12), th = Math.Max(S(16), track * (rows.Count - maxScroll) / rows.Count);
                    using (Brush b = new SolidBrush(Color.FromArgb(90, 255, 255, 255)))
                        g.FillRectangle(b, W - S(5), titleH + S(6) + (track - th) * scroll / maxScroll, S(3), th);
                }
            }
            return bmp;
        }

        void DrawRow(Graphics g, Row r, StringFormat one, Brush dim)
        {
            if (r.Header != null)
            {
                using (Pen p = new Pen(Color.FromArgb(45, 255, 255, 255))) g.DrawLine(p, r.R.X + S(4), r.R.Y + S(3), r.R.Right - S(4), r.R.Y + S(3));
                using (Brush b = new SolidBrush(Accent)) g.DrawString(r.Header, smallFont, b, new RectangleF(r.R.X + S(4), r.R.Y + S(4), r.R.Width, headerH - S(4)), one);
                return;
            }
            if (r == hotRow)
                using (GraphicsPath p = MediaWidget.Round(Rectangle.Inflate(r.R, 0, -S(1)), S(5)))
                using (Brush b = new SolidBrush(Color.FromArgb(28, 255, 255, 255))) g.FillPath(b, p);

            string name, line, kind; bool up; Color dot;
            if (r.Def != null)
            {
                State s = StateOf(r.Def);
                name = r.Def.Name; kind = r.Def.Kind; up = s.Online;
                dot = !s.Known ? Color.FromArgb(255, 150, 160, 170) : up ? Good : Bad;
                line = r.Def.Host + "  ·  " + (!s.Known ? "checking..." : up ? Latency(s.Ms)
                    : s.Replaced ? "address taken by another device"
                    : s.LastSeen == DateTime.MinValue ? "offline" : "offline since " + s.LastSeen.ToString("HH:mm"));
            }
            else
            {
                name = r.Found.Name; kind = r.Found.Kind; up = true; dot = Color.Empty;
                line = r.Found.Ip;
                if (r.Found.Vendor.Length > 0 && r.Found.Vendor != name) line += "  ·  " + r.Found.Vendor;
                List<string> sv = new List<string>();
                foreach (int p in Lan.Services) if (r.Found.Ports.Contains(p) && !sv.Contains(Service(p))) sv.Add(Service(p));
                if (sv.Count > 0) line += "  ·  " + string.Join(" ", sv);
            }

            Rectangle ic = new Rectangle(r.R.X + S(4), r.R.Y, S(30), r.R.Height);
            using (StringFormat c = new StringFormat())
            using (Brush b = new SolidBrush(Color.FromArgb(up ? 230 : 110, 255, 255, 255)))
            {
                c.Alignment = StringAlignment.Center; c.LineAlignment = StringAlignment.Center;
                g.DrawString(GlyphOf(kind), iconFont, b, ic, c);
            }
            if (!dot.IsEmpty)
            {
                RectangleF dr = new RectangleF(ic.Right - S(9), ic.Y + ic.Height / 2f + S(4), S(8), S(8));
                using (Brush b = new SolidBrush(Color.FromArgb(255, 14, 22, 30))) g.FillEllipse(b, RectangleF.Inflate(dr, S(1.5f), S(1.5f)));
                if (dot != Bad) using (Brush b = new SolidBrush(dot)) g.FillEllipse(b, dr);
                else using (Pen p = new Pen(dot, 1.6f * scale)) g.DrawEllipse(p, dr); // hollow = offline, readable without colour
            }

            int left = ic.Right + S(6), right = r.R.Right - S(6);
            foreach (Pill b in pills) if (b.Row == r) right = Math.Min(right, b.R.X - S(6));
            using (Brush nb = new SolidBrush(Color.FromArgb(up ? 255 : 150, 255, 255, 255)))
                g.DrawString(name, nameFont, nb, new RectangleF(left, r.R.Y + S(3), right - left, S(19)), one);
            g.DrawString(line, smallFont, dim, new RectangleF(left, r.R.Y + S(21), right - left, S(17)), one);
        }

        static string Latency(int ms) { return ms < 0 ? "online" : ms == 0 ? "<1 ms" : ms + " ms"; }

        void Redraw()
        {
            if (!IsHandleCreated) return;
            using (Bitmap bmp = Render())
            {
                Layered.Present(Handle, bmp, Position());
            }
        }

        // ---------- opening a connection
        static void Run(string exe, string args)
        {
            try { Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show("Cannot start " + exe + "\n\n" + ex.Message, "Device Radar"); }
        }

        static string VncViewer()
        {
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            foreach (string rel in new string[] { @"TigerVNC\vncviewer.exe", @"RealVNC\VNC Viewer\vncviewer.exe", @"TightVNC\tvnviewer.exe" })
                if (File.Exists(Path.Combine(pf, rel))) return Path.Combine(pf, rel);
            return null;
        }

        void Connect(DeviceDef d, int port)
        {
            if (!Lan.ValidHost(d.Host)) return; // the host goes onto a command line
            switch (port)
            {
                case 5900: OpenVnc(d, true); break;
                case 22:
                    if (!Lan.ValidUser(d.SshUser) && !AskUser(d)) return;
                    Run("cmd.exe", "/k ssh " + d.SshUser + "@" + d.Host); // stays open, so an error can be read
                    break;
                case 3389: Run("mstsc.exe", "/v:" + d.Host); break;
                case 80: Run("http://" + d.Host + "/", ""); break;
                case 443: Run("https://" + d.Host + "/", ""); break;
            }
        }

        // Same as in VNC at home: TigerVNC full screen on the current monitor, logged in with the saved password.
        void OpenVnc(DeviceDef d, bool fullScreen)
        {
            if (!Lan.ValidHost(d.Host)) return;
            string viewer = VncViewer();
            if (viewer == null)
            {
                app.Foreground();
                MessageBox.Show("No VNC viewer found (looked for TigerVNC, RealVNC and TightVNC).", "Device Radar");
                return;
            }
            // Never hand a saved password to a different machine that has taken over the address.
            string now;
            if (!string.IsNullOrEmpty(d.Mac) && Lan.ArpTable().TryGetValue(d.Host, out now) && now != d.Mac)
            {
                app.Foreground();
                MessageBox.Show(d.Host + " is now used by a different device, so " + d.Name + " was not opened.\n\nPress Scan to find its new address.", "Device Radar");
                return;
            }
            try { using (Process.Start(VncStart(viewer, d.Host, SavedLogin.Find(d.Mac, d.Host), fullScreen))) { } }
            catch (Exception ex) { MessageBox.Show("Cannot start " + viewer + "\n\n" + ex.Message, "Device Radar"); }
        }

        static ProcessStartInfo VncStart(string viewer, string host, SavedLogin login, bool fullScreen)
        {
            bool tiger = viewer.IndexOf("TigerVNC", StringComparison.OrdinalIgnoreCase) >= 0;
            ProcessStartInfo psi = new ProcessStartInfo(viewer, (tiger && fullScreen ? "-FullScreen -FullScreenMode=Current " : "") + host);
            psi.UseShellExecute = false;
            psi.EnvironmentVariables.Remove("VNC_USERNAME");
            psi.EnvironmentVariables.Remove("VNC_PASSWORD");
            string password = tiger && login != null ? login.Password() : null;
            if (password != null)
            {
                // TigerVNC logs in with these without asking. Unlike arguments they do not show up in process lists.
                psi.EnvironmentVariables["VNC_USERNAME"] = login.VncUser;
                psi.EnvironmentVariables["VNC_PASSWORD"] = password;
            }
            return psi; // without a saved login the viewer asks for one itself
        }

        bool AskUser(DeviceDef d)
        {
            app.Foreground();
            SavedLogin known = SavedLogin.Find(d.Mac, d.Host);
            string guess = known == null ? "" : known.SshUser.Length > 0 ? known.SshUser : known.VncUser;
            if (guess.Length == 0 && d.Kind == "pi") guess = "pi";
            string u = Microsoft.VisualBasic.Interaction.InputBox("User name for SSH on " + d.Name + ":", "Device Radar",
                Lan.ValidUser(d.SshUser) ? d.SshUser : guess).Trim();
            if (u.Length == 0) return false;
            if (!Lan.ValidUser(u)) { MessageBox.Show("That is not a valid user name.", "Device Radar"); return false; }
            d.SshUser = u;
            app.Save();
            return true;
        }

        void AddByAddress()
        {
            app.Foreground();
            string h = Microsoft.VisualBasic.Interaction.InputBox("IP address or host name:", "Add device").Trim();
            if (h.Length == 0) return;
            if (!Lan.ValidHost(h)) { MessageBox.Show("\"" + h + "\" is not a valid address or host name.", "Device Radar"); return; }
            string n = Microsoft.VisualBasic.Interaction.InputBox("Name to show:", "Add device", h).Trim();
            DeviceDef d = new DeviceDef(); d.Host = h; d.Name = n.Length > 0 ? n : h;
            app.Cfg.Devices.Add(d);
            app.Save();
            Relayout();
            Check(d);
        }

        void Rename(DeviceDef d)
        {
            app.Foreground();
            string n = Microsoft.VisualBasic.Interaction.InputBox("Device name:", "Rename device", d.Name).Trim();
            if (n.Length == 0) return;
            d.Name = n; app.Save(); Relayout();
        }

        // ---------- mouse
        Row RowAt(Point p) { return rows.Find(r => r.Header == null && r.R.Contains(p)); }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                Point c = Cursor.Position;
                dragPos = new Point(dragFrom.X + c.X - dragStart.X, dragFrom.Y + c.Y - dragStart.Y);
                Redraw();
                return;
            }
            Pill b = pills.Find(x => x.R.Contains(e.Location)); Row r = RowAt(e.Location); bool s = rScan.Contains(e.Location);
            if (b == hot && r == hotRow && s == hotScan) return;
            hot = b; hotRow = r; hotScan = s;
            Cursor = b != null || s ? Cursors.Hand : Cursors.Default;
            Redraw();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hot == null && hotRow == null && !hotScan) return;
            hot = null; hotRow = null; hotScan = false; Redraw();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            int s = Math.Max(0, Math.Min(maxScroll, scroll - Math.Sign(e.Delta)));
            if (s != scroll) { scroll = s; Relayout(); }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right) { ShowMenu(RowAt(e.Location)); return; }
            if (e.Button != MouseButtons.Left) return;
            if (rScan.Contains(e.Location))
            {
                if (scanning) return;
                if (found != null) { found = null; scroll = 0; Relayout(); } else Scan();
                return;
            }
            Pill b = pills.Find(x => x.R.Contains(e.Location));
            if (b != null) { if (b.Add) Pin(b.Row.Found); else Connect(b.Row.Def, b.Port); return; }
            if (e.Y < titleH)
            {
                dragFrom = dragPos = Position();
                dragStart = Cursor.Position;
                dragging = true; Capture = true;
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging) return;
            dragging = false; Capture = false;
            if (dragPos != dragFrom)
            {
                Point p = app.Snap(dragPos.X, dragPos.Y, W, H);
                app.Cfg.RadarX = p.X; app.Cfg.RadarY = p.Y;
                app.Save();
            }
            Redraw();
        }

        void ShowMenu(Row r)
        {
            ContextMenuStrip m = new ContextMenuStrip();
            if (r != null)
            {
                DeviceDef d = r.Def; FoundDevice f = r.Found;
                string ip = d != null ? d.Host : f.Ip;
                if (d != null)
                {
                    foreach (int port in Lan.Services)
                    {
                        int p = port;
                        if (d.Ports.Contains(p)) m.Items.Add("Open " + Service(p) + (p == 443 ? " (https)" : ""), null, delegate { Connect(d, p); });
                    }
                    if (d.Ports.Contains(5900)) m.Items.Add("Open VNC in a window", null, delegate { OpenVnc(d, false); });
                    if (d.Ports.Contains(22)) m.Items.Add("SSH user name...", null, delegate { AskUser(d); });
                    m.Items.Add("Rename...", null, delegate { Rename(d); });
                    m.Items.Add("Check for services again", null, delegate { d.Ports.Clear(); StateOf(d).Probed = false; Check(d); });
                }
                else m.Items.Add("Pin to radar", null, delegate { Pin(f); });
                m.Items.Add("Copy address", null, delegate { try { Clipboard.SetText(ip); } catch (ExternalException) { } });
                if (d != null) m.Items.Add("Remove from radar", null, delegate { app.Cfg.Devices.Remove(d); states.Remove(d); app.Save(); Relayout(); });
                m.Items.Add(new ToolStripSeparator());
            }
            m.Items.Add("Scan network", null, delegate { Scan(); }).Enabled = !scanning;
            m.Items.Add("Add device by address...", null, delegate { AddByAddress(); });
            m.Items.Add("Hide Device Radar", null, delegate { app.SetRadar(false); });
            m.Items.Add(new ToolStripSeparator());
            app.AppendGlobalItems(m.Items);
            m.Closed += delegate { app.Later(delegate { m.Dispose(); }); };
            app.Foreground();
            m.Show(Cursor.Position);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                checkTimer.Dispose(); animTimer.Dispose();
                headFont.Dispose(); nameFont.Dispose(); smallFont.Dispose(); pillFont.Dispose(); iconFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
