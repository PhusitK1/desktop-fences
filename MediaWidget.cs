// MediaWidget.cs - a "now playing" zone pinned to the bottom-right grid cells of the desktop.
// Track info and controls come from Windows' media session API (SMTC), which Spotify (app or web),
// browsers and most players publish to. The bars are a live spectrum of what the speakers play.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.IO;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using global::Windows.Media.Control;
using global::Windows.Storage.Streams;

namespace DesktopFences
{
    class MediaWidget : Form
    {
        readonly App app;
        readonly IntPtr owner;
        readonly float scale;
        public const int SpanX = 5, SpanY = 2; // size in desktop-grid cells
        public int W, H;

        readonly Font headFont, songFont, artistFont, smallFont, iconFont, iconFontBig, smallIconFont;
        readonly Timer frameTimer, pollTimer;
        readonly LoopbackCapture capture = new LoopbackCapture();
        Spectrum spectrum; int spectrumRate, barCount;

        GlobalSystemMediaTransportControlsSessionManager mgr;
        GlobalSystemMediaTransportControlsSession session;
        bool polling, mgrFailed;

        string appId = "", song = "", artist = "", lastKey = "";
        Bitmap art;
        bool hasSession, playing, canPrev, canNext, canShuffle, canRepeat, canSeek, shuffle;
        global::Windows.Media.MediaPlaybackAutoRepeatMode repeat;
        TimeSpan pos, start, length;
        DateTimeOffset posStamp;

        Rectangle rArt, rShuffle, rPrev, rPlay, rNext, rRepeat, rViz, rBar, rBarHit, rTimeL, rTimeR;
        int titleH;

        // ---- sound presets panel: expands upwards (the widget stays pinned to the bottom-right)
        public const int EqSpanY = 2;               // extra grid rows when open
        bool eqOpen; int panel, panelTarget;       // current / target panel height in px
        Rectangle rEqBtn, rEqHead, rCurve;
        readonly Rectangle[] rChips = new Rectangle[Equalizer.Presets.Length];
        bool eqAvailable, eqOk; int eqCheckTick;
        string hot;
        bool needRedraw = true;
        int lastSecond = -1;

        static readonly Color Green = Color.FromArgb(255, 30, 215, 96);

        public MediaWidget(App app, IntPtr owner)
        {
            this.app = app; this.owner = owner; scale = app.Scale;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            headFont = new Font("Segoe UI Semibold", 9f * scale, FontStyle.Regular, GraphicsUnit.Point);
            songFont = new Font("Segoe UI Semibold", 10.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            artistFont = new Font("Segoe UI", 9f * scale, FontStyle.Regular, GraphicsUnit.Point);
            smallFont = new Font("Segoe UI", 7.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            string ico = IconFontName();
            iconFont = new Font(ico, 10.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            iconFontBig = new Font(ico, 12f * scale, FontStyle.Regular, GraphicsUnit.Point);
            smallIconFont = new Font(ico, 7.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            ComputeLayout();
            Size = new Size(W, H);
            CheckEqualizer(true);

            capture.Start();
            frameTimer = new Timer(); frameTimer.Interval = 33; frameTimer.Tick += delegate { Frame(); };
            pollTimer = new Timer(); pollTimer.Interval = 700;
            pollTimer.Tick += delegate
            {
                PinToCorner();
                Poll();
                if (++eqCheckTick % 8 == 0) CheckEqualizer(false); // notice Equalizer APO being installed
            };
        }

        int S(float v) { return (int)Math.Round(v * scale); }

        internal static string IconFontName()
        {
            using (InstalledFontCollection c = new InstalledFontCollection())
                foreach (FontFamily f in c.Families) if (f.Name == "Segoe Fluent Icons") return f.Name;
            return "Segoe MDL2 Assets";
        }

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

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            PinToCorner();
            Redraw();
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (owner != IntPtr.Zero)
            {
                Native.SetWindowLongPtr(Handle, -8 /*owner*/, owner);
                Native.SetWindowPos(Handle, (IntPtr)1 /*HWND_BOTTOM*/, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
            }
            frameTimer.Start();
            pollTimer.Start();
            Poll();
        }

        // ---------- layout & placement
        void ComputeLayout()
        {
            int gap = app.Gap;
            W = SpanX * app.GridX - gap;
            int h0 = SpanY * app.GridY - gap;
            H = h0 + panel;
            titleH = S(26);
            int m = S(12);

            // title-bar EQ button and the (fully opened) presets panel
            rEqBtn = new Rectangle(W - S(10) - S(104), (titleH - S(18)) / 2, S(104), S(18));
            rEqHead = new Rectangle(m, titleH + S(6), W - 2 * m, S(18));
            rCurve = new Rectangle(m, rEqHead.Bottom + S(4), W - 2 * m, S(46));
            int cgap = S(6), ccols = 4;
            int cw = (W - 2 * m - (ccols - 1) * cgap) / ccols, ch = S(26);
            for (int i = 0; i < rChips.Length; i++)
                rChips[i] = new Rectangle(m + (i % ccols) * (cw + cgap), rCurve.Bottom + S(10) + (i / ccols) * (ch + cgap), cw, ch);

            // player, pushed down by however much of the panel is open
            int artSize = Math.Min(S(72), h0 / 2 - S(20));
            rArt = new Rectangle(m, titleH + panel + S(8), artSize, artSize);

            int textX = rArt.Right + S(12), textW = W - textX - m;
            int b = S(28), bp = S(34), sp = S(8);
            int total = b * 4 + bp + sp * 4;
            int x = textX + Math.Max(0, (textW - total) / 2);
            int cy = rArt.Bottom - bp / 2;
            rShuffle = new Rectangle(x, cy - b / 2, b, b); x += b + sp;
            rPrev = new Rectangle(x, cy - b / 2, b, b); x += b + sp;
            rPlay = new Rectangle(x, cy - bp / 2, bp, bp); x += bp + sp;
            rNext = new Rectangle(x, cy - b / 2, b, b); x += b + sp;
            rRepeat = new Rectangle(x, cy - b / 2, b, b);

            int timeW = S(34);
            int barY = H - S(18);
            rBar = new Rectangle(m + timeW + S(4), barY, W - 2 * (m + timeW + S(4)), S(4));
            rBarHit = Rectangle.Inflate(rBar, 0, S(7));
            rTimeL = new Rectangle(m, barY - S(6), timeW, S(16));
            rTimeR = new Rectangle(W - m - timeW, barY - S(6), timeW, S(16));
            int vizTop = rArt.Bottom + S(8);
            rViz = new Rectangle(m, vizTop, W - 2 * m, Math.Max(S(16), barY - S(8) - vizTop));
            barCount = Math.Max(16, rViz.Width / S(9));
        }

        // Always the bottom-right cells of the icon grid on the primary screen; the bottom edge stays put
        // and an open presets panel grows the widget upwards.
        Point CornerPos()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int cols = Math.Max(SpanX, wa.Width / app.GridX), rows = Math.Max(SpanY + EqSpanY, wa.Height / app.GridY);
            int g = app.Gap;
            int x = wa.Left + (cols - SpanX) * app.GridX + g / 2;
            int y = wa.Top + (rows - SpanY) * app.GridY + g / 2 - panel;
            return new Point(x, y);
        }

        Point lastPos = new Point(int.MinValue, 0);

        public void PinToCorner()
        {
            if (!IsHandleCreated) return;
            if (CornerPos() != lastPos) needRedraw = true; // Redraw moves and resizes in one step
        }

        // ---------- equalizer presets
        void CheckEqualizer(bool apply)
        {
            bool avail = Equalizer.ConfigDir() != null;
            if (avail && (apply || !eqAvailable))
                eqOk = Equalizer.Apply(Equalizer.Find(app.Cfg.EqPreset)); // (re)writes our file, makes sure it is included
            if (avail != eqAvailable) needRedraw = true;
            eqAvailable = avail;
        }

        void SelectPreset(EqPreset p)
        {
            app.Cfg.EqPreset = p.Name;
            app.Save();
            eqOk = Equalizer.Apply(p);
            eqAvailable = Equalizer.ConfigDir() != null;
            needRedraw = true;
        }

        void ToggleEq()
        {
            eqOpen = !eqOpen;
            panelTarget = eqOpen ? EqSpanY * app.GridY : 0;
            needRedraw = true;
        }

        void OpenConfigurator()
        {
            string dir = Equalizer.ConfigDir();
            if (dir == null) { Process.Start("https://sourceforge.net/projects/equalizerapo/"); return; }
            string exe = Path.Combine(Path.GetDirectoryName(dir), "Configurator.exe");
            try { Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true }); } catch { }
        }

        // One-time fix when Equalizer APO's config folder is admin-only: let this user modify it (asks UAC).
        void FixEqPermissions()
        {
            string dir = Equalizer.ConfigDir();
            if (dir == null) return;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("icacls.exe",
                    "\"" + dir + "\" /grant \"" + Environment.UserDomainName + "\\" + Environment.UserName + ":(OI)(CI)M\"");
                psi.Verb = "runas"; psi.UseShellExecute = true; psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process pr = Process.Start(psi)) pr.WaitForExit(15000);
            }
            catch { return; } // UAC declined
            CheckEqualizer(true);
        }

        // ---------- media session
        async void Poll()
        {
            if (polling || mgrFailed) return;
            polling = true;
            try
            {
                if (mgr == null)
                {
                    try { mgr = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(); }
                    catch { mgrFailed = true; needRedraw = true; return; }
                }
                GlobalSystemMediaTransportControlsSession s = Pick();
                session = s;
                if (s == null)
                {
                    if (hasSession)
                    {
                        hasSession = false; playing = false; lastKey = ""; song = ""; artist = ""; appId = "";
                        SetArt(null); needRedraw = true;
                    }
                    return;
                }
                hasSession = true;
                appId = s.SourceAppUserModelId ?? "";
                GlobalSystemMediaTransportControlsSessionPlaybackInfo pb = s.GetPlaybackInfo();
                bool pl = pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                if (pl != playing) needRedraw = true;
                playing = pl;
                GlobalSystemMediaTransportControlsSessionPlaybackControls c = pb.Controls;
                canPrev = c.IsPreviousEnabled; canNext = c.IsNextEnabled;
                canShuffle = c.IsShuffleEnabled; canRepeat = c.IsRepeatEnabled; canSeek = c.IsPlaybackPositionEnabled;
                bool sh = pb.IsShuffleActive.HasValue && pb.IsShuffleActive.Value;
                global::Windows.Media.MediaPlaybackAutoRepeatMode rp = pb.AutoRepeatMode.HasValue
                    ? pb.AutoRepeatMode.Value : global::Windows.Media.MediaPlaybackAutoRepeatMode.None;
                if (sh != shuffle || rp != repeat) needRedraw = true;
                shuffle = sh; repeat = rp;

                GlobalSystemMediaTransportControlsSessionTimelineProperties tl = s.GetTimelineProperties();
                start = tl.StartTime; length = tl.EndTime - tl.StartTime; pos = tl.Position; posStamp = tl.LastUpdatedTime;

                GlobalSystemMediaTransportControlsSessionMediaProperties p = await s.TryGetMediaPropertiesAsync().AsTask();
                string key = appId + "|" + p.Title + "|" + p.Artist;
                if (key != lastKey)
                {
                    lastKey = key;
                    song = p.Title ?? "";
                    artist = !string.IsNullOrEmpty(p.Artist) ? p.Artist : (p.AlbumArtist ?? "");
                    Bitmap b = null;
                    if (p.Thumbnail != null) { try { b = await LoadThumb(p.Thumbnail); } catch { } }
                    SetArt(b);
                    needRedraw = true;
                }
            }
            catch { }
            finally { polling = false; }
        }

        GlobalSystemMediaTransportControlsSession Pick()
        {
            string pref = app.Cfg.MediaPreferredApp ?? "";
            GlobalSystemMediaTransportControlsSession best = null;
            if (pref.Length > 0)
            {
                foreach (GlobalSystemMediaTransportControlsSession s in mgr.GetSessions())
                {
                    string id = s.SourceAppUserModelId ?? "";
                    if (id.IndexOf(pref, StringComparison.OrdinalIgnoreCase) >= 0) { best = s; break; }
                }
            }
            return best ?? mgr.GetCurrentSession();
        }

        static async Task<Bitmap> LoadThumb(IRandomAccessStreamReference r)
        {
            using (IRandomAccessStreamWithContentType ras = await r.OpenReadAsync().AsTask())
            using (Stream s = ras.AsStreamForRead())
            {
                MemoryStream ms = new MemoryStream();
                await s.CopyToAsync(ms);
                ms.Position = 0;
                using (Image img = Image.FromStream(ms)) return new Bitmap(img);
            }
        }

        void SetArt(Bitmap b)
        {
            if (art != null) art.Dispose();
            art = b;
        }

        async void Command(Func<GlobalSystemMediaTransportControlsSession, global::Windows.Foundation.IAsyncOperation<bool>> f)
        {
            GlobalSystemMediaTransportControlsSession s = session;
            if (s == null) { OpenPlayer(); return; }
            try { await f(s).AsTask(); } catch { }
            await Task.Delay(200);
            Poll();
        }

        void OpenPlayer()
        {
            try
            {
                using (RegistryKey k = Registry.ClassesRoot.OpenSubKey("spotify"))
                {
                    if (k != null) { Process.Start("spotify:"); return; }
                }
                Process.Start("https://open.spotify.com");
            }
            catch { }
        }

        TimeSpan CurrentPos()
        {
            TimeSpan p = pos - start;
            if (playing && posStamp.Year > 2000)
            {
                TimeSpan d = DateTimeOffset.Now - posStamp;
                if (d > TimeSpan.Zero) p += d;
            }
            if (length > TimeSpan.Zero && p > length) p = length;
            if (p < TimeSpan.Zero) p = TimeSpan.Zero;
            return p;
        }

        static string Fmt(TimeSpan t)
        {
            return t.TotalHours >= 1 ? string.Format("{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
                                     : string.Format("{0}:{1:00}", (int)t.TotalMinutes, t.Seconds);
        }

        string SourceName()
        {
            string id = appId.ToLowerInvariant();
            if (id.Contains("spotify")) return "Spotify";
            if (id.Contains("chrome")) return "Chrome";
            if (id.Contains("msedge")) return "Edge";
            if (id.Contains("firefox")) return "Firefox";
            if (id.Length == 0) return "";
            string n = appId;
            int bang = n.LastIndexOf('!'); if (bang >= 0) n = n.Substring(bang + 1);
            if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n.Substring(0, n.Length - 4);
            return n;
        }

        // ---------- animation
        void Frame()
        {
            if (panel != panelTarget)
            {
                // ease the presets panel open/closed (~6 frames)
                int step = Math.Max(S(6), (int)Math.Ceiling(Math.Abs(panelTarget - panel) * 0.35));
                panel = panel < panelTarget ? Math.Min(panelTarget, panel + step) : Math.Max(panelTarget, panel - step);
                ComputeLayout();
                needRedraw = true;
            }
            if (spectrum == null || spectrumRate != capture.SampleRate)
            {
                spectrumRate = capture.SampleRate;
                spectrum = new Spectrum(barCount, spectrumRate);
            }
            spectrum.Update(capture);
            int sec = (int)CurrentPos().TotalSeconds;
            if (spectrum.Active || needRedraw || sec != lastSecond)
            {
                lastSecond = sec; needRedraw = false;
                Redraw();
            }
        }

        // ---------- drawing
        internal static GraphicsPath Round(RectangleF r, float rad)
        {
            GraphicsPath p = new GraphicsPath();
            float d = Math.Min(rad * 2, Math.Min(r.Width, r.Height));
            if (d <= 0.5f) { p.AddRectangle(r); return p; }
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        void Glyph(Graphics g, string glyph, Rectangle r, Font f, Color c)
        {
            using (StringFormat sf = new StringFormat())
            using (Brush b = new SolidBrush(c))
            {
                sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                RectangleF rf = r; rf.Offset(0, S(1));
                g.DrawString(glyph, f, b, rf, sf);
            }
        }

        void Button(Graphics g, string name, Rectangle r, string glyph, bool enabled, bool active)
        {
            if (hot == name && enabled)
                using (Brush hb = new SolidBrush(Color.FromArgb(45, 255, 255, 255))) g.FillEllipse(hb, r);
            Color c = !enabled ? Color.FromArgb(70, 255, 255, 255) : active ? Green : Color.FromArgb(225, 255, 255, 255);
            Glyph(g, glyph, r, iconFont, c);
            if (active && enabled)
                using (Brush d = new SolidBrush(Green)) g.FillEllipse(d, r.X + r.Width / 2 - S(2), r.Bottom - S(3), S(4), S(4));
        }

        Bitmap Render()
        {
            Bitmap bmp = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                // panel
                RectangleF outer = new RectangleF(0.5f, 0.5f, W - 1.5f, H - 1.5f);
                using (GraphicsPath gp = Round(outer, S(8)))
                {
                    using (LinearGradientBrush bg = new LinearGradientBrush(new Rectangle(0, 0, W, H),
                        Color.FromArgb(175, 22, 28, 36), Color.FromArgb(195, 8, 12, 14), LinearGradientMode.Vertical))
                        g.FillPath(bg, gp);
                    g.SetClip(gp);
                    using (Brush tb = new SolidBrush(Color.FromArgb(110, 0, 0, 0))) g.FillRectangle(tb, 0, 0, W, titleH);
                    // soft green glow behind the bars while music plays
                    if (playing)
                        using (GraphicsPath glow = new GraphicsPath())
                        {
                            glow.AddEllipse(rViz.X - S(20), rViz.Y, rViz.Width + S(40), rViz.Height * 2);
                            using (PathGradientBrush pg = new PathGradientBrush(glow))
                            {
                                pg.CenterColor = Color.FromArgb(55, 30, 215, 96);
                                pg.SurroundColors = new Color[] { Color.FromArgb(0, 30, 215, 96) };
                                g.FillPath(pg, glow);
                            }
                        }
                    g.ResetClip();
                    using (Pen p = new Pen(Color.FromArgb(70, 255, 255, 255))) g.DrawPath(p, gp);
                }

                // title bar: Spotify-style logo + source + status
                int lr = S(7), lx = S(10), ly = titleH / 2 - lr;
                bool isSpotify = !hasSession || SourceName() == "Spotify";
                using (Brush gb = new SolidBrush(isSpotify ? Green : Color.FromArgb(220, 255, 255, 255))) g.FillEllipse(gb, lx, ly, lr * 2, lr * 2);
                using (Pen wave = new Pen(Color.FromArgb(230, 10, 10, 10), Math.Max(1.2f, 1.4f * scale)))
                {
                    wave.StartCap = LineCap.Round; wave.EndCap = LineCap.Round;
                    float cx = lx + lr, cy0 = ly + lr;
                    for (int i = 0; i < 3; i++)
                    {
                        float w = lr * (1.25f - i * 0.28f), yy = cy0 - lr * 0.38f + i * lr * 0.36f;
                        g.DrawArc(wave, cx - w / 2, yy, w, lr * 0.55f, 200, 140);
                    }
                }
                string head = !hasSession ? "Spotify" : (SourceName() == "Spotify" ? "Spotify" : "Now Playing · " + SourceName());
                using (StringFormat sf = new StringFormat())
                {
                    sf.LineAlignment = StringAlignment.Center; sf.Trimming = StringTrimming.EllipsisCharacter; sf.FormatFlags = StringFormatFlags.NoWrap;
                    g.DrawString(head, headFont, Brushes.White, new RectangleF(lx + lr * 2 + S(6), 0, W / 2f, titleH), sf);
                    sf.Alignment = StringAlignment.Far;
                    string status = mgrFailed ? "media API unavailable" : !hasSession ? "idle" : playing ? "playing" : "paused";
                    using (Brush sb = new SolidBrush(Color.FromArgb(160, 255, 255, 255)))
                        g.DrawString(status, smallFont, sb, new RectangleF(W / 2f, 0, rEqBtn.X - S(8) - W / 2f, titleH), sf);
                }

                // EQ button: shows the current preset; click to expand the presets panel
                using (GraphicsPath bp = Round(rEqBtn, rEqBtn.Height / 2f))
                {
                    bool on = eqOpen || hot == "eq";
                    using (Brush b = new SolidBrush(on ? Color.FromArgb(70, 30, 215, 96) : Color.FromArgb(40, 255, 255, 255))) g.FillPath(b, bp);
                    using (Pen p = new Pen(eqOpen ? Green : Color.FromArgb(80, 255, 255, 255))) g.DrawPath(p, bp);
                    Rectangle gl = new Rectangle(rEqBtn.X + S(4), rEqBtn.Y, S(16), rEqBtn.Height);
                    Glyph(g, "" /*Equalizer*/, gl, smallIconFont, eqOk || !eqAvailable ? Color.FromArgb(230, 255, 255, 255) : Color.FromArgb(230, 255, 170, 120));
                    Rectangle chev = new Rectangle(rEqBtn.Right - S(18), rEqBtn.Y, S(14), rEqBtn.Height);
                    Glyph(g, eqOpen ? "" : "", chev, smallIconFont, Color.FromArgb(200, 255, 255, 255));
                    using (StringFormat sf = new StringFormat())
                    {
                        sf.LineAlignment = StringAlignment.Center; sf.Trimming = StringTrimming.EllipsisCharacter; sf.FormatFlags = StringFormatFlags.NoWrap;
                        RectangleF tr = new RectangleF(gl.Right, rEqBtn.Y, chev.X - gl.Right, rEqBtn.Height);
                        g.DrawString(Equalizer.Find(app.Cfg.EqPreset).Name, smallFont, Brushes.White, tr, sf);
                    }
                }

                if (panel > 0) DrawPresetPanel(g);

                // album art
                using (GraphicsPath ap = Round(rArt, S(6)))
                {
                    if (art != null)
                    {
                        g.SetClip(ap);
                        g.DrawImage(art, rArt);
                        g.ResetClip();
                    }
                    else
                    {
                        using (Brush pb = new SolidBrush(Color.FromArgb(55, 255, 255, 255))) g.FillPath(pb, ap);
                        Glyph(g, "", rArt, iconFontBig, Color.FromArgb(150, 255, 255, 255));
                    }
                    using (Pen p = new Pen(Color.FromArgb(50, 255, 255, 255))) g.DrawPath(p, ap);
                }

                // song + artist
                int textX = rArt.Right + S(12), textW = W - textX - S(12);
                using (StringFormat sf = new StringFormat())
                {
                    sf.Trimming = StringTrimming.EllipsisCharacter; sf.FormatFlags = StringFormatFlags.NoWrap;
                    string t1 = hasSession ? (song.Length > 0 ? song : "Unknown title") : "Nothing playing";
                    string t2 = hasSession ? artist : "Click play to open Spotify";
                    g.DrawString(t1, songFont, Brushes.White, new RectangleF(textX, rArt.Y - S(2), textW, S(22)), sf);
                    using (Brush ab = new SolidBrush(Color.FromArgb(175, 255, 255, 255)))
                        g.DrawString(t2, artistFont, ab, new RectangleF(textX, rArt.Y + S(19), textW, S(20)), sf);
                }

                // controls
                Button(g, "shuffle", rShuffle, "", hasSession && canShuffle, shuffle);
                Button(g, "prev", rPrev, "", hasSession && canPrev, false);
                using (Brush pbg = new SolidBrush(hot == "play" ? Color.White : Color.FromArgb(235, 255, 255, 255))) g.FillEllipse(pbg, rPlay);
                if (hot == "play") using (Pen pr = new Pen(Green, S(2))) g.DrawEllipse(pr, rPlay);
                Glyph(g, playing ? "" : "", rPlay, iconFontBig, Color.FromArgb(255, 12, 12, 12));
                Button(g, "next", rNext, "", hasSession && canNext, false);
                bool rpOn = repeat != global::Windows.Media.MediaPlaybackAutoRepeatMode.None;
                Button(g, "repeat", rRepeat, repeat == global::Windows.Media.MediaPlaybackAutoRepeatMode.Track ? "" : "",
                    hasSession && canRepeat, rpOn);

                // spectrum bars
                if (spectrum != null)
                {
                    int n = spectrum.Bars.Length;
                    float gapPx = Math.Max(1f, 2f * scale);
                    float bw = (rViz.Width - (n - 1) * gapPx) / n;
                    using (LinearGradientBrush bb = new LinearGradientBrush(rViz,
                        Color.FromArgb(240, 170, 255, 210), Color.FromArgb(240, 30, 185, 84), LinearGradientMode.Vertical))
                    using (Brush cap = new SolidBrush(Color.FromArgb(200, 255, 255, 255)))
                    using (Brush baseLine = new SolidBrush(Color.FromArgb(40, 255, 255, 255)))
                    {
                        for (int i = 0; i < n; i++)
                        {
                            float x = rViz.X + i * (bw + gapPx);
                            float h = Math.Max(S(2), spectrum.Bars[i] * rViz.Height);
                            if (spectrum.Bars[i] < 0.005f) { g.FillRectangle(baseLine, x, rViz.Bottom - S(2), bw, S(2)); continue; }
                            using (GraphicsPath bp = Round(new RectangleF(x, rViz.Bottom - h, bw, h), bw / 2.5f)) g.FillPath(bb, bp);
                            float py = rViz.Bottom - spectrum.Peaks[i] * rViz.Height - S(3);
                            if (spectrum.Peaks[i] > 0.02f) g.FillRectangle(cap, x, Math.Max(rViz.Y, py), bw, Math.Max(1.5f, 1.5f * scale));
                        }
                    }
                }

                // progress
                TimeSpan cur = CurrentPos();
                using (GraphicsPath tp = Round(rBar, rBar.Height / 2f))
                using (Brush track = new SolidBrush(Color.FromArgb(70, 255, 255, 255))) g.FillPath(track, tp);
                if (length > TimeSpan.Zero)
                {
                    float frac = (float)Math.Max(0, Math.Min(1, cur.TotalSeconds / length.TotalSeconds));
                    RectangleF fill = new RectangleF(rBar.X, rBar.Y, Math.Max(rBar.Height, rBar.Width * frac), rBar.Height);
                    using (GraphicsPath fp = Round(fill, rBar.Height / 2f))
                    using (Brush fb = new SolidBrush(hot == "seek" ? Green : Color.FromArgb(235, 255, 255, 255))) g.FillPath(fb, fp);
                    if (hot == "seek" && canSeek)
                        g.FillEllipse(Brushes.White, fill.Right - S(5), rBar.Y + rBar.Height / 2f - S(5), S(10), S(10));
                }
                using (StringFormat sf = new StringFormat())
                using (Brush tb = new SolidBrush(Color.FromArgb(170, 255, 255, 255)))
                {
                    sf.LineAlignment = StringAlignment.Center;
                    string l = length > TimeSpan.Zero ? Fmt(cur) : "--:--", r = length > TimeSpan.Zero ? Fmt(length) : "--:--";
                    g.DrawString(l, smallFont, tb, rTimeL, sf);
                    sf.Alignment = StringAlignment.Far;
                    g.DrawString(r, smallFont, tb, rTimeR, sf);
                }
            }
            return bmp;
        }

        int hoverChip = -1;

        void DrawPresetPanel(Graphics g)
        {
            Rectangle clip = new Rectangle(0, titleH, W, panel);
            g.SetClip(clip);
            EqPreset cur = Equalizer.Find(app.Cfg.EqPreset);
            EqPreset shown = hoverChip >= 0 ? Equalizer.Presets[hoverChip] : cur;

            using (StringFormat sf = new StringFormat())
            {
                sf.LineAlignment = StringAlignment.Center; sf.FormatFlags = StringFormatFlags.NoWrap; sf.Trimming = StringTrimming.EllipsisCharacter;
                g.DrawString("Sound preset", headFont, Brushes.White, rEqHead, sf);
                sf.Alignment = StringAlignment.Far;
                string st; Color sc;
                if (!eqAvailable) { st = "Equalizer APO not installed"; sc = Color.FromArgb(230, 255, 170, 120); }
                else if (!eqOk) { st = Equalizer.Status + " · right-click to fix"; sc = Color.FromArgb(230, 255, 170, 120); }
                else { st = "applied system-wide"; sc = Color.FromArgb(200, 140, 240, 170); }
                using (Brush b = new SolidBrush(sc)) g.DrawString(st, smallFont, b, rEqHead, sf);
            }

            // response curve (±12 dB), hovered preset previewed
            using (GraphicsPath cp = Round(rCurve, S(6)))
            using (Brush cb = new SolidBrush(Color.FromArgb(50, 0, 0, 0))) g.FillPath(cb, cp);
            float mid = rCurve.Y + rCurve.Height / 2f, amp = rCurve.Height / 2f - S(4);
            using (Pen zero = new Pen(Color.FromArgb(60, 255, 255, 255)))
            {
                zero.DashStyle = DashStyle.Dash;
                g.DrawLine(zero, rCurve.X + S(6), mid, rCurve.Right - S(6), mid);
            }
            int nb = Equalizer.Bands.Length;
            PointF[] pts = new PointF[nb];
            for (int i = 0; i < nb; i++)
            {
                float x = rCurve.X + S(10) + i * (rCurve.Width - S(20)) / (float)(nb - 1); // bands are octaves: even on a log axis
                pts[i] = new PointF(x, mid - Math.Max(-12, Math.Min(12, shown.Gains[i])) / 12f * amp);
            }
            using (GraphicsPath area = new GraphicsPath())
            {
                area.AddLine(pts[0].X, mid, pts[0].X, pts[0].Y);
                area.AddCurve(pts, 0.5f);
                area.AddLine(pts[nb - 1].X, pts[nb - 1].Y, pts[nb - 1].X, mid);
                area.CloseFigure();
                using (Brush ab = new SolidBrush(Color.FromArgb(hoverChip >= 0 ? 45 : 70, 30, 215, 96))) g.FillPath(ab, area);
            }
            using (Pen cpen = new Pen(hoverChip >= 0 ? Color.FromArgb(200, 170, 255, 210) : Green, Math.Max(1.5f, 2f * scale)))
                g.DrawCurve(cpen, pts, 0.5f);
            using (Brush lb = new SolidBrush(Color.FromArgb(120, 255, 255, 255)))
            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = StringAlignment.Center;
                string[] labels = { "31", "62", "125", "250", "500", "1k", "2k", "4k", "8k", "16k" };
                for (int i = 0; i < nb; i += 3)
                    g.DrawString(labels[i], smallFont, lb, new RectangleF(pts[i].X - S(16), rCurve.Bottom - S(13), S(32), S(12)), sf);
                g.DrawString(labels[nb - 1], smallFont, lb, new RectangleF(pts[nb - 1].X - S(16), rCurve.Bottom - S(13), S(32), S(12)), sf);
            }

            // preset chips
            using (StringFormat sf = new StringFormat())
            {
                sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                sf.FormatFlags = StringFormatFlags.NoWrap; sf.Trimming = StringTrimming.EllipsisCharacter;
                for (int i = 0; i < rChips.Length; i++)
                {
                    bool sel = Equalizer.Presets[i] == cur, hov = i == hoverChip;
                    using (GraphicsPath p = Round(rChips[i], rChips[i].Height / 2f))
                    {
                        Color fill = sel ? Green : hov ? Color.FromArgb(70, 255, 255, 255) : Color.FromArgb(35, 255, 255, 255);
                        using (Brush b = new SolidBrush(fill)) g.FillPath(b, p);
                        if (!sel) using (Pen pen = new Pen(Color.FromArgb(hov ? 120 : 55, 255, 255, 255))) g.DrawPath(pen, p);
                    }
                    using (Brush tb = new SolidBrush(sel ? Color.FromArgb(255, 10, 10, 10) : Color.FromArgb(230, 255, 255, 255)))
                        g.DrawString(Equalizer.Presets[i].Name, sel ? headFont : artistFont, tb, rChips[i], sf);
                }
            }

            // divider between the panel and the player
            using (Pen d = new Pen(Color.FromArgb(45, 255, 255, 255)))
                g.DrawLine(d, S(12), titleH + panel - 1, W - S(12), titleH + panel - 1);
            g.ResetClip();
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
                Native.SIZE size = new Native.SIZE(); size.cx = W; size.cy = H;
                Native.POINT src = new Native.POINT();
                Native.BLENDFUNCTION bf = new Native.BLENDFUNCTION();
                bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1;
                // move + resize + repaint in one call, so the panel can grow upwards without flicker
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

        // ---------- mouse
        string HitTest(Point p)
        {
            if (rEqBtn.Contains(p)) return "eq";
            if (panel > 0 && p.Y < titleH + panel)
            {
                for (int i = 0; i < rChips.Length; i++) if (rChips[i].Contains(p)) return "chip" + i;
                return null;
            }
            if (rPlay.Contains(p)) return "play";
            if (rPrev.Contains(p)) return "prev";
            if (rNext.Contains(p)) return "next";
            if (rShuffle.Contains(p)) return "shuffle";
            if (rRepeat.Contains(p)) return "repeat";
            if (rBarHit.Contains(p) && length > TimeSpan.Zero) return "seek";
            if (rArt.Contains(p)) return "art";
            return null;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            string h = HitTest(e.Location);
            if (h != hot)
            {
                hot = h;
                hoverChip = h != null && h.StartsWith("chip") ? int.Parse(h.Substring(4)) : -1;
                Cursor = h != null ? Cursors.Hand : Cursors.Default;
                needRedraw = true;
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hot != null) { hot = null; hoverChip = -1; Cursor = Cursors.Default; needRedraw = true; }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right) { ShowMenu(); return; }
            if (e.Button != MouseButtons.Left) return;
            string hit = HitTest(e.Location);
            if (hit != null && hit.StartsWith("chip")) { SelectPreset(Equalizer.Presets[int.Parse(hit.Substring(4))]); return; }
            switch (hit)
            {
                case "eq": ToggleEq(); break;
                case "play": Command(s => s.TryTogglePlayPauseAsync()); break;
                case "prev": if (canPrev) Command(s => s.TrySkipPreviousAsync()); break;
                case "next": if (canNext) Command(s => s.TrySkipNextAsync()); break;
                case "shuffle": if (canShuffle) { bool v = !shuffle; Command(s => s.TryChangeShuffleActiveAsync(v)); } break;
                case "repeat":
                    if (canRepeat)
                    {
                        global::Windows.Media.MediaPlaybackAutoRepeatMode next =
                            repeat == global::Windows.Media.MediaPlaybackAutoRepeatMode.None ? global::Windows.Media.MediaPlaybackAutoRepeatMode.List :
                            repeat == global::Windows.Media.MediaPlaybackAutoRepeatMode.List ? global::Windows.Media.MediaPlaybackAutoRepeatMode.Track :
                            global::Windows.Media.MediaPlaybackAutoRepeatMode.None;
                        Command(s => s.TryChangeAutoRepeatModeAsync(next));
                    }
                    break;
                case "seek":
                    if (canSeek)
                    {
                        double frac = Math.Max(0, Math.Min(1, (e.X - rBar.X) / (double)rBar.Width));
                        long ticks = (start + TimeSpan.FromTicks((long)(length.Ticks * frac))).Ticks;
                        pos = start + TimeSpan.FromTicks((long)(length.Ticks * frac)); posStamp = DateTimeOffset.Now; needRedraw = true;
                        Command(s => s.TryChangePlaybackPositionAsync(ticks));
                    }
                    break;
                case "art": OpenPlayer(); break;
            }
        }

        void ShowMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Items.Add("Open Spotify", null, delegate { OpenPlayer(); });
            m.Items.Add(eqOpen ? "Close sound presets" : "Sound presets...", null, delegate { ToggleEq(); });
            m.Items.Add(Equalizer.ConfigDir() == null ? "Get Equalizer APO..." : "Equalizer APO: choose output device...", null, delegate { OpenConfigurator(); });
            if (eqAvailable && !eqOk) m.Items.Add("Fix Equalizer APO permissions (asks admin)", null, delegate { FixEqPermissions(); });
            m.Items.Add("Hide media player", null, delegate { app.SetMediaWidget(false); });
            m.Items.Add(new ToolStripSeparator());
            app.AppendGlobalItems(m.Items);
            m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { m.Dispose(); }); };
            app.Foreground();
            m.Show(Cursor.Position);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                frameTimer.Stop(); pollTimer.Stop();
                frameTimer.Dispose(); pollTimer.Dispose();
                capture.Dispose();
                SetArt(null);
                headFont.Dispose(); songFont.Dispose(); artistFont.Dispose(); smallFont.Dispose();
                iconFont.Dispose(); iconFontBig.Dispose(); smallIconFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
