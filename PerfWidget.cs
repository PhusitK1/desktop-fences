// PerfWidget.cs - the Performance zone: CPU, GPU, memory, disk and network as smoothly scrolling graphs.
// A thread of its own draws one frame per screen refresh (paced by the desktop compositor), so the graphs keep
// moving evenly whatever the rest of the app does. It pauses while other windows cover the zone.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace DesktopFences
{
    class PerfWidget : Form
    {
        class Lane
        {
            public string Name, Value = "", Detail = "";
            public Color Color;
            public Series Main, Second;      // Second: thin extra line (upload)
            public bool Percent;             // fixed 0-100 scale; otherwise the scale follows the data
            public float MinScale, Scale;    // bytes per second at the top of the graph
            public double Delay;             // extra delay for readings that arrive late
            public Rectangle Chart, Text;
        }

        public const int SpanX = 5, SpanY = 3;
        public readonly int W, H;
        readonly App app;
        readonly IntPtr owner;
        readonly float scale;
        readonly int titleH;
        readonly PerfSampler sampler = new PerfSampler();
        readonly Lane[] lanes;
        Thread thread;
        volatile bool stop;
        volatile int seconds;                // time range shown
        IntPtr hwnd;
        long place;                          // window position, x and y packed so it changes in one step
        bool dragging; Point dragStart, dragFrom;
        readonly System.Windows.Forms.Timer placeTimer;

        // for measuring: frames drawn, and time spent drawing them
        internal long Frames, FrameTicks;

        public PerfWidget(App app, IntPtr owner)
        {
            this.app = app; this.owner = owner; scale = app.Scale;
            seconds = Math.Max(10, Math.Min(180, app.Cfg.PerfSeconds));
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            W = SpanX * app.GridX - app.Gap; H = SpanY * app.GridY - app.Gap;
            titleH = S(28);

            lanes = new Lane[] {
                Make("CPU", Color.FromArgb(255, 86, 180, 255), sampler.Cpu, true),
                Make("GPU", Color.FromArgb(255, 138, 226, 52), sampler.Gpu, true),
                Make("RAM", Color.FromArgb(255, 190, 140, 255), sampler.Ram, true),
                Make("DISK", Color.FromArgb(255, 255, 184, 64), sampler.Disk, false),
                Make("NET", Color.FromArgb(255, 64, 224, 190), sampler.NetIn, false) };
            lanes[1].Delay = 0.35;           // the driver delivers a sample every 0.2 s, up to 0.1 s old
            lanes[3].MinScale = 1e6f;
            lanes[4].MinScale = 1e5f; lanes[4].Second = sampler.NetOut;
            int top = titleH + S(5), rowH = (H - top - S(5)) / lanes.Length, textW = S(116);
            for (int i = 0; i < lanes.Length; i++)
            {
                int y = top + i * rowH;
                lanes[i].Text = new Rectangle(S(12), y, textW, rowH);
                lanes[i].Chart = new Rectangle(S(12) + textW + S(4), y + S(4), W - S(28) - textW, rowH - S(8));
            }

            placeTimer = new System.Windows.Forms.Timer(); placeTimer.Interval = 1000;
            placeTimer.Tick += delegate { if (!dragging) UpdatePlace(); }; // follows screen and taskbar changes
        }

        static Lane Make(string name, Color c, Series s, bool percent)
        {
            Lane l = new Lane(); l.Name = name; l.Color = c; l.Main = s; l.Percent = percent;
            return l;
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
            if (owner != IntPtr.Zero) { Native.SetWindowLongPtr(Handle, -8 /*owner*/, owner); ToBottom(); }
            UpdatePlace();
            hwnd = Handle;
            thread = new Thread(DrawLoop);
            thread.IsBackground = true;
            thread.Name = "Performance graphs";
            thread.Start();
            placeTimer.Start();
        }

        // Lowest of all zones, so the radar's scan results and the player's presets can open over the graphs.
        public void ToBottom()
        {
            if (IsHandleCreated)
                Native.SetWindowPos(Handle, (IntPtr)1 /*HWND_BOTTOM*/, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        // ---------- placement (UI thread writes, drawing thread reads)
        void SetPlace(Point p) { Interlocked.Exchange(ref place, ((long)p.X << 32) | (uint)p.Y); }

        Point Place
        {
            get { long v = Interlocked.Read(ref place); return new Point((int)(v >> 32), (int)(v & 0xFFFFFFFF)); }
        }

        void UpdatePlace()
        {
            if (app.Cfg.PerfX == FenceDef.Unplaced)
            {
                Point f = app.FreeSpot(SpanX, SpanY, true);
                app.Cfg.PerfX = f.X; app.Cfg.PerfY = f.Y;
                app.Save();
            }
            SetPlace(app.Snap(app.Cfg.PerfX, app.Cfg.PerfY, W, H));
        }

        // ---------- drawing thread
        [DllImport("dwmapi.dll")] static extern int DwmFlush();
        [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Native.POINT p);
        [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo bi, uint usage, out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [StructLayout(LayoutKind.Sequential)]
        struct BitmapInfo
        {
            public int Size, Width, Height; public short Planes, BitCount;
            public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant, Color0;
        }

        // Is any part of the zone in sight? Checks which window is on top at a grid of points; click-through
        // overlays are skipped by Windows itself.
        bool InSight()
        {
            Point o = Place;
            for (int iy = 0; iy < 4; iy++)
                for (int ix = 0; ix < 5; ix++)
                {
                    Native.POINT p = new Native.POINT();
                    p.x = o.X + S(8) + ix * (W - S(16)) / 4; p.y = o.Y + S(8) + iy * (H - S(16)) / 3;
                    if (WindowFromPoint(p) == hwnd) return true;
                }
            return false;
        }

        void DrawLoop()
        {
            // One bitmap shared by GDI+ (drawing) and GDI (handing it to the window), so nothing is copied per frame.
            BitmapInfo bi = new BitmapInfo();
            bi.Size = 40; bi.Width = W; bi.Height = -H /*top-down*/; bi.Planes = 1; bi.BitCount = 32;
            IntPtr bits, screen = Native.GetDC(IntPtr.Zero), mem = Native.CreateCompatibleDC(screen);
            IntPtr dib = CreateDIBSection(screen, ref bi, 0, out bits, IntPtr.Zero, 0);
            IntPtr old = Native.SelectObject(mem, dib);
            IntPtr dst = Marshal.AllocHGlobal(8);
            try
            {
                using (Bitmap frame = new Bitmap(W, H, W * 4, PixelFormat.Format32bppPArgb, bits))
                using (Graphics g = Graphics.FromImage(frame))
                using (Bitmap back = new Bitmap(W, H, PixelFormat.Format32bppPArgb))
                using (Font head = new Font("Segoe UI Semibold", 9f * scale, FontStyle.Regular, GraphicsUnit.Point))
                using (Font big = new Font("Segoe UI Semibold", 11.5f * scale, FontStyle.Regular, GraphicsUnit.Point))
                using (Font small = new Font("Segoe UI", 7.5f * scale, FontStyle.Regular, GraphicsUnit.Point))
                {
                    double nextText = 0, nextLook = 0, lastFrame = PerfSampler.Now; bool first = true;
                    while (!stop)
                    {
                        double now = PerfSampler.Now;
                        if (!first && now >= nextLook)
                        {
                            nextLook = now + 0.25;
                            while (!stop && !InSight()) Thread.Sleep(250);
                            if (stop) break;
                            now = PerfSampler.Now;
                        }
                        first = false;
                        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                        if (now >= nextText) // the numbers change twice a second: quick enough, and still readable
                        {
                            nextText = now + 0.5;
                            UpdateText(now);
                            DrawBack(back, head, big, small);
                        }
                        g.CompositingMode = CompositingMode.SourceCopy;
                        g.DrawImageUnscaled(back, 0, 0);
                        g.CompositingMode = CompositingMode.SourceOver;
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.PixelOffsetMode = PixelOffsetMode.Half;
                        float dt = (float)Math.Min(0.1, now - lastFrame);
                        lastFrame = now;
                        foreach (Lane l in lanes) DrawLane(g, l, now, dt);
                        g.Flush(FlushIntention.Sync);
                        GdiFlush();

                        Native.SIZE size = new Native.SIZE(); size.cx = W; size.cy = H;
                        Native.POINT src = new Native.POINT();
                        Native.BLENDFUNCTION bf = new Native.BLENDFUNCTION();
                        bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1;
                        Point p = Place;
                        Marshal.WriteInt32(dst, 0, p.X); Marshal.WriteInt32(dst, 4, p.Y);
                        Native.UpdateLayeredWindow(hwnd, screen, dst, ref size, mem, ref src, 0, ref bf, 2);
                        Interlocked.Add(ref FrameTicks, System.Diagnostics.Stopwatch.GetTimestamp() - t0);
                        Interlocked.Increment(ref Frames);
                        if (DwmFlush() != 0) Thread.Sleep(16); // waits for the next screen refresh
                    }
                }
            }
            finally
            {
                Marshal.FreeHGlobal(dst);
                Native.SelectObject(mem, old);
                Native.DeleteObject(dib);
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // ---------- numbers
        static string Rate(float b)
        {
            if (b >= 999.5e6f) return (b / 1e9f).ToString("0.0") + " GB/s";
            if (b >= 99.5e6f) return (b / 1e6f).ToString("0") + " MB/s";
            if (b >= 999.5e3f) return (b / 1e6f).ToString("0.0") + " MB/s";
            return (b / 1e3f).ToString("0") + " KB/s";
        }

        void UpdateText(double now)
        {
            float mean, max, x;
            double from = now - seconds;
            lanes[0].Main.Stats(now - 1, out mean, out x); lanes[0].Main.Stats(from, out x, out max);
            lanes[0].Value = mean.ToString("0") + " %"; lanes[0].Detail = "peak " + max.ToString("0") + " %";
            if (sampler.HasGpu)
            {
                lanes[1].Main.Stats(now - 1.2, out mean, out x);
                lanes[1].Value = mean.ToString("0") + " %";
                lanes[1].Detail = sampler.GpuTemp + " °C · " + sampler.VramUsedGB.ToString("0.0") + "/" + sampler.VramTotalGB.ToString("0") + " GB";
            }
            else { lanes[1].Value = "–"; lanes[1].Detail = "NVIDIA GPUs only"; }
            lanes[2].Value = lanes[2].Main.Last.ToString("0") + " %";
            lanes[2].Detail = sampler.RamUsedGB.ToString("0.0") + " / " + sampler.RamTotalGB.ToString("0") + " GB";
            lanes[3].Main.Stats(now - 1, out mean, out x); lanes[3].Main.Stats(from, out x, out max);
            lanes[3].Value = Rate(mean); lanes[3].Detail = "peak " + Rate(max);
            lanes[4].Main.Stats(now - 1, out mean, out x);
            lanes[4].Value = "↓ " + Rate(mean);
            lanes[4].Second.Stats(now - 1, out mean, out x);
            lanes[4].Detail = "↑ " + Rate(mean);
        }

        // Everything that stays the same between two updates of the numbers.
        void DrawBack(Bitmap back, Font head, Font big, Font small)
        {
            using (Graphics g = Graphics.FromImage(back))
            using (StringFormat one = new StringFormat())
            using (Brush dim = new SolidBrush(Color.FromArgb(165, 255, 255, 255)))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);
                one.FormatFlags = StringFormatFlags.NoWrap; one.LineAlignment = StringAlignment.Center;
                using (GraphicsPath gp = MediaWidget.Round(new RectangleF(0.5f, 0.5f, W - 1.5f, H - 1.5f), S(8)))
                {
                    using (Brush b = new SolidBrush(Color.FromArgb(195, 12, 18, 26))) g.FillPath(b, gp);
                    g.SetClip(gp);
                    using (Brush b = new SolidBrush(Color.FromArgb(110, 0, 0, 0))) g.FillRectangle(b, 0, 0, W, titleH);
                    g.ResetClip();
                    using (Pen p = new Pen(Color.FromArgb(70, 255, 255, 255))) g.DrawPath(p, gp);
                }
                g.DrawString("Performance", head, Brushes.White, new RectangleF(S(10), 0, W / 2, titleH), one);
                one.Alignment = StringAlignment.Far;
                g.DrawString("last " + seconds + " s", small, dim, new RectangleF(W / 2, 0, W / 2 - S(12), titleH), one);
                one.Alignment = StringAlignment.Near;
                foreach (Lane l in lanes)
                {
                    int h = l.Text.Height;
                    using (Brush b = new SolidBrush(l.Color)) g.DrawString(l.Name, small, b, new RectangleF(l.Text.X, l.Text.Y + h * 0.06f, S(36), h * 0.5f), one);
                    g.DrawString(l.Value, big, Brushes.White, new RectangleF(l.Text.X + S(30), l.Text.Y + h * 0.03f, l.Text.Width - S(26), h * 0.5f), one);
                    g.DrawString(l.Detail, small, dim, new RectangleF(l.Text.X, l.Text.Y + h * 0.5f, l.Text.Width + S(4), h * 0.42f), one);
                    g.SmoothingMode = SmoothingMode.None;
                    using (Brush b = new SolidBrush(Color.FromArgb(60, 0, 0, 0))) g.FillRectangle(b, l.Chart);
                    using (Pen p = new Pen(Color.FromArgb(22, 255, 255, 255)))
                        for (int q = 1; q < 4; q++) g.DrawLine(p, l.Chart.X, l.Chart.Y + l.Chart.Height * q / 4, l.Chart.Right - 1, l.Chart.Y + l.Chart.Height * q / 4);
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                }
            }
        }

        // ---------- graphs
        float[] sum = new float[0]; int[] cnt = new int[0];

        // Points of the curve at this moment, left to right, ending exactly at the right edge; y is still a value.
        PointF[] Curve(Series s, Lane l, double now, out float highest)
        {
            Rectangle r = l.Chart;
            double slot = Math.Max(0.1, seconds / (double)r.Width * 1.5 / Math.Max(1f, scale)); // about 1.5 px each
            double right = now - l.Delay - slot * 1.5 - 0.12;       // only finished slots are drawn
            long lastSlot = (long)Math.Floor(right / slot - 0.5) + 1, firstSlot = (long)Math.Floor((right - seconds) / slot) - 1;
            int n = (int)(lastSlot - firstSlot + 1);
            if (sum.Length != n) { sum = new float[n]; cnt = new int[n]; }
            s.Bin(slot, firstSlot, sum, cnt);

            PointF[] p = new PointF[n]; int used = 0; highest = 0;
            double perSec = r.Width / (double)seconds;
            for (int i = 0; i < n; i++)
            {
                if (cnt[i] == 0) continue;
                float v = sum[i] / cnt[i];
                float x = (float)(r.Right - (right - (firstSlot + i + 0.5) * slot) * perSec);
                if (x > r.Right && used > 0) // the last step ends at the edge, part of the way to the next point
                {
                    float f = (r.Right - p[used - 1].X) / (x - p[used - 1].X);
                    v = p[used - 1].Y + (v - p[used - 1].Y) * f;
                    x = r.Right;
                }
                if (v > highest) highest = v;
                p[used++] = new PointF(x, v);
                if (x >= r.Right) break;
            }
            Array.Resize(ref p, used);
            return p;
        }

        // Next round number above v: 1, 2 or 5 times a power of ten.
        static float RoundUp(float v)
        {
            double p = Math.Pow(10, Math.Floor(Math.Log10(v))), m = v / p;
            return (float)((m <= 1 ? 1 : m <= 2 ? 2 : m <= 5 ? 5 : 10) * p);
        }

        void DrawLane(Graphics g, Lane l, double now, float dt)
        {
            float hi, hi2 = 0;
            PointF[] a = Curve(l.Main, l, now, out hi), b = l.Second == null ? null : Curve(l.Second, l, now, out hi2);
            if (l.Percent) l.Scale = 100;
            else
            {
                float want = RoundUp(Math.Max(l.MinScale, Math.Max(hi, hi2) * 1.05f));
                if (l.Scale <= 0) l.Scale = want;
                l.Scale += (want - l.Scale) * (1 - (float)Math.Exp(-dt * 6)); // glides to the new scale instead of jumping
            }
            if (a.Length < 2) return;
            Rectangle r = l.Chart;
            ToPixels(a, r, l.Scale);
            g.SetClip(r);
            PointF[] area = new PointF[a.Length + 2];
            Array.Copy(a, area, a.Length);
            area[a.Length] = new PointF(a[a.Length - 1].X, r.Bottom); area[a.Length + 1] = new PointF(a[0].X, r.Bottom);
            using (LinearGradientBrush fill = new LinearGradientBrush(new Rectangle(r.X, r.Y - 1, r.Width, r.Height + 2),
                Color.FromArgb(130, l.Color), Color.FromArgb(18, l.Color), LinearGradientMode.Vertical)) g.FillPolygon(fill, area);
            using (Pen pen = new Pen(l.Color, 1.5f * scale)) { pen.LineJoin = LineJoin.Round; g.DrawLines(pen, a); }
            if (b != null && b.Length >= 2)
            {
                ToPixels(b, r, l.Scale);
                using (Pen pen = new Pen(Color.FromArgb(200, 255, 255, 255), 1f * scale)) { pen.LineJoin = LineJoin.Round; g.DrawLines(pen, b); }
            }
            g.ResetClip();
            PointF e = a[a.Length - 1]; // the current end of the curve
            using (Brush glow = new SolidBrush(Color.FromArgb(70, l.Color))) g.FillEllipse(glow, e.X - S(5), e.Y - S(5), S(10), S(10));
            using (Brush dot = new SolidBrush(l.Color)) g.FillEllipse(dot, e.X - S(2.5f), e.Y - S(2.5f), S(5), S(5));
        }

        static void ToPixels(PointF[] p, Rectangle r, float full)
        {
            for (int i = 0; i < p.Length; i++) p[i].Y = r.Bottom - 1 - Math.Max(0, Math.Min(1, p[i].Y / full)) * (r.Height - 2);
        }

        // ---------- mouse
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right) { ShowMenu(); return; }
            if (e.Button != MouseButtons.Left || e.Y >= titleH) return;
            dragging = true; Capture = true;
            dragStart = Cursor.Position; dragFrom = Place;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            Point c = Cursor.Position;
            SetPlace(new Point(dragFrom.X + c.X - dragStart.X, dragFrom.Y + c.Y - dragStart.Y));
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging) return;
            dragging = false; Capture = false;
            Point p = Place;
            if (p != dragFrom)
            {
                p = app.Snap(p.X, p.Y, W, H);
                app.Cfg.PerfX = p.X; app.Cfg.PerfY = p.Y;
                app.Save();
            }
            UpdatePlace();
        }

        void ShowMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            ToolStripMenuItem range = new ToolStripMenuItem("Time range");
            foreach (int s in new int[] { 15, 30, 60, 120 })
            {
                int v = s;
                ToolStripMenuItem it = new ToolStripMenuItem(v + " seconds");
                it.Checked = seconds == v;
                it.Click += delegate { seconds = v; app.Cfg.PerfSeconds = v; app.Save(); };
                range.DropDownItems.Add(it);
            }
            m.Items.Add(range);
            m.Items.Add("Open Task Manager", null, delegate
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("taskmgr.exe") { UseShellExecute = true }); }
                catch (System.ComponentModel.Win32Exception) { } // UAC prompt declined
            });
            m.Items.Add("Hide performance graphs", null, delegate { app.SetPerf(false); });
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
                stop = true;
                placeTimer.Dispose();
                if (thread != null) thread.Join(500);
                sampler.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
