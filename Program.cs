// Desktop Fences - a small Fences-like desktop organizer.
// Build (no SDK needed, uses the C# compiler that ships with Windows):
//   build.ps1
// Config:  fences.json next to DesktopFences.exe (hidden.txt there tracks which desktop icons we hid)
// Restore hidden desktop icons after a crash:  DesktopFences.exe --restore

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

namespace DesktopFences
{
    // ------------------------------------------------------------------ config
    public class FenceDef
    {
        public const int Unplaced = -99999;
        public string Name;
        public int X;
        public int Y;
        public int LockW;         // locked size in desktop-grid cells; 0 = the fence grows with its content
        public int LockH;
        public List<string> Items;
        public FenceDef() { Name = "Fence"; X = Unplaced; Y = Unplaced; Items = new List<string>(); }
    }

    public class Config
    {
        public int IconSize;      // icon size in px at 100% scaling
        public int MaxColumns;    // fence grows sideways up to this many columns, then adds rows
        public bool HideOriginals; // hide the real desktop icons of items that live in a fence
        public bool SnapToGrid;    // snap fence position/size to the desktop icon grid
        public int ArrangeStartColumn; // auto-arrange starts at this grid column (leaves room for This PC, Recycle Bin...)
        public bool MediaWidget;        // "now playing" zone in the bottom-right corner
        public string MediaPreferredApp; // prefer this player's media session (matched against its app id)
        public string EqPreset;          // sound preset applied through Equalizer APO
        public bool NetBubble;           // connection indicator in the top-right corner
        public bool Radar;               // Device Radar zone
        public int RadarX;
        public int RadarY;
        public List<DeviceDef> Devices;  // devices pinned to the radar
        public bool Perf;                // performance graphs
        public int PerfX;
        public int PerfY;
        public int PerfSeconds;          // time range of the graphs
        public bool ShowCredits;         // credits strip in the bottom-left corner
        public string Credits;
        public bool Clock;               // digital clock
        public int ClockX;
        public int ClockY;
        public bool ClockSeconds;
        public List<FenceDef> Fences;
        public Config()
        {
            IconSize = 48; MaxColumns = 4; HideOriginals = true; SnapToGrid = true; ArrangeStartColumn = 1;
            MediaWidget = true; MediaPreferredApp = "Spotify"; EqPreset = "Flat"; NetBubble = true;
            Radar = true; RadarX = FenceDef.Unplaced; RadarY = FenceDef.Unplaced; Devices = new List<DeviceDef>();
            Perf = true; PerfX = FenceDef.Unplaced; PerfY = FenceDef.Unplaced; PerfSeconds = 60;
            ShowCredits = true; Credits = "Desktop fences project : Phusit Koedsak na waengnoi (View)";
            Clock = true; ClockX = FenceDef.Unplaced; ClockY = FenceDef.Unplaced; ClockSeconds = true;
            Fences = new List<FenceDef>();
        }
    }

    static class Paths
    {
        // Config lives next to the exe (portable; also avoids AppData virtualization for packaged launchers).
        public static readonly string DataDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
        public static readonly string ConfigFile = Path.Combine(DataDir, "fences.json");
        public static readonly string HiddenFile = Path.Combine(DataDir, "hidden.txt");
        public static readonly string Desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);

        public static string Resolve(string stored)
        {
            return Path.IsPathRooted(stored) ? stored : Path.Combine(Desktop, stored);
        }

        public static bool IsOnDesktop(string full)
        {
            string dir = Path.GetDirectoryName(full.TrimEnd('\\'));
            return dir != null && string.Equals(dir.TrimEnd('\\'), Desktop.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        }

        // Items on the desktop are stored by name only; anything else by full path.
        public static string ToStored(string full)
        {
            full = full.TrimEnd('\\');
            return IsOnDesktop(full) ? Path.GetFileName(full) : full;
        }

        public static string DisplayName(string full)
        {
            full = full.TrimEnd('\\');
            if (Directory.Exists(full)) return Path.GetFileName(full);
            string n = Path.GetFileNameWithoutExtension(full);
            return string.IsNullOrEmpty(n) ? Path.GetFileName(full) : n;
        }
    }

    // ------------------------------------------------------------------ native
    [ComImport, Guid("46EB5926-582E-4017-9FDF-E8998DAA0950"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IImageList
    {
        [PreserveSig] int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);
        [PreserveSig] int ReplaceIcon(int i, IntPtr hicon, ref int pi);
        [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
        [PreserveSig] int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
        [PreserveSig] int AddMasked(IntPtr hbmImage, int crMask, ref int pi);
        [PreserveSig] int Draw(IntPtr pimldp);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, int flags, ref IntPtr picon);
    }

    static class Native
    {
        public const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_CLIPSIBLINGS = 0x04000000;
        public const int WS_EX_LAYERED = 0x80000, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;
        public const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10;

        [StructLayout(LayoutKind.Sequential)] public struct POINT { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)] public struct SIZE { public int cx; public int cy; }
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SHFILEINFO
        {
            public IntPtr hIcon; public int iIcon; public uint dwAttributes;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string name);
        [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] public static extern int MapWindowPoints(IntPtr from, IntPtr to, ref POINT pt, int n);
        [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr h);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr h, IntPtr dc);
        [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
        [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr h, uint cmd);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] public static extern int GetWindowLong(IntPtr h, int idx);
        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] public static extern IntPtr SetWindowLongPtr(IntPtr h, int idx, IntPtr val);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string cls, string name);
        [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);
        [DllImport("user32.dll")]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, IntPtr pptDst, ref SIZE psize,
            IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint flags);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern IntPtr SHGetFileInfo(string path, uint attr, ref SHFILEINFO info, uint cb, uint flags);
        [DllImport("shell32.dll", EntryPoint = "#727")]
        public static extern int SHGetImageList(int iImageList, ref Guid riid, ref IImageList ppv);
        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern void SHChangeNotify(int evt, uint flags, string item1, IntPtr item2);
    }

    // Shows a bitmap with transparency as the content of a layered window: moves, resizes and paints in one step.
    static class Layered
    {
        public static void Present(IntPtr hwnd, Bitmap bmp, Point at)
        {
            IntPtr screen = Native.GetDC(IntPtr.Zero);
            IntPtr mem = Native.CreateCompatibleDC(screen);
            IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0));
            IntPtr old = Native.SelectObject(mem, hbmp);
            IntPtr dst = Marshal.AllocHGlobal(8);
            try
            {
                Native.SIZE size = new Native.SIZE(); size.cx = bmp.Width; size.cy = bmp.Height;
                Native.POINT src = new Native.POINT();
                Native.BLENDFUNCTION bf = new Native.BLENDFUNCTION();
                bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1; // AC_SRC_ALPHA
                Marshal.WriteInt32(dst, 0, at.X); Marshal.WriteInt32(dst, 4, at.Y);
                Native.UpdateLayeredWindow(hwnd, screen, dst, ref size, mem, ref src, 0, ref bf, 2 /*ULW_ALPHA*/);
            }
            finally
            {
                Marshal.FreeHGlobal(dst);
                Native.SelectObject(mem, old);
                Native.DeleteObject(hbmp);
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }
    }

    // ------------------------------------------------------------------ icons
    static class IconCache
    {
        static readonly Dictionary<string, Bitmap> cache = new Dictionary<string, Bitmap>(StringComparer.OrdinalIgnoreCase);

        public static void Clear() { cache.Clear(); }

        public static Bitmap Get(string full, int px)
        {
            int list = px <= 48 ? 2 /*SHIL_EXTRALARGE*/ : 4 /*SHIL_JUMBO*/;
            string key = list + "|" + full;
            Bitmap b;
            if (cache.TryGetValue(key, out b)) return b;
            b = Load(full, list);
            cache[key] = b;
            return b;
        }

        static Bitmap Load(string full, int list)
        {
            try
            {
                Native.SHFILEINFO fi = new Native.SHFILEINFO();
                IntPtr r = Native.SHGetFileInfo(full, 0, ref fi, (uint)Marshal.SizeOf(fi), 0x4000 /*SHGFI_SYSICONINDEX*/);
                if (r != IntPtr.Zero)
                {
                    Guid iid = new Guid("46EB5926-582E-4017-9FDF-E8998DAA0950");
                    IImageList il = null;
                    if (Native.SHGetImageList(list, ref iid, ref il) == 0 && il != null)
                    {
                        IntPtr h = IntPtr.Zero;
                        il.GetIcon(fi.iIcon, 1 /*ILD_TRANSPARENT*/, ref h);
                        if (h != IntPtr.Zero)
                        {
                            Bitmap bmp;
                            using (Icon ic = Icon.FromHandle(h)) bmp = ic.ToBitmap();
                            Native.DestroyIcon(h);
                            return bmp;
                        }
                    }
                }
            }
            catch { }
            return SystemIcons.WinLogo.ToBitmap();
        }
    }

    // ------------------------------------------------------------------ hiding real desktop icons
    static class Hider
    {
        static readonly HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const FileAttributes HideFlags = FileAttributes.Hidden | FileAttributes.System;

        public static void Load()
        {
            set.Clear();
            try { if (File.Exists(Paths.HiddenFile)) foreach (string l in File.ReadAllLines(Paths.HiddenFile)) if (l.Trim().Length > 0) set.Add(l.Trim()); }
            catch { }
        }

        static void Save()
        {
            try { Directory.CreateDirectory(Paths.DataDir); File.WriteAllLines(Paths.HiddenFile, new List<string>(set).ToArray()); }
            catch { }
        }

        static void Notify(string full) { Native.SHChangeNotify(0x00000800 /*SHCNE_ATTRIBUTES*/, 0x0005 /*SHCNF_PATHW*/, full, IntPtr.Zero); }

        public static void Hide(string full)
        {
            try
            {
                if (!Paths.IsOnDesktop(full)) return;
                if (!File.Exists(full) && !Directory.Exists(full)) return;
                FileAttributes a = File.GetAttributes(full);
                if ((a & HideFlags) != 0) return; // already hidden/system (by us or by someone else): leave it alone
                // Hidden+System: also invisible when Explorer is set to "show hidden files".
                File.SetAttributes(full, a | HideFlags);
                set.Add(full);
                Save();
                Notify(full);
            }
            catch { }
        }

        public static void Unhide(string full)
        {
            if (!set.Contains(full)) return; // only undo what we did
            try
            {
                if (File.Exists(full) || Directory.Exists(full))
                {
                    FileAttributes a = File.GetAttributes(full);
                    File.SetAttributes(full, a & ~HideFlags);
                    Notify(full);
                }
            }
            catch { }
            set.Remove(full);
            Save();
        }

        // Unhide everything we hid that is no longer in a fence.
        public static void Reconcile(HashSet<string> stillFenced)
        {
            foreach (string f in new List<string>(set)) if (!stillFenced.Contains(f)) Unhide(f);
        }

        public static void UnhideAll()
        {
            foreach (string f in new List<string>(set)) Unhide(f);
            RefreshDesktop();
        }

        // Per-file notifications are sometimes missed (e.g. right after files were moved onto the
        // desktop), so also ask Explorer to re-read the desktop folders.
        public static void RefreshDesktop()
        {
            Native.SHChangeNotify(0x00001000 /*SHCNE_UPDATEDIR*/, 0x0005, Paths.Desktop, IntPtr.Zero);
            string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
            if (!string.IsNullOrEmpty(common)) Native.SHChangeNotify(0x00001000, 0x0005, common, IntPtr.Zero);
        }
    }

    // ------------------------------------------------------------------ one fence window
    class FenceForm : Form
    {
        public readonly FenceDef Def;
        readonly App app;
        readonly IntPtr parentWnd;
        readonly float scale;
        readonly Font titleFont, labelFont, hintFont;
        public int W, H;
        int cols, rows, pad, titleH, cellW, cellH, gridX;
        int hot = -1, sel = -1;
        bool dragging; Point dragStart; int origX, origY;
        readonly ToolTip tip = new ToolTip();
        int tipFor = -1;

        public FenceForm(App app, FenceDef def, IntPtr parentWnd)
        {
            this.app = app; Def = def; this.parentWnd = parentWnd;
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            AllowDrop = true;
            scale = app.Scale;
            titleFont = new Font("Segoe UI Semibold", 9.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            labelFont = new Font("Segoe UI", 8.5f * scale, FontStyle.Regular, GraphicsUnit.Point);
            hintFont = new Font("Segoe UI", 8.5f * scale, FontStyle.Italic, GraphicsUnit.Point);
            ComputeLayout();
            Size = new Size(W, H);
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

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            Place();
            Redraw();
        }

        // Make the desktop window (Progman) the owner of this fence. An owned window always stays
        // directly above its owner, so the fence lives on the desktop layer: above the wallpaper and
        // icons, under every app window, and it survives "Show desktop". (Layered *child* windows of
        // Progman do not render on current Windows 11 builds, so we do not re-parent.)
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            SendToDesktop();
        }

        public void SendToDesktop()
        {
            if (parentWnd == IntPtr.Zero || !IsHandleCreated) return;
            Native.SetWindowLongPtr(Handle, -8 /*GWLP_HWNDPARENT = owner*/, parentWnd);
            Native.SetWindowPos(Handle, (IntPtr)1 /*HWND_BOTTOM*/, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        }

        // ---------- layout: size follows the number of items, unless it is locked. A locked fence shows what fits;
        // when there is more, a button in the title bar opens it downwards over whatever is below, and closes it again.
        int baseCellH, gridTop;
        int shown;               // items on show
        bool expanded, hotButton;
        int closedW, closedH;    // size when not expanded: the one that counts for the layout of the desktop
        Rectangle button;        // empty when everything fits

        bool Locked { get { return Def.LockW > 0 && Def.LockH > 0; } }
        public Size ClosedSize { get { return new Size(closedW, closedH); } }

        public void ComputeLayout()
        {
            int n = Def.Items.Count;
            int maxc = Math.Max(1, app.Cfg.MaxColumns);
            cols = Math.Max(1, Math.Min(maxc, n));
            rows = Math.Max(1, (n + cols - 1) / cols);
            int ic = app.Cfg.IconSize;
            pad = S(8);
            titleH = S(28);
            int baseCellW = S(ic + 40);
            baseCellH = S(ic + 46);
            float tw;
            using (Bitmap t = new Bitmap(1, 1))
            using (Graphics g = Graphics.FromImage(t)) tw = g.MeasureString(Def.Name, titleFont).Width;
            int needW = Math.Max(cols * baseCellW + pad * 2, (int)tw + S(32));
            int needH = titleH + S(4) + rows * baseCellH + pad;

            if (app.Cfg.SnapToGrid)
            {
                // Occupy whole desktop-grid cells (minus a small gap) so fence edges line up like icons.
                int gap = app.Gap;
                SpanX = Math.Max(1, (int)Math.Ceiling((needW + gap) / (double)app.GridX));
                SpanY = Math.Max(1, (int)Math.Ceiling((needH + gap) / (double)app.GridY));
                W = SpanX * app.GridX - gap;
                H = SpanY * app.GridY - gap;
            }
            else
            {
                W = needW; H = needH;
                SpanX = (int)Math.Ceiling(W / (double)app.GridX);
                SpanY = (int)Math.Ceiling(H / (double)app.GridY);
            }

            shown = n;
            button = Rectangle.Empty;
            if (Locked)
            {
                int gap = app.Gap;
                SpanX = Def.LockW; SpanY = Def.LockH;
                W = SpanX * app.GridX - gap; H = SpanY * app.GridY - gap;
                cols = Math.Max(1, (W - pad * 2) / baseCellW);
                rows = Math.Max(1, (H - titleH - S(4) - pad) / baseCellH);
            }
            closedW = W; closedH = H;
            int lockedCols = cols, lockedRows = rows;
            bool overflow = Locked && n > cols * rows;
            if (!overflow) expanded = false;
            else if (!expanded) shown = cols * rows;

            // Spread the item cells over the space we got, without letting them get silly wide/tall.
            int contentH = H - titleH - S(4) - pad;
            cellW = Math.Min((W - pad * 2) / cols, baseCellW + S(16));
            cellH = Math.Min(contentH / rows, baseCellH + S(20));
            gridX = (W - cols * cellW) / 2;
            gridTop = titleH + S(4) + (contentH - rows * cellH) / 2;

            if (expanded)
            {
                // More rows of the same cells, so the items already on show stay where they are. Only when the
                // screen is too low for all of them does the fence get wider as well.
                Rectangle wa = Screen.FromPoint(new Point(Def.X + closedW / 2, Def.Y + closedH / 2)).WorkingArea;
                int maxRows = Math.Max(1, (wa.Height - app.Gap - gridTop - pad) / cellH);
                while ((n + cols - 1) / cols > maxRows && (cols + 1) * cellW + gridX * 2 <= wa.Width - app.Gap) cols++;
                rows = (n + cols - 1) / cols;
                W = closedW + (cols - lockedCols) * cellW;
                H = closedH + (rows - lockedRows) * cellH;
            }
            if (overflow)
            {
                int bw = S(expanded ? 26 : 30 + 7 * (n - shown).ToString().Length);
                button = new Rectangle(W - bw - S(6), S(5), bw, titleH - S(10));
            }
        }

        // Where the window goes: at the fence's place, moved up or left if it would leave the screen while expanded.
        Point ViewPos()
        {
            if (!expanded) return new Point(Def.X, Def.Y);
            Rectangle wa = Screen.FromPoint(new Point(Def.X + closedW / 2, Def.Y + closedH / 2)).WorkingArea;
            int m = app.Gap / 2;
            return new Point(Math.Max(wa.Left + m, Math.Min(Def.X, wa.Right - m - W)), Math.Max(wa.Top + m, Math.Min(Def.Y, wa.Bottom - m - H)));
        }

        public void SetExpanded(bool on)
        {
            if (on == expanded) return;
            if (on) foreach (FenceForm f in app.Forms) if (f != this) f.SetExpanded(false); // one at a time
            expanded = on;
            hot = -1; tipFor = -1; tip.SetToolTip(this, null);
            if (on) RaiseOnDesktop();
            Relayout();
            if (!on) SendToDesktop();
        }

        // Above everything else that lives on the desktop layer, but still under all app windows.
        void RaiseOnDesktop()
        {
            if (parentWnd == IntPtr.Zero || !IsHandleCreated) return;
            // Find the highest window that belongs to the desktop, and go directly below the app window above it.
            // Only this window is moved; the others (some belong to other programs) stay as they are.
            IntPtr w = Handle, below = IntPtr.Zero;
            bool higher = false;
            for (int i = 0; i < 5000; i++)
            {
                w = Native.GetWindow(w, 3 /*GW_HWNDPREV*/);
                if (w == IntPtr.Zero || (Native.GetWindowLong(w, -20 /*GWL_EXSTYLE*/) & 8 /*WS_EX_TOPMOST*/) != 0) break;
                if (Native.GetWindow(w, 4 /*GW_OWNER*/) == parentWnd) { higher = true; below = IntPtr.Zero; }
                else if (higher && below == IntPtr.Zero) below = w;
            }
            if (!higher) return; // already the highest
            Native.SetWindowPos(Handle, below /*zero = top of the ordinary windows*/, 0, 0, 0, 0,
                Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE | 0x200 /*SWP_NOOWNERZORDER*/);
        }

        public void SetLocked(bool on)
        {
            if (on == Locked) return;
            Def.LockW = on ? SpanX : 0;
            Def.LockH = on ? SpanY : 0;
            Relayout();
        }

        public bool IsLocked { get { return Locked; } }

        public int SpanX, SpanY; // size in desktop-grid cells

        Rectangle CellRect(int i)
        {
            return new Rectangle(gridX + (i % cols) * cellW, gridTop + (i / cols) * cellH, cellW, cellH);
        }

        int HitItem(Point p)
        {
            for (int i = 0; i < shown; i++) if (CellRect(i).Contains(p)) return i;
            return -1;
        }

        public void Relayout()
        {
            ComputeLayout();
            if (hot >= shown) hot = -1;
            if (sel >= shown) sel = -1;
            if (IsHandleCreated) { Place(); Redraw(); }
        }

        public void Place() { Place(app.Cfg.SnapToGrid); }

        void Place(bool snap)
        {
            if (!IsHandleCreated) return;
            if (Def.X != FenceDef.Unplaced)
            {
                if (snap)
                {
                    Point s = app.Snap(Def.X, Def.Y, closedW, closedH);
                    Def.X = s.X; Def.Y = s.Y;
                }
                else
                {
                    Rectangle vs = SystemInformation.VirtualScreen;
                    Def.X = Math.Max(vs.Left, Math.Min(Def.X, vs.Right - closedW));
                    Def.Y = Math.Max(vs.Top, Math.Min(Def.Y, vs.Bottom - closedH));
                }
            }
            Native.POINT p = new Native.POINT();
            Point at = ViewPos();
            p.x = at.X; p.y = at.Y;
            Native.SetWindowPos(Handle, IntPtr.Zero, p.x, p.y, W, H, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
        }

        // ---------- drawing (per-pixel alpha so the fence is see-through with smooth corners)
        static GraphicsPath RoundRect(RectangleF r, float rad)
        {
            GraphicsPath p = new GraphicsPath();
            float d = rad * 2;
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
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

                RectangleF outer = new RectangleF(0.5f, 0.5f, W - 1.5f, H - 1.5f);
                using (GraphicsPath gp = RoundRect(outer, S(8)))
                {
                    using (Brush b = new SolidBrush(Color.FromArgb(expanded ? 235 : dragging ? 175 : 140, 16, 22, 34))) g.FillPath(b, gp);
                    g.SetClip(gp);
                    using (Brush tb = new SolidBrush(Color.FromArgb(110, 0, 0, 0))) g.FillRectangle(tb, 0, 0, W, titleH);
                    using (Pen sep = new Pen(Color.FromArgb(50, 255, 255, 255))) g.DrawLine(sep, 0, titleH, W, titleH);
                    g.ResetClip();
                    using (Pen p = new Pen(Color.FromArgb(70, 255, 255, 255))) g.DrawPath(p, gp);
                }

                using (StringFormat tf = new StringFormat())
                {
                    tf.Alignment = StringAlignment.Center;
                    tf.LineAlignment = StringAlignment.Center;
                    tf.Trimming = StringTrimming.EllipsisCharacter;
                    tf.FormatFlags = StringFormatFlags.NoWrap;
                    int side = button.IsEmpty ? S(6) : W - button.X + S(4); // same on both sides: the name stays centred
                    RectangleF tr = new RectangleF(side, 0, W - side * 2, titleH);
                    g.DrawString(Def.Name, titleFont, Brushes.White, tr, tf);
                }

                if (!button.IsEmpty) DrawButton(g);

                if (Def.Items.Count == 0)
                {
                    using (StringFormat hf = new StringFormat())
                    using (Brush hb = new SolidBrush(Color.FromArgb(170, 255, 255, 255)))
                    {
                        hf.Alignment = StringAlignment.Center;
                        hf.LineAlignment = StringAlignment.Center;
                        g.DrawString("Drop items here", hintFont, hb, CellRect(0), hf);
                    }
                }

                int ip = S(app.Cfg.IconSize);
                using (StringFormat lf = new StringFormat())
                using (Brush shadow = new SolidBrush(Color.FromArgb(200, 0, 0, 0)))
                {
                    lf.Alignment = StringAlignment.Center;
                    lf.LineAlignment = StringAlignment.Near;
                    lf.Trimming = StringTrimming.EllipsisWord;
                    for (int i = 0; i < shown; i++)
                    {
                        Rectangle c = CellRect(i);
                        if (i == sel || i == hot)
                        {
                            Rectangle hr = Rectangle.Inflate(c, -S(3), -S(2));
                            using (GraphicsPath hp = RoundRect(hr, S(5)))
                            {
                                Color fill = i == sel ? Color.FromArgb(95, 90, 160, 255) : Color.FromArgb(45, 255, 255, 255);
                                using (Brush b = new SolidBrush(fill)) g.FillPath(b, hp);
                                if (i == sel) using (Pen p = new Pen(Color.FromArgb(150, 130, 190, 255))) g.DrawPath(p, hp);
                            }
                        }
                        string full = Paths.Resolve(Def.Items[i]);
                        bool exists = File.Exists(full) || Directory.Exists(full);
                        int top = c.Y + Math.Max(0, (c.Height - baseCellH) / 2); // keep icon+label block centred in the cell
                        Rectangle ir = new Rectangle(c.X + (c.Width - ip) / 2, top + S(6), ip, ip);
                        if (exists) g.DrawImage(IconCache.Get(full, ip), ir);
                        else using (Pen p = new Pen(Color.FromArgb(150, 255, 120, 120), S(2))) g.DrawRectangle(p, ir);

                        RectangleF lr = new RectangleF(c.X + S(2), ir.Bottom + S(4), c.Width - S(4), c.Bottom - ir.Bottom - S(6));
                        string label = Paths.DisplayName(full);
                        RectangleF sr = lr; sr.Offset(S(1), S(1));
                        g.DrawString(label, labelFont, shadow, sr, lf);
                        g.DrawString(label, labelFont, exists ? Brushes.White : Brushes.LightPink, lr, lf);
                    }
                }
            }
            return bmp;
        }

        // "+3 v" when items are hidden, "^" when expanded.
        void DrawButton(Graphics g)
        {
            using (GraphicsPath bp = RoundRect(button, button.Height / 2f - 0.5f))
            {
                using (Brush b = new SolidBrush(hotButton ? Color.FromArgb(230, 86, 150, 240) : Color.FromArgb(70, 255, 255, 255))) g.FillPath(b, bp);
                using (Pen p = new Pen(Color.FromArgb(110, 255, 255, 255))) g.DrawPath(p, bp);
            }
            float cx = expanded ? button.X + button.Width / 2f : button.Right - S(11), cy = button.Y + button.Height / 2f, d = S(3);
            float dir = expanded ? -1 : 1;
            using (Pen p = new Pen(Color.White, 1.6f * scale))
            {
                p.StartCap = p.EndCap = LineCap.Round; p.LineJoin = LineJoin.Round;
                g.DrawLines(p, new PointF[] { new PointF(cx - d, cy - dir * d / 2), new PointF(cx, cy + dir * d / 2), new PointF(cx + d, cy - dir * d / 2) });
            }
            if (expanded) return;
            using (StringFormat bf = new StringFormat())
            {
                bf.Alignment = StringAlignment.Center; bf.LineAlignment = StringAlignment.Center; bf.FormatFlags = StringFormatFlags.NoWrap;
                g.DrawString("+" + (Def.Items.Count - shown), labelFont, Brushes.White, new RectangleF(button.X + S(1), button.Y, button.Width - S(14), button.Height), bf);
            }
        }

        public void Redraw()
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
                bf.BlendOp = 0; bf.SourceConstantAlpha = 255; bf.AlphaFormat = 1; // AC_SRC_ALPHA
                Native.UpdateLayeredWindow(Handle, screen, IntPtr.Zero, ref size, mem, ref src, 0, ref bf, 2 /*ULW_ALPHA*/);
                Native.SelectObject(mem, old);
                Native.DeleteObject(hbmp);
                Native.DeleteDC(mem);
                Native.ReleaseDC(IntPtr.Zero, screen);
            }
        }

        // ---------- mouse
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int hit = HitItem(e.Location);
            if (e.Button == MouseButtons.Left)
            {
                if (button.Contains(e.Location)) { app.ClearSelectionExcept(this); SetExpanded(!expanded); }
                else if (e.Y < titleH)
                {
                    dragging = true;
                    dragStart = Cursor.Position;
                    origX = Def.X; origY = Def.Y;
                    Capture = true;
                    Redraw();
                }
                else if (hit != sel) { app.ClearSelectionExcept(this); sel = hit; Redraw(); }
            }
            else if (e.Button == MouseButtons.Right)
            {
                app.ClearSelectionExcept(this);
                sel = hit; Redraw();
                ShowMenu(hit);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (dragging)
            {
                Point c = Cursor.Position;
                if (expanded && c != dragStart) SetExpanded(false); // only the closed fence is moved
                Def.X = origX + c.X - dragStart.X;
                Def.Y = origY + c.Y - dragStart.Y;
                Place(false); // move freely while dragging; snap to the grid on release (like icons)
                return;
            }
            bool hb = button.Contains(e.Location);
            int h = HitItem(e.Location);
            if (h != hot || hb != hotButton) { hot = h; hotButton = hb; Redraw(); }
            if (hb) h = -2;
            if (h != tipFor)
            {
                tipFor = h;
                tip.SetToolTip(this, h == -2 ? (expanded ? "Show less" : "Show all " + Def.Items.Count + " items") : h >= 0 ? Paths.Resolve(Def.Items[h]) : null);
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (dragging)
            {
                dragging = false;
                Capture = false;
                Place();
                Redraw();
                app.Save();
            }
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            if (hot != -1 || hotButton) { hot = -1; hotButton = false; Redraw(); }
        }

        protected override void OnMouseDoubleClick(MouseEventArgs e)
        {
            base.OnMouseDoubleClick(e);
            if (e.Button != MouseButtons.Left) return;
            int hit = HitItem(e.Location);
            if (hit >= 0) Launch(hit);
        }

        public void ClearSelection() { if (sel != -1) { sel = -1; Redraw(); } }

        void Launch(int i)
        {
            string full = Paths.Resolve(Def.Items[i]);
            try { Process.Start(new ProcessStartInfo(full) { UseShellExecute = true }); }
            catch (Exception ex) { MessageBox.Show("Cannot open " + full + "\n\n" + ex.Message, "Desktop Fences"); }
        }

        // ---------- drag & drop files / folders from Explorer or the desktop
        protected override void OnDragEnter(DragEventArgs e)
        {
            base.OnDragEnter(e);
            e.Effect = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Link : DragDropEffects.None;
        }

        protected override void OnDragDrop(DragEventArgs e)
        {
            base.OnDragDrop(e);
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files != null) app.AddItems(this, files);
        }

        // ---------- right-click menu
        void ShowMenu(int idx)
        {
            ContextMenuStrip m = new ContextMenuStrip();
            if (idx >= 0)
            {
                string full = Paths.Resolve(Def.Items[idx]);
                m.Items.Add("Open", null, delegate { Launch(idx); });
                m.Items.Add("Open file location", null, delegate
                {
                    try { Process.Start("explorer.exe", "/select,\"" + full + "\""); } catch { }
                });
                ToolStripMenuItem mv = new ToolStripMenuItem("Move to fence");
                foreach (FenceForm f in app.Forms)
                {
                    if (f == this) continue;
                    FenceForm target = f;
                    mv.DropDownItems.Add(target.Def.Name, null, delegate { app.MoveItem(this, idx, target); });
                }
                if (mv.DropDownItems.Count > 0) m.Items.Add(mv);
                m.Items.Add("Remove from fence (back to desktop)", null, delegate { app.RemoveItem(this, idx); });
                m.Items.Add("Delete (move to Recycle Bin)", null, delegate { app.DeleteItem(this, idx); });
                m.Items.Add(new ToolStripSeparator());
            }
            m.Items.Add("Rename fence...", null, delegate { app.RenameFence(this); });
            m.Items.Add("Add files...", null, delegate { app.AddFilesDialog(this); });
            m.Items.Add("Add folder...", null, delegate { app.AddFolderDialog(this); });
            ToolStripMenuItem lk = new ToolStripMenuItem("Lock size");
            lk.Checked = Locked;
            lk.Click += delegate { SetLocked(!Locked); app.Save(); };
            m.Items.Add(lk);
            m.Items.Add(new ToolStripSeparator()); // apart from the harmless ones, so it is not hit by accident
            m.Items.Add("Delete fence...", null, delegate { app.DeleteFence(this); });
            m.Items.Add(new ToolStripSeparator());
            app.AppendGlobalItems(m.Items);
            m.Closed += delegate { BeginInvoke((MethodInvoker)delegate { m.Dispose(); }); };
            app.Foreground();
            m.Show(Cursor.Position);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { titleFont.Dispose(); labelFont.Dispose(); hintFont.Dispose(); tip.Dispose(); }
            base.Dispose(disposing);
        }
    }

    // ------------------------------------------------------------------ app
    class HelperForm : Form
    {
        protected override bool ShowWithoutActivation { get { return true; } } // do not take focus at startup
    }

    class App : ApplicationContext
    {
        public Config Cfg;
        public readonly List<FenceForm> Forms = new List<FenceForm>();
        public readonly float Scale;
        readonly NotifyIcon tray;
        readonly Form helper;
        readonly System.Windows.Forms.Timer watchdog;
        IntPtr progman;
        bool configBroken;

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string RunName = "DesktopFences";

        public App()
        {
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero)) Scale = g.DpiX / 96f;
            Hider.Load();

            helper = new HelperForm();
            helper.FormBorderStyle = FormBorderStyle.None;
            helper.ShowInTaskbar = false;
            helper.StartPosition = FormStartPosition.Manual;
            helper.Location = new Point(-32000, -32000);
            helper.Size = new Size(1, 1);
            helper.Opacity = 0; // invisible and click-through; only used as owner for menus/dialogs
            helper.Show();

            tray = new NotifyIcon();
            tray.Icon = MakeTrayIcon();
            tray.Text = "Desktop Fences";
            ContextMenuStrip tm = new ContextMenuStrip();
            tm.Opening += delegate { tm.Items.Clear(); AppendGlobalItems(tm.Items); };
            tm.Items.Add("-");
            tray.ContextMenuStrip = tm;
            tray.Visible = true;

            LoadConfig();
            BuildAll();

            // If Explorer restarts, the desktop window is recreated and our fences vanish with it: rebuild.
            watchdog = new System.Windows.Forms.Timer();
            watchdog.Interval = 3000;
            watchdog.Tick += delegate
            {
                if (progman != IntPtr.Zero && !Native.IsWindow(progman)) BuildAll();
                else if (progman == IntPtr.Zero && Native.FindWindow("Progman", null) != IntPtr.Zero) BuildAll();
            };
            watchdog.Start();
        }

        static Icon MakeTrayIcon()
        {
            using (Bitmap b = new Bitmap(32, 32))
            {
                using (Graphics g = Graphics.FromImage(b))
                {
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Color.Transparent);
                    using (Brush bg = new SolidBrush(Color.FromArgb(255, 40, 120, 220))) g.FillRectangle(bg, 2, 2, 28, 28);
                    using (Brush fg = new SolidBrush(Color.White))
                    {
                        g.FillRectangle(fg, 6, 6, 9, 9); g.FillRectangle(fg, 17, 6, 9, 9);
                        g.FillRectangle(fg, 6, 17, 9, 9); g.FillRectangle(fg, 17, 17, 9, 9);
                    }
                }
                return Icon.FromHandle(b.GetHicon());
            }
        }

        public void Foreground() { Native.SetForegroundWindow(helper.Handle); }

        // ---------- config
        void LoadConfig()
        {
            Config c = null;
            configBroken = false;
            try
            {
                if (File.Exists(Paths.ConfigFile))
                    c = new JavaScriptSerializer().Deserialize<Config>(File.ReadAllText(Paths.ConfigFile));
            }
            catch (Exception ex)
            {
                configBroken = true;
                MessageBox.Show("Cannot read " + Paths.ConfigFile + "\n\n" + ex.Message +
                    "\n\nFix the file and choose 'Reload config'. It will not be overwritten until then.", "Desktop Fences");
            }
            if (c == null)
            {
                c = new Config();
                FenceDef d = new FenceDef(); d.Name = "My Fence";
                c.Fences.Add(d);
            }
            if (c.Fences == null) c.Fences = new List<FenceDef>();
            foreach (FenceDef d in c.Fences)
            {
                if (d.Items == null) d.Items = new List<string>();
                if (string.IsNullOrEmpty(d.Name)) d.Name = "Fence";
            }
            if (c.Devices == null) c.Devices = new List<DeviceDef>();
            foreach (DeviceDef d in c.Devices) if (d.Ports == null) d.Ports = new List<int>();
            c.IconSize = Math.Max(16, Math.Min(128, c.IconSize <= 0 ? 48 : c.IconSize));
            c.MaxColumns = Math.Max(1, Math.Min(12, c.MaxColumns <= 0 ? 4 : c.MaxColumns));
            Cfg = c;
        }

        public void Save()
        {
            if (configBroken) return;
            try
            {
                Directory.CreateDirectory(Paths.DataDir);
                File.WriteAllText(Paths.ConfigFile, Pretty(new JavaScriptSerializer().Serialize(Cfg)), new UTF8Encoding(false));
            }
            catch (Exception ex) { MessageBox.Show("Cannot save config: " + ex.Message, "Desktop Fences"); }
        }

        static string Pretty(string json)
        {
            json = json.Replace("\\u0026", "&").Replace("\\u0027", "'").Replace("\\u003c", "<").Replace("\\u003e", ">");
            StringBuilder sb = new StringBuilder();
            int ind = 0; bool inStr = false;
            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];
                if (inStr)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < json.Length) sb.Append(json[++i]);
                    else if (c == '"') inStr = false;
                    continue;
                }
                switch (c)
                {
                    case '"': inStr = true; sb.Append(c); break;
                    case '{':
                    case '[':
                        if (i + 1 < json.Length && (json[i + 1] == '}' || json[i + 1] == ']')) { sb.Append(c).Append(json[++i]); break; }
                        sb.Append(c); ind++; sb.Append("\r\n").Append(' ', ind * 2); break;
                    case '}':
                    case ']':
                        ind--; sb.Append("\r\n").Append(' ', ind * 2).Append(c); break;
                    case ',': sb.Append(c).Append("\r\n").Append(' ', ind * 2); break;
                    case ':': sb.Append(": "); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        // ---------- build all fence windows
        void BuildAll()
        {
            foreach (FenceForm f in Forms) { f.Close(); f.Dispose(); }
            Forms.Clear();
            IconCache.Clear();
            progman = Native.FindWindow("Progman", null);
            ReadGrid();

            foreach (FenceDef d in Cfg.Fences) Forms.Add(new FenceForm(this, d, progman));
            bool arranged = ArrangeUnplaced();
            foreach (FenceForm f in Forms) f.Show();

            HashSet<string> fenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (FenceDef d in Cfg.Fences)
                foreach (string it in d.Items)
                {
                    string full = Paths.Resolve(it);
                    fenced.Add(full);
                    if (Cfg.HideOriginals) Hider.Hide(full);
                }
            if (Cfg.HideOriginals) Hider.Reconcile(fenced); else Hider.UnhideAll();
            Hider.RefreshDesktop();
            ShowMedia();
            ShowNet();
            ShowRadar();
            ShowPerf();
            ShowCreditsStrip();
            ShowClock();
            if (arranged || !File.Exists(Paths.ConfigFile)) Save();
        }

        // ---------- desktop icon grid
        public int GridX = 78, GridY = 98;
        public int Gap { get { return Math.Max(4, (int)Math.Round(8 * Scale)); } }

        // Ask the desktop's own icon list view for its spacing, so fences use exactly the icon grid.
        void ReadGrid()
        {
            int gx = 0, gy = 0;
            try
            {
                IntPtr dv = Native.FindWindowEx(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
                IntPtr w = IntPtr.Zero;
                while (dv == IntPtr.Zero && (w = Native.FindWindowEx(IntPtr.Zero, w, "WorkerW", null)) != IntPtr.Zero)
                    dv = Native.FindWindowEx(w, IntPtr.Zero, "SHELLDLL_DefView", null);
                IntPtr lv = dv == IntPtr.Zero ? IntPtr.Zero : Native.FindWindowEx(dv, IntPtr.Zero, "SysListView32", null);
                if (lv != IntPtr.Zero)
                {
                    long s = (long)Native.SendMessage(lv, 0x1033 /*LVM_GETITEMSPACING*/, IntPtr.Zero, IntPtr.Zero);
                    gx = (int)(s & 0xFFFF); gy = (int)((s >> 16) & 0xFFFF);
                }
            }
            catch { }
            if (gx < 32 || gy < 32) { gx = (int)Math.Round(78 * Scale); gy = (int)Math.Round(98 * Scale); }
            GridX = gx; GridY = gy;
        }

        // Nearest grid cell for a fence of size w×h at (x,y); cells start at the work area's top-left,
        // just like desktop icons (so a fence lines up with the icon columns/rows).
        public Point Snap(int x, int y, int w, int h)
        {
            Rectangle wa = Screen.FromPoint(new Point(x + w / 2, y + h / 2)).WorkingArea;
            int g = Gap;
            int col = (int)Math.Round((x - wa.Left - g / 2.0) / GridX);
            int row = (int)Math.Round((y - wa.Top - g / 2.0) / GridY);
            int maxCol = Math.Max(0, (wa.Width - w - g / 2) / GridX);
            int maxRow = Math.Max(0, (wa.Height - h - g / 2) / GridY);
            col = Math.Max(0, Math.Min(col, maxCol));
            row = Math.Max(0, Math.Min(row, maxRow));
            return new Point(wa.Left + col * GridX + g / 2, wa.Top + row * GridY + g / 2);
        }

        // Fences without a position are laid out on the grid in balanced columns,
        // starting at ArrangeStartColumn (column 0 is left for This PC, Recycle Bin, ...).
        bool ArrangeUnplaced()
        {
            List<FenceForm> todo = Forms.FindAll(f => f.Def.X == FenceDef.Unplaced);
            if (todo.Count == 0) return false;
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int rowsAvail = Math.Max(1, wa.Height / GridY);
            int total = 0, tallest = 0;
            foreach (FenceForm f in todo) { total += f.SpanY; tallest = Math.Max(tallest, f.SpanY); }
            int ncol = Math.Max(1, (int)Math.Ceiling(total / (double)rowsAvail));
            int target = Math.Min(rowsAvail, Math.Max(tallest, (int)Math.Ceiling(total / (double)ncol)));
            int col = Math.Max(0, Cfg.ArrangeStartColumn), row = 0, span = 0, g = Gap;
            foreach (FenceForm f in todo)
            {
                if (row > 0 && row + f.SpanY > target) { col += span; row = 0; span = 0; }
                f.Def.X = wa.Left + col * GridX + g / 2;
                f.Def.Y = wa.Top + row * GridY + g / 2;
                row += f.SpanY;
                span = Math.Max(span, f.SpanX);
            }
            return true;
        }

        // ---------- media player zone
        MediaWidget media;

        void ShowMedia()
        {
            if (media != null) { media.Close(); media.Dispose(); media = null; }
            if (!Cfg.MediaWidget) return;
            try
            {
                media = new MediaWidget(this, progman);
                media.Show();
                if (perf != null) perf.ToBottom();
            }
            catch (Exception ex)
            {
                media = null;
                tray.ShowBalloonTip(4000, "Desktop Fences", "Media player could not start: " + ex.Message, ToolTipIcon.Warning);
            }
        }

        public void SetMediaWidget(bool on)
        {
            Cfg.MediaWidget = on;
            Save();
            ShowMedia();
        }

        // ---------- connection bubble
        NetBubble net;

        void ShowNet()
        {
            if (net != null) { net.Close(); net.Dispose(); net = null; }
            if (!Cfg.NetBubble) return;
            try
            {
                net = new NetBubble(this, progman);
                net.Show();
            }
            catch (Exception ex)
            {
                net = null;
                tray.ShowBalloonTip(4000, "Desktop Fences", "Connection bubble could not start: " + ex.Message, ToolTipIcon.Warning);
            }
        }

        public void SetNetBubble(bool on)
        {
            Cfg.NetBubble = on;
            Save();
            ShowNet();
        }

        // ---------- device radar
        RadarWidget radar;

        void ShowRadar()
        {
            if (radar != null) { radar.Close(); radar.Dispose(); radar = null; }
            if (!Cfg.Radar) return;
            radar = new RadarWidget(this, progman);
            radar.Show();
            if (perf != null) perf.ToBottom();
        }

        public void SetRadar(bool on)
        {
            Cfg.Radar = on;
            Save();
            ShowRadar();
        }

        // ---------- performance graphs
        PerfWidget perf;

        void ShowPerf()
        {
            if (perf != null) { perf.Close(); perf.Dispose(); perf = null; }
            if (!Cfg.Perf) return;
            perf = new PerfWidget(this, progman);
            perf.Show();
        }

        public void SetPerf(bool on)
        {
            Cfg.Perf = on;
            Save();
            ShowPerf();
        }

        // ---------- clock
        ClockWidget clock;

        void ShowClock()
        {
            if (clock != null) { clock.Close(); clock.Dispose(); clock = null; }
            if (!Cfg.Clock) return;
            clock = new ClockWidget(this, progman);
            clock.Show();
        }

        public void SetClock(bool on)
        {
            Cfg.Clock = on;
            Save();
            ShowClock();
        }

        // ---------- credits
        CreditsWidget credits;

        void ShowCreditsStrip()
        {
            if (credits != null) { credits.Close(); credits.Dispose(); credits = null; }
            if (!Cfg.ShowCredits || string.IsNullOrWhiteSpace(Cfg.Credits)) return;
            credits = new CreditsWidget(this, progman);
            credits.Show();
        }

        public void SetCredits(bool on)
        {
            Cfg.ShowCredits = on;
            Save();
            ShowCreditsStrip();
        }

        // A free place of spanX x spanY grid cells for a new zone, looking from the right edge inwards (each column
        // from the top, or from the bottom) and keeping clear of the fences and the other zones at their full size.
        public Point FreeSpot(int spanX, int spanY, bool fromBottom)
        {
            Rectangle wa = Screen.PrimaryScreen.WorkingArea;
            int cols = wa.Width / GridX, rowsAvail = wa.Height / GridY, g = Gap;
            List<Rectangle> taken = new List<Rectangle>();
            foreach (FenceForm f in Forms) taken.Add(new Rectangle(new Point(f.Def.X, f.Def.Y), f.ClosedSize));
            if (Cfg.MediaWidget)
            {
                int mx = MediaWidget.SpanX, my = MediaWidget.SpanY + MediaWidget.EqSpanY;
                taken.Add(new Rectangle(wa.Left + (cols - mx) * GridX, wa.Top + (rowsAvail - my) * GridY, mx * GridX, my * GridY));
            }
            if (Cfg.NetBubble) taken.Add(new Rectangle(wa.Left + (cols - 1) * GridX, wa.Top, GridX, GridY));
            if (credits != null) taken.Add(credits.Area);
            if (Cfg.Clock && Cfg.ClockX != FenceDef.Unplaced)
                taken.Add(new Rectangle(Cfg.ClockX, Cfg.ClockY, ClockWidget.SpanX * GridX - g, ClockWidget.SpanY * GridY - g));
            if (Cfg.Radar && Cfg.RadarX != FenceDef.Unplaced)
                taken.Add(new Rectangle(Cfg.RadarX, Cfg.RadarY, RadarWidget.SpanX * GridX - g, 4 * GridY - g));
            if (Cfg.Perf && Cfg.PerfX != FenceDef.Unplaced)
                taken.Add(new Rectangle(Cfg.PerfX, Cfg.PerfY, PerfWidget.SpanX * GridX - g, PerfWidget.SpanY * GridY - g));
            for (int c = cols - spanX; c >= 0; c--)
                for (int i = 0; i + spanY <= rowsAvail; i++)
                {
                    int r = fromBottom ? rowsAvail - spanY - i : i;
                    Rectangle t = new Rectangle(wa.Left + c * GridX + g / 2, wa.Top + r * GridY + g / 2, spanX * GridX - g, spanY * GridY - g);
                    if (!taken.Exists(x => x.IntersectsWith(t))) return t.Location;
                }
            return new Point(wa.Left + Math.Max(0, cols - spanX) * GridX + g / 2, wa.Top + g / 2);
        }

        // Run something after the current event, even if the widget that asked is gone by then.
        public void Later(MethodInvoker f) { if (helper.IsHandleCreated) helper.BeginInvoke(f); }

        public void AutoArrange()
        {
            foreach (FenceDef d in Cfg.Fences) { d.X = FenceDef.Unplaced; d.Y = FenceDef.Unplaced; }
            Cfg.RadarX = Cfg.RadarY = Cfg.PerfX = Cfg.PerfY = Cfg.ClockX = Cfg.ClockY = FenceDef.Unplaced;
            BuildAll();
            Save();
        }

        public void ClearSelectionExcept(FenceForm keep)
        {
            foreach (FenceForm f in Forms) if (f != keep) f.ClearSelection();
        }

        // ---------- item operations
        public void AddItems(FenceForm target, IEnumerable<string> files)
        {
            foreach (string file in files)
            {
                string stored = Paths.ToStored(file);
                bool already = false;
                foreach (FenceForm o in Forms)
                {
                    int k = o.Def.Items.FindIndex(s => string.Equals(s, stored, StringComparison.OrdinalIgnoreCase));
                    if (k < 0) continue;
                    if (o == target) { already = true; continue; }
                    o.Def.Items.RemoveAt(k); // moving from another fence
                    o.Relayout();
                }
                if (already) continue;
                target.Def.Items.Add(stored);
                if (Cfg.HideOriginals) Hider.Hide(Paths.Resolve(stored));
            }
            target.Relayout();
            Save();
        }

        public void MoveItem(FenceForm from, int idx, FenceForm to)
        {
            string it = from.Def.Items[idx];
            from.Def.Items.RemoveAt(idx);
            to.Def.Items.Add(it);
            from.Relayout(); to.Relayout();
            Save();
        }

        public void RemoveItem(FenceForm from, int idx)
        {
            string it = from.Def.Items[idx];
            from.Def.Items.RemoveAt(idx);
            Hider.Unhide(Paths.Resolve(it));
            from.Relayout();
            Save();
        }

        // Really delete the file/folder behind an item: it goes to the Recycle Bin (recoverable).
        public void DeleteItem(FenceForm from, int idx)
        {
            string stored = from.Def.Items[idx];
            string full = Paths.Resolve(stored);
            bool isDir = Directory.Exists(full);
            if (!isDir && !File.Exists(full)) { RemoveItem(from, idx); return; } // already gone: just drop it

            Foreground();
            string what = (isDir ? "folder" : "item") + " \"" + Paths.DisplayName(full) + "\"";
            if (MessageBox.Show(helper, "Move the " + what + " to the Recycle Bin?\n\n" + full,
                "Desktop Fences", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

            // Clear our Hidden+System first, so it is visible again if restored from the Recycle Bin.
            Hider.Unhide(full);
            try
            {
                if (isDir)
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(full,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                        Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
                else
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(full,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin,
                        Microsoft.VisualBasic.FileIO.UICancelOption.ThrowException);
            }
            catch (Exception ex)
            {
                // Cancelled or failed (e.g. file in use): put it back the way it was.
                if (Cfg.HideOriginals) Hider.Hide(full);
                if (!(ex is OperationCanceledException))
                    MessageBox.Show(helper, "Could not delete " + full + "\n\n" + ex.Message, "Desktop Fences");
                return;
            }
            int k = from.Def.Items.IndexOf(stored);
            if (k >= 0) from.Def.Items.RemoveAt(k);
            from.Relayout();
            Hider.RefreshDesktop();
            Save();
        }

        public void RenameFence(FenceForm f)
        {
            Foreground();
            string n = Microsoft.VisualBasic.Interaction.InputBox("Fence name:", "Rename fence", f.Def.Name);
            if (string.IsNullOrWhiteSpace(n)) return;
            f.Def.Name = n.Trim();
            f.Relayout();
            Save();
        }

        public void AddFilesDialog(FenceForm f)
        {
            Foreground();
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Multiselect = true;
                d.DereferenceLinks = false;
                d.InitialDirectory = Paths.Desktop;
                d.Title = "Add to " + f.Def.Name;
                if (d.ShowDialog(helper) == DialogResult.OK) AddItems(f, d.FileNames);
            }
        }

        public void AddFolderDialog(FenceForm f)
        {
            Foreground();
            using (FolderBrowserDialog d = new FolderBrowserDialog())
            {
                d.Description = "Add a folder to " + f.Def.Name;
                d.SelectedPath = Paths.Desktop;
                if (d.ShowDialog(helper) == DialogResult.OK) AddItems(f, new string[] { d.SelectedPath });
            }
        }

        public void DeleteFence(FenceForm f)
        {
            Foreground();
            if (!DeleteFenceDialog.Ask(helper, Screen.FromHandle(f.Handle), f.Def.Name, f.Def.Items.Count, Scale)) return;
            foreach (string it in f.Def.Items) Hider.Unhide(Paths.Resolve(it));
            Cfg.Fences.Remove(f.Def);
            Forms.Remove(f);
            f.Close(); f.Dispose();
            Save();
        }

        public void NewFence()
        {
            FenceDef d = new FenceDef();
            d.Name = "New Fence";
            Point c = Cursor.Position;
            d.X = c.X - (int)(60 * Scale); d.Y = c.Y - (int)(14 * Scale);
            Cfg.Fences.Add(d);
            FenceForm f = new FenceForm(this, d, progman);
            Forms.Add(f);
            f.Show();
            Save();
        }

        static bool StartupEnabled()
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(RunKey)) return k != null && k.GetValue(RunName) != null;
        }

        static void SetStartup(bool on)
        {
            using (RegistryKey k = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (on) k.SetValue(RunName, "\"" + Application.ExecutablePath + "\"");
                else k.DeleteValue(RunName, false);
            }
        }

        public void AppendGlobalItems(ToolStripItemCollection items)
        {
            items.Add("New fence", null, delegate { NewFence(); });
            items.Add("Auto-arrange fences", null, delegate { AutoArrange(); });
            ToolStripMenuItem snap = new ToolStripMenuItem("Snap to icon grid");
            snap.Checked = Cfg.SnapToGrid;
            snap.Click += delegate { Cfg.SnapToGrid = !Cfg.SnapToGrid; foreach (FenceForm f in Forms) f.Relayout(); Save(); };
            items.Add(snap);
            ToolStripMenuItem lk = new ToolStripMenuItem("Lock fence sizes");
            lk.Checked = Forms.Count > 0 && Forms.TrueForAll(f => f.IsLocked);
            lk.Click += delegate { bool on = !lk.Checked; foreach (FenceForm f in Forms) f.SetLocked(on); Save(); };
            items.Add(lk);
            ToolStripMenuItem mp = new ToolStripMenuItem("Show media player (bottom-right)");
            mp.Checked = Cfg.MediaWidget;
            mp.Click += delegate { SetMediaWidget(!Cfg.MediaWidget); };
            items.Add(mp);
            ToolStripMenuItem nb = new ToolStripMenuItem("Show connection bubble (top-right)");
            nb.Checked = Cfg.NetBubble;
            nb.Click += delegate { SetNetBubble(!Cfg.NetBubble); };
            items.Add(nb);
            ToolStripMenuItem rd = new ToolStripMenuItem("Show Device Radar");
            rd.Checked = Cfg.Radar;
            rd.Click += delegate { SetRadar(!Cfg.Radar); };
            items.Add(rd);
            ToolStripMenuItem pf = new ToolStripMenuItem("Show performance graphs");
            pf.Checked = Cfg.Perf;
            pf.Click += delegate { SetPerf(!Cfg.Perf); };
            items.Add(pf);
            ToolStripMenuItem cr = new ToolStripMenuItem("Show credits");
            cr.Checked = Cfg.ShowCredits;
            cr.Click += delegate { SetCredits(!Cfg.ShowCredits); };
            items.Add(cr);
            ToolStripMenuItem ck = new ToolStripMenuItem("Show clock");
            ck.Checked = Cfg.Clock;
            ck.Click += delegate { SetClock(!Cfg.Clock); };
            items.Add(ck);
            items.Add("Reload config", null, delegate { LoadConfig(); BuildAll(); });
            items.Add("Open config file", null, delegate
            {
                Save();
                try { Process.Start("notepad.exe", "\"" + Paths.ConfigFile + "\""); } catch { }
            });
            ToolStripMenuItem st = new ToolStripMenuItem("Start with Windows");
            st.Checked = StartupEnabled();
            st.Click += delegate { SetStartup(!StartupEnabled()); };
            items.Add(st);
            items.Add(new ToolStripSeparator());
            items.Add("Exit (show desktop icons again)", null, delegate { Quit(); });
        }

        void Quit()
        {
            watchdog.Stop();
            Hider.UnhideAll();
            foreach (FenceForm f in Forms) { f.Close(); f.Dispose(); }
            Forms.Clear();
            if (media != null) { media.Close(); media.Dispose(); media = null; }
            if (net != null) { net.Close(); net.Dispose(); net = null; }
            if (radar != null) { radar.Close(); radar.Dispose(); radar = null; }
            if (perf != null) { perf.Close(); perf.Dispose(); perf = null; }
            if (credits != null) { credits.Close(); credits.Dispose(); credits = null; }
            if (clock != null) { clock.Close(); clock.Dispose(); clock = null; }
            tray.Visible = false;
            tray.Dispose();
            helper.Close();
            ExitThread();
        }
    }

    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--restore")
            {
                Hider.Load();
                Hider.UnhideAll();
                return;
            }
            bool created;
            using (Mutex m = new Mutex(true, "DesktopFences_SingleInstance", out created))
            {
                if (!created) return;
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                Application.Run(new App());
            }
        }
    }
}
