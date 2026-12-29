// CreditsWidget.cs - a one-line credits strip in the bottom-left corner. Clicking it opens the project page.

using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Windows.Forms;

namespace DesktopFences
{
    class CreditsWidget : Form
    {
        const string ProjectPage = "https://github.com/PhusitK1/desktop-fences";
        readonly App app;
        readonly IntPtr owner;
        readonly float scale;
        readonly Font plain, strong;
        readonly string lead, name;          // "Desktop fences project : " and the rest, which stands out
        readonly Timer placeTimer;
        readonly int W, H;
        Point shownAt = new Point(int.MinValue, 0);
        bool hover;

        public CreditsWidget(App app, IntPtr owner)
        {
            this.app = app; this.owner = owner; scale = app.Scale;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            Cursor = Cursors.Hand;
            plain = new Font("Segoe UI", 8.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            strong = new Font("Segoe UI Semibold", 8.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            string text = app.Cfg.Credits.Trim();
            int colon = text.IndexOf(':');
            lead = colon < 0 ? "" : text.Substring(0, colon + 1).Trim();
            name = text.Substring(colon + 1).Trim();

            // One line high, and as many whole grid cells wide as the text needs.
            H = S(32);
            int need = S(34) + TextWidth(lead, plain) + S(4) + TextWidth(name, strong) + S(12);
            int cols = Math.Max(1, (int)Math.Ceiling((need + app.Gap) / (double)app.GridX));
            W = cols * app.GridX - app.Gap;
            placeTimer = new Timer(); placeTimer.Interval = 2000;
            placeTimer.Tick += delegate { if (Corner() != shownAt) Redraw(); }; // screen or taskbar changed
        }

        int S(float v) { return (int)Math.Round(v * scale); }

        static int TextWidth(string s, Font f)
        {
            using (Bitmap b = new Bitmap(1, 1))
            using (Graphics g = Graphics.FromImage(b)) return (int)Math.Ceiling(g.MeasureString(s, f, 10000, StringFormat.GenericTypographic).Width);
        }

        // Left edge of the first grid column, bottom edge of the last grid row: in line with the other zones.
        Point Corner()
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int rows = Math.Max(1, wa.Height / app.GridY), half = app.Gap / 2;
            return new Point(wa.Left + half, wa.Top + rows * app.GridY - (app.Gap - half) - H);
        }

        public Rectangle Area { get { return new Rectangle(Corner(), new Size(W, H)); } }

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
            placeTimer.Start();
        }

        void Redraw()
        {
            using (Bitmap bmp = new Bitmap(W, H, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                using (StringFormat sf = new StringFormat(StringFormat.GenericTypographic))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    using (GraphicsPath gp = MediaWidget.Round(new RectangleF(0.5f, 0.5f, W - 1.5f, H - 1.5f), S(8)))
                    {
                        using (Brush b = new SolidBrush(Color.FromArgb(hover ? 215 : 175, 14, 20, 30))) g.FillPath(b, gp);
                        using (Pen p = new Pen(Color.FromArgb(hover ? 130 : 70, 255, 255, 255))) g.DrawPath(p, gp);
                    }
                    // the app's four-tile mark
                    float t = S(5), gap = S(2), x0 = S(12), y0 = (H - 2 * t - gap) / 2;
                    using (Brush b = new SolidBrush(Color.FromArgb(255, 86, 160, 255)))
                        for (int i = 0; i < 4; i++) g.FillRectangle(b, x0 + (i % 2) * (t + gap), y0 + (i / 2) * (t + gap), t, t);

                    sf.LineAlignment = StringAlignment.Center; sf.FormatFlags = StringFormatFlags.NoWrap; sf.Trimming = StringTrimming.EllipsisCharacter;
                    float x = S(34), lw = lead.Length == 0 ? 0 : TextWidth(lead, plain) + S(4);
                    using (Brush dim = new SolidBrush(Color.FromArgb(175, 255, 255, 255))) g.DrawString(lead, plain, dim, new RectangleF(x, 0, lw + S(4), H), sf);
                    g.DrawString(name, strong, Brushes.White, new RectangleF(x + lw, 0, W - x - lw - S(6), H), sf);
                }
                shownAt = Corner();
                Layered.Present(Handle, bmp, shownAt);
            }
        }

        protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Redraw(); }
        protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Redraw(); }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)) OpenPage();
            else if (e.Button == MouseButtons.Right) ShowMenu();
        }

        static void OpenPage()
        {
            try { Process.Start(new ProcessStartInfo(ProjectPage) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception) { } // no browser set
        }

        void ShowMenu()
        {
            ContextMenuStrip m = new ContextMenuStrip();
            m.Items.Add("Open project page", null, delegate { OpenPage(); });
            m.Items.Add("Hide credits", null, delegate { app.SetCredits(false); });
            m.Items.Add(new ToolStripSeparator());
            app.AppendGlobalItems(m.Items);
            m.Closed += delegate { app.Later(delegate { m.Dispose(); }); };
            app.Foreground();
            m.Show(Cursor.Position);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { placeTimer.Dispose(); plain.Dispose(); strong.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
