// NetBubble.cs - a connection indicator in the top-right grid cell of the desktop.
// Collapsed it is just a round Wi-Fi/LAN icon whose colour tells the state. When the connection changes it
// expands into a pill ("Connection established to / Wi-Fi: name"), then collapses back to the icon.
// State comes from Windows' own connectivity check (NCSI); the app itself sends nothing over the network.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Forms;
using global::Windows.Networking.Connectivity;

namespace DesktopFences
{
    // Ordered from worst to best: going down is debounced, going up is announced at once.
    enum NetState { Offline, Checking, Local, Portal, Online }
    enum NetKind { None, Wifi, Lan, Cellular, Other }

    class NetSnapshot
    {
        public NetState State;
        public NetKind Kind;
        public string Name = "";
        public string Also = "";   // a second connection worth mentioning, e.g. "LAN (no internet)"
        public string Network { get { return Kind + "|" + Name; } }
        public string Key { get { return State + "|" + Network; } }

        public static string KindName(NetKind k)
        {
            switch (k)
            {
                case NetKind.Wifi: return "Wi-Fi";
                case NetKind.Lan: return "LAN";
                case NetKind.Cellular: return "Cellular";
                default: return "Network";
            }
        }

        public string Headline
        {
            get
            {
                switch (State)
                {
                    case NetState.Online: return "Connection established to";
                    case NetState.Portal: return "Sign-in may be required on";
                    case NetState.Local: return "No internet access on";
                    case NetState.Checking: return "Connecting to";
                    default: return "Not connected";
                }
            }
        }

        public string Detail
        {
            get { return State == NetState.Offline ? "No Wi-Fi or LAN connection" : KindName(Kind) + ": " + Name; }
        }
    }

    // ------------------------------------------------------------------ reading the connection
    static class NetProbe
    {
        public static NetSnapshot Read()
        {
            Dictionary<Guid, string> alias = new Dictionary<Guid, string>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                Guid id;
                if (Guid.TryParse(ni.Id, out id)) alias[id] = ni.Name;
            }

            // The profile Windows routes internet traffic through wins; with none, the best connected one.
            ConnectionProfile inet = NetworkInformation.GetInternetConnectionProfile();
            Guid inetId = AdapterId(inet);
            List<ConnectionProfile> all = new List<ConnectionProfile>(NetworkInformation.GetConnectionProfiles());
            if (inet != null && !all.Exists(p => AdapterId(p) == inetId)) all.Add(inet);

            ConnectionProfile best = null; int bestRank = -1;
            List<ConnectionProfile> live = new List<ConnectionProfile>();
            foreach (ConnectionProfile p in all)
            {
                Guid id = AdapterId(p);
                if (id == Guid.Empty) continue;
                NetworkConnectivityLevel lv = p.GetNetworkConnectivityLevel();
                if (lv == NetworkConnectivityLevel.None) continue; // saved but not connected
                bool main = inet != null && id == inetId;
                if (!main && Alias(alias, id).StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase)) continue; // WSL, Hyper-V
                live.Add(p);
                int rank = (int)lv * 10 + (main ? 5 : 0) + (KindOf(p) == NetKind.Lan ? 1 : 0);
                if (rank > bestRank) { bestRank = rank; best = p; }
            }

            NetSnapshot s = new NetSnapshot();
            if (best == null) return s;
            s.Kind = KindOf(best);
            s.State = StateOf(best);
            s.Name = NameOf(best, s.Kind, s.State, Alias(alias, AdapterId(best)));
            foreach (ConnectionProfile p in live)
            {
                NetKind k = KindOf(p);
                if (p == best || k == s.Kind) continue;
                s.Also = NetSnapshot.KindName(k) + (StateOf(p) == NetState.Online ? "" : " (no internet)");
                break;
            }
            return s;
        }

        static Guid AdapterId(ConnectionProfile p)
        {
            NetworkAdapter a = p == null ? null : p.NetworkAdapter;
            return a == null ? Guid.Empty : a.NetworkAdapterId;
        }

        static string Alias(Dictionary<Guid, string> alias, Guid id)
        {
            string n;
            return alias.TryGetValue(id, out n) ? n : "";
        }

        static NetKind KindOf(ConnectionProfile p)
        {
            if (p.IsWlanConnectionProfile) return NetKind.Wifi;
            if (p.IsWwanConnectionProfile) return NetKind.Cellular;
            return p.NetworkAdapter != null && p.NetworkAdapter.IanaInterfaceType == 6 ? NetKind.Lan : NetKind.Other;
        }

        static NetState StateOf(ConnectionProfile p)
        {
            switch (p.GetNetworkConnectivityLevel())
            {
                case NetworkConnectivityLevel.InternetAccess: return NetState.Online;
                case NetworkConnectivityLevel.ConstrainedInternetAccess: return NetState.Portal;
                case NetworkConnectivityLevel.LocalAccess: return NetState.Local;
                default: return NetState.Offline;
            }
        }

        static string NameOf(ConnectionProfile p, NetKind kind, NetState st, string alias)
        {
            string n = p.ProfileName ?? "";
            if (kind == NetKind.Wifi) return WifiName(AdapterId(p), n);
            // Without internet Windows calls a wired network "Unidentified network"; the adapter name says more.
            if (n.Length == 0 || (st != NetState.Online && alias.Length > 0)) n = alias;
            return n.Length == 0 ? "unknown" : n;
        }

        // Windows numbers networks it has seen before ("Home 2"). Asking for the real SSID needs the location
        // permission, so compare with the saved Wi-Fi profiles instead: those carry the original name.
        static string WifiName(Guid adapter, string label)
        {
            int sp = label.LastIndexOf(' ');
            int num;
            if (sp <= 0 || !int.TryParse(label.Substring(sp + 1), out num)) return label;
            List<string> saved = SavedWifi(adapter);
            string bare = label.Substring(0, sp);
            return !saved.Contains(label) && saved.Contains(bare) ? bare : label;
        }

        [DllImport("wlanapi.dll")] static extern int WlanOpenHandle(int ver, IntPtr res, out int negotiated, out IntPtr h);
        [DllImport("wlanapi.dll")] static extern int WlanCloseHandle(IntPtr h, IntPtr res);
        [DllImport("wlanapi.dll")] static extern int WlanGetProfileList(IntPtr h, ref Guid iface, IntPtr res, out IntPtr list);
        [DllImport("wlanapi.dll")] static extern void WlanFreeMemory(IntPtr p);

        static List<string> SavedWifi(Guid adapter)
        {
            List<string> r = new List<string>();
            IntPtr h = IntPtr.Zero, list = IntPtr.Zero; int v;
            try
            {
                if (WlanOpenHandle(2, IntPtr.Zero, out v, out h) != 0) return r;
                if (WlanGetProfileList(h, ref adapter, IntPtr.Zero, out list) != 0) return r;
                int n = Marshal.ReadInt32(list);
                for (int i = 0; i < n; i++) // WLAN_PROFILE_INFO = WCHAR[256] name + DWORD flags, after an 8-byte header
                    r.Add(Marshal.PtrToStringUni(new IntPtr(list.ToInt64() + 8 + i * 516L)));
            }
            catch (DllNotFoundException) { } // no Wi-Fi service on this machine
            finally
            {
                if (list != IntPtr.Zero) WlanFreeMemory(list);
                if (h != IntPtr.Zero) WlanCloseHandle(h, IntPtr.Zero);
            }
            return r;
        }
    }

    // ------------------------------------------------------------------ the bubble
    class NetBubble : Form
    {
        readonly App app;
        readonly IntPtr owner;
        readonly float scale;
        readonly Font iconFont, headFont, nameFont, badgeFont;
        readonly Timer tick, anim;
        readonly Stopwatch clock = Stopwatch.StartNew();
        readonly NetworkStatusChangedEventHandler onChange;
        bool subscribed;

        const int AnimMs = 280, ShowMs = 4500, ShowBadMs = 7000, GraceMs = 10000, DebounceMs = 1500;

        static NetSnapshot known;     // survives a rebuild of the widget, so it does not announce the same thing twice
        NetSnapshot cur = known;
        volatile bool dirty = true;   // set from a Windows callback thread
        bool reading, hover, raised;
        long lastRead = -100000, checkingSince = -1, pendingSince, closeAt = -1;
        string pendingKey;

        float open, from; bool wantOpen; long animStart;
        int D, M, textW;              // icon diameter, margin for the glow, current text width

        public NetBubble(App app, IntPtr owner)
        {
            this.app = app; this.owner = owner; scale = app.Scale;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            iconFont = new Font(MediaWidget.IconFontName(), 14f * scale, FontStyle.Regular, GraphicsUnit.Point);
            headFont = new Font("Segoe UI", 8f * scale, FontStyle.Regular, GraphicsUnit.Point);
            nameFont = new Font("Segoe UI Semibold", 10f * scale, FontStyle.Regular, GraphicsUnit.Point);
            badgeFont = new Font("Segoe UI", 7f * scale, FontStyle.Bold, GraphicsUnit.Point);
            D = S(44); M = S(6);
            MeasureText();

            onChange = delegate { dirty = true; };
            tick = new Timer(); tick.Interval = 250; tick.Tick += delegate { Tick(); };
            anim = new Timer(); anim.Interval = 15; anim.Tick += delegate { Animate(); };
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
            if (owner != IntPtr.Zero) Native.SetWindowLongPtr(Handle, -8 /*owner*/, owner);
            Lower();
            Redraw();
            NetworkInformation.NetworkStatusChanged += onChange; subscribed = true;
            tick.Start();
        }

        // ---------- z-order: lives on the desktop; an announcement floats above the open apps, then sinks back
        [StructLayout(LayoutKind.Sequential)] struct RECT { public int left, top, right, bottom; }
        [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);

        // Windows' own "busy" state (2) is not usable here: a transparent full-screen overlay such as NVIDIA's
        // keeps it on all the time. So look at whether the window in use really covers the whole screen.
        static bool FullScreenAppActive()
        {
            int st;
            if (SHQueryUserNotificationState(out st) == 0 && (st == 3 /*D3D full screen*/ || st == 4 /*presentation*/)) return true;
            IntPtr h = GetForegroundWindow(); RECT r;
            if (h == IntPtr.Zero || h == GetShellWindow() || !GetWindowRect(h, out r)) return false;
            Rectangle s = Screen.PrimaryScreen.Bounds;
            return r.left <= s.Left && r.top <= s.Top && r.right >= s.Right && r.bottom >= s.Bottom;
        }

        void Raise()
        {
            if (FullScreenAppActive()) return; // stay out of the way of games, videos and presentations
            raised = true;
            Native.SetWindowPos(Handle, (IntPtr)(-1) /*HWND_TOPMOST*/, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | 0x200 /*NOOWNERZORDER: leave the desktop where it is*/);
        }

        void Lower()
        {
            raised = false;
            Native.SetWindowPos(Handle, (IntPtr)1 /*HWND_BOTTOM*/, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        // ---------- following the connection
        async void Tick()
        {
            long now = clock.ElapsedMilliseconds;
            if (closeAt >= 0 && now >= closeAt && !hover) { closeAt = -1; SetOpen(false); }
            if (lastPos != CornerPos()) Redraw(); // resolution or taskbar changed

            bool unsettled = pendingKey != null || (cur != null && cur.State == NetState.Checking);
            if (reading || !(dirty || now - lastRead >= (unsettled ? 500 : 5000))) return;
            reading = true; dirty = false; lastRead = now;
            try
            {
                NetSnapshot s = await Task.Run(() => NetProbe.Read());
                if (!IsDisposed) Apply(s, clock.ElapsedMilliseconds);
            }
            catch { } // adapters can vanish while they are being read; the next round gets it right
            finally { reading = false; }
        }

        void Apply(NetSnapshot s, long now)
        {
            // A network that just came up has no internet for a few seconds while Windows checks it.
            if (s.State == NetState.Local)
            {
                bool fresh = cur == null || cur.State == NetState.Offline || cur.State == NetState.Checking || cur.Network != s.Network;
                if (fresh)
                {
                    if (checkingSince < 0) checkingSince = now;
                    if (now - checkingSince < GraceMs) s.State = NetState.Checking;
                }
            }
            if (s.State != NetState.Checking) checkingSince = -1;

            if (cur != null && s.Key == cur.Key)
            {
                pendingKey = null;
                if (s.Also != cur.Also) { cur = known = s; Redraw(); }
                return;
            }

            // Short drops (roaming, switching networks) are not worth an alarm.
            bool worse = cur == null ? s.State == NetState.Offline : s.State < cur.State;
            if (worse)
            {
                if (pendingKey != s.Key) { pendingKey = s.Key; pendingSince = now; return; }
                if (now - pendingSince < DebounceMs) return;
            }
            pendingKey = null;
            cur = known = s;
            MeasureText();
            if (s.State == NetState.Checking) { StartAnim(); Redraw(); } // only the icon pulses until the result is known
            else Announce(s.State == NetState.Online ? ShowMs : ShowBadMs);
        }

        void Announce(int ms)
        {
            Raise();
            closeAt = clock.ElapsedMilliseconds + ms;
            SetOpen(true);
        }

        // ---------- animation
        void SetOpen(bool v)
        {
            wantOpen = v;
            from = open;
            animStart = clock.ElapsedMilliseconds;
            StartAnim();
        }

        void StartAnim() { if (!anim.Enabled) anim.Start(); }

        void Animate()
        {
            float t = Math.Min(1f, (clock.ElapsedMilliseconds - animStart) / (float)AnimMs);
            float ease = 1 - (1 - t) * (1 - t) * (1 - t);
            open = from + ((wantOpen ? 1f : 0f) - from) * ease;
            if (t >= 1f)
            {
                if (!wantOpen && raised) Lower();
                if (cur == null || cur.State != NetState.Checking) anim.Stop();
            }
            Redraw();
        }

        // ---------- drawing
        static Color ColorOf(NetSnapshot s)
        {
            if (s == null) return Color.FromArgb(255, 160, 170, 180);
            switch (s.State)
            {
                case NetState.Online: return Color.FromArgb(255, 52, 211, 120);
                case NetState.Portal:
                case NetState.Local: return Color.FromArgb(255, 255, 184, 64);
                case NetState.Checking: return Color.FromArgb(255, 90, 170, 255);
                default: return Color.FromArgb(255, 255, 99, 99);
            }
        }

        static string GlyphOf(NetSnapshot s)
        {
            switch (s == null ? NetKind.None : s.Kind)
            {
                case NetKind.Wifi: return "";
                case NetKind.Lan: return "";
                case NetKind.Cellular: return "";
                default: return ""; // globe
            }
        }

        string Detail { get { return cur == null ? "" : cur.Detail; } }
        string Extra { get { return cur == null || cur.Also.Length == 0 ? "" : "   + " + cur.Also; } }

        void MeasureText()
        {
            if (cur == null) { textW = 0; return; }
            using (Bitmap t = new Bitmap(1, 1))
            using (Graphics g = Graphics.FromImage(t))
            {
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                float w = Math.Max(g.MeasureString(cur.Headline, headFont).Width,
                                   g.MeasureString(Detail, nameFont).Width + g.MeasureString(Extra, headFont).Width);
                textW = Math.Min(S(340), (int)Math.Ceiling(w) + S(4));
            }
        }

        int PillW { get { return D + (int)Math.Round(open * (textW + S(16))); } }

        // The icon sits in the middle of the top-right grid cell, like a desktop icon; the pill grows to the left.
        Point CornerPos()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int cols = Math.Max(1, wa.Width / app.GridX);
            int right = wa.Left + cols * app.GridX - (app.GridX - D) / 2;
            return new Point(right - PillW - M, wa.Top + (app.GridY - D) / 2 - M);
        }

        Point lastPos = new Point(int.MinValue, 0);

        Bitmap Render()
        {
            int pw = PillW, w = pw + 2 * M, h = D + 2 * M;
            Color c = ColorOf(cur);
            Bitmap bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                // soft glow: stronger while open, breathing while connecting
                float glow = 0.25f + 0.55f * open;
                if (cur != null && cur.State == NetState.Checking)
                    glow = 0.35f + 0.5f * (float)(0.5 + 0.5 * Math.Sin(clock.ElapsedMilliseconds / 260.0));
                for (int i = M; i >= 1; i--)
                    using (GraphicsPath gp = MediaWidget.Round(new RectangleF(M - i, M - i, pw + 2 * i, D + 2 * i), D / 2f + i))
                    using (Brush b = new SolidBrush(Color.FromArgb((int)(glow * 90 / M), c))) g.FillPath(b, gp);

                RectangleF body = new RectangleF(M + 0.5f, M + 0.5f, pw - 1f, D - 1f);
                using (GraphicsPath gp = MediaWidget.Round(body, D / 2f))
                {
                    int solid = hover ? 225 : 185 + (int)(45 * open); // more opaque when it floats over other windows
                    using (Brush b = new SolidBrush(Color.FromArgb(solid, 16, 22, 30))) g.FillPath(b, gp);
                    using (Pen p = new Pen(Color.FromArgb(200, c), Math.Max(1f, 1.5f * scale))) g.DrawPath(p, gp);
                }

                // icon, always at the right end so it never moves
                Rectangle ic = new Rectangle(M + pw - D, M, D, D);
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                    RectangleF ir = ic; ir.Offset(0, S(1));
                    using (Brush b = new SolidBrush(c)) g.DrawString(GlyphOf(cur), iconFont, b, ir, sf);

                    // a badge as well, so the state does not depend on telling colours apart
                    string badge = cur == null ? null : cur.State == NetState.Offline ? "×"
                        : cur.State == NetState.Local || cur.State == NetState.Portal ? "!" : null;
                    if (badge != null)
                    {
                        RectangleF br = new RectangleF(ic.Right - S(17), ic.Bottom - S(17), S(13), S(13));
                        using (Brush b = new SolidBrush(c)) g.FillEllipse(b, br);
                        br.Offset(S(0.5f), 0);
                        using (Brush b = new SolidBrush(Color.FromArgb(255, 20, 20, 20))) g.DrawString(badge, badgeFont, b, br, sf);
                    }
                }

                // text fades in during the second half of the expansion
                int a = (int)(255 * Math.Max(0f, Math.Min(1f, (open - 0.45f) / 0.55f)));
                if (a > 0 && cur != null)
                {
                    g.SetClip(new Rectangle(M + S(8), M, Math.Max(0, pw - D - S(8)), D));
                    using (StringFormat sf = new StringFormat())
                    using (Brush dim = new SolidBrush(Color.FromArgb(a * 185 / 255, 255, 255, 255)))
                    using (Brush full = new SolidBrush(Color.FromArgb(a, 255, 255, 255)))
                    {
                        sf.FormatFlags = StringFormatFlags.NoWrap; sf.Trimming = StringTrimming.EllipsisCharacter;
                        sf.LineAlignment = StringAlignment.Center;
                        float x = ic.X - textW, exW = Extra.Length == 0 ? 0 : g.MeasureString(Extra, headFont).Width;
                        float nameW = Math.Min(textW - exW, g.MeasureString(Detail, nameFont).Width + 1);
                        g.DrawString(cur.Headline, headFont, dim, new RectangleF(x, M + S(5), textW, S(16)), sf);
                        g.DrawString(Detail, nameFont, full, new RectangleF(x, M + S(19), nameW, S(20)), sf);
                        if (exW > 0) g.DrawString(Extra, headFont, dim, new RectangleF(x + nameW, M + S(20), exW + 1, S(20)), sf);
                    }
                    g.ResetClip();
                }
            }
            return bmp;
        }

        void Redraw()
        {
            if (!IsHandleCreated) return;
            using (Bitmap bmp = Render())
            {
                IntPtr screen = Native.GetDC(IntPtr.Zero);
                IntPtr mem = Native.CreateCompatibleDC(screen);
                IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
                IntPtr old = Native.SelectObject(mem, hbmp);
                Native.SIZE size = new Native.SIZE(); size.cx = bmp.Width; size.cy = bmp.Height;
                Native.POINT src = new Native.POINT();
                Native.BLENDFUNCTION bf = new Native.BLENDFUNCTION();
                bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1;
                Point p = CornerPos();
                IntPtr dst = Marshal.AllocHGlobal(8);
                try
                {
                    Marshal.WriteInt32(dst, 0, p.X); Marshal.WriteInt32(dst, 4, p.Y);
                    Native.UpdateLayeredWindow(Handle, screen, dst, ref size, mem, ref src, 0, ref bf, 2);
                    lastPos = p;
                }
                finally { Marshal.FreeHGlobal(dst); }
                Native.SelectObject(mem, old);
                Native.DeleteObject(hbmp);
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // ---------- mouse: click to peek / collapse; stays open while the pointer is on it
        protected override void OnMouseEnter(EventArgs e)
        {
            base.OnMouseEnter(e);
            hover = true; Cursor = Cursors.Hand; Redraw();
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            hover = false;
            if (closeAt >= 0) closeAt = Math.Max(closeAt, clock.ElapsedMilliseconds + 800);
            Redraw();
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right) { ShowMenu(); return; }
            if (e.Button != MouseButtons.Left || cur == null) return;
            if (wantOpen) { closeAt = -1; SetOpen(false); }
            else { dirty = true; MeasureText(); closeAt = clock.ElapsedMilliseconds + ShowMs; SetOpen(true); }
        }

        static void OpenUri(string uri) { try { Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }); } catch { } }

        void ShowMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Items.Add("Choose Wi-Fi network...", null, delegate { OpenUri("ms-availablenetworks:"); });
            m.Items.Add("Network settings...", null, delegate { OpenUri("ms-settings:network-status"); });
            m.Items.Add("Hide connection bubble", null, delegate { app.SetNetBubble(false); });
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
                if (subscribed) { NetworkInformation.NetworkStatusChanged -= onChange; subscribed = false; }
                tick.Dispose(); anim.Dispose();
                iconFont.Dispose(); headFont.Dispose(); nameFont.Dispose(); badgeFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
