// ClockWidget.cs - a small digital clock with the date, on the desktop layer like the other zones.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace DesktopFences
{
    class ClockWidget : Form
    {
        public const int SpanX = 2, SpanY = 1;
        readonly App app;
        readonly IntPtr owner;
        readonly float scale;
        readonly int W, H;
        readonly Font big, small, date;
        readonly Timer timer;
        Point at;
        string drawn = "";
        bool dragging; Point dragStart, dragFrom;

        public ClockWidget(App app, IntPtr owner)
        {
            this.app = app; this.owner = owner; scale = app.Scale;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            W = SpanX * app.GridX - app.Gap; H = SpanY * app.GridY - app.Gap;
            big = new Font("Segoe UI Semibold", 25f * scale, FontStyle.Regular, GraphicsUnit.Point);
            small = new Font("Segoe UI", 10.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            date = new Font("Segoe UI", 9f * scale, FontStyle.Regular, GraphicsUnit.Point);
            timer = new Timer();
            timer.Tick += delegate { Tick(); };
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
            if (app.Cfg.ClockX == FenceDef.Unplaced)
            {
                Point f = app.FreeSpot(SpanX, SpanY, false);
                app.Cfg.ClockX = f.X; app.Cfg.ClockY = f.Y;
                app.Save();
            }
            Tick();
            timer.Start();
        }

        // Draws when the text or the place has changed, then waits for the start of the next second.
        void Tick()
        {
            DateTime now = DateTime.Now;
            Point p = dragging ? at : app.Snap(app.Cfg.ClockX, app.Cfg.ClockY, W, H);
            string text = now.ToString(app.Cfg.ClockSeconds ? "yyyyMMddHHmmss" : "yyyyMMddHHmm");
            if (text != drawn || p != at) { drawn = text; at = p; Redraw(now); }
            timer.Interval = Math.Max(20, 1010 - DateTime.Now.Millisecond);
        }

        internal Bitmap Render(DateTime now)
        {
            Bitmap bmp = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            using (StringFormat f = new StringFormat(StringFormat.GenericTypographic))
            using (Brush dim = new SolidBrush(Color.FromArgb(185, 255, 255, 255)))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                using (GraphicsPath gp = MediaWidget.Round(new RectangleF(0.5f, 0.5f, W - 1.5f, H - 1.5f), S(8)))
                {
                    using (Brush b = new SolidBrush(Color.FromArgb(dragging ? 200 : 165, 14, 20, 30))) g.FillPath(b, gp);
                    using (Pen p = new Pen(Color.FromArgb(70, 255, 255, 255))) g.DrawPath(p, gp);
                }
                f.FormatFlags = StringFormatFlags.NoWrap;
                System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
                string hm = now.ToString("HH:mm", inv), sec = now.ToString("ss", inv);
                // Room is always kept for the widest digits, so nothing moves sideways as the time changes.
                float tw = g.MeasureString("00:00", big, 1000, f).Width, sw = app.Cfg.ClockSeconds ? g.MeasureString("00", small, 1000, f).Width + S(4) : 0;
                float x = (W - tw - sw) / 2, top = H * 0.08f;
                f.Alignment = StringAlignment.Center;
                g.DrawString(hm, big, Brushes.White, new RectangleF(x - S(4), top, tw + S(8), big.GetHeight(g)), f);
                f.Alignment = StringAlignment.Near;
                if (sw > 0)
                {
                    float baseline = top + Ascent(big, g) - Ascent(small, g);
                    using (Brush c = new SolidBrush(Color.FromArgb(255, 110, 180, 255))) g.DrawString(sec, small, c, new PointF(x + tw + S(4), baseline), f);
                }
                f.Alignment = StringAlignment.Center;
                g.DrawString(now.ToString("ddd d MMM yyyy", inv), date, dim, new RectangleF(0, H * 0.66f, W, date.GetHeight(g) + 2), f);
            }
            return bmp;
        }

        static float Ascent(Font f, Graphics g)
        {
            FontFamily ff = f.FontFamily;
            return f.GetHeight(g) * ff.GetCellAscent(f.Style) / ff.GetLineSpacing(f.Style);
        }

        void Redraw(DateTime now)
        {
            if (!IsHandleCreated) return;
            using (Bitmap bmp = Render(now)) Layered.Present(Handle, bmp, at);
        }

        // ---------- mouse: drag anywhere on it, right-click for the menu
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            if (e.Button == MouseButtons.Right) { ShowMenu(); return; }
            if (e.Button != MouseButtons.Left) return;
            dragging = true; Capture = true;
            dragStart = Cursor.Position; dragFrom = at;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!dragging) return;
            Point c = Cursor.Position;
            at = new Point(dragFrom.X + c.X - dragStart.X, dragFrom.Y + c.Y - dragStart.Y);
            Redraw(DateTime.Now);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (!dragging) return;
            dragging = false; Capture = false;
            if (at != dragFrom)
            {
                Point p = app.Snap(at.X, at.Y, W, H);
                app.Cfg.ClockX = p.X; app.Cfg.ClockY = p.Y;
                app.Save();
            }
            drawn = "";
            Tick();
        }

        void ShowMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            ToolStripMenuItem s = new ToolStripMenuItem("Show seconds");
            s.Checked = app.Cfg.ClockSeconds;
            s.Click += delegate { app.Cfg.ClockSeconds = !app.Cfg.ClockSeconds; app.Save(); drawn = ""; Tick(); };
            m.Items.Add(s);
            m.Items.Add("Hide clock", null, delegate { app.SetClock(false); });
            m.Items.Add(new ToolStripSeparator());
            app.AppendGlobalItems(m.Items);
            m.Closed += delegate { app.Later(delegate { m.Dispose(); }); };
            app.Foreground();
            m.Show(Cursor.Position);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { timer.Dispose(); big.Dispose(); small.Dispose(); date.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
