// DeleteFenceDialog.cs - asks before a fence is deleted, in letters too large to miss.
// Cancel is the default (Enter, Esc, closing the window), and Delete can only be pressed after a moment.

using System;
using System.Drawing;
using System.Windows.Forms;

namespace DesktopFences
{
    class DeleteFenceDialog : Form
    {
        const int WaitSeconds = 2;
        readonly Button delete, cancel;
        readonly Timer timer = new Timer();
        readonly string deleteText;
        readonly Font title, name, body, buttons;
        int left = WaitSeconds;

        // Thai for people who type Thai, English for everyone else.
        static bool Thai()
        {
            foreach (InputLanguage l in InputLanguage.InstalledInputLanguages)
                if (l.Culture.TwoLetterISOLanguageName == "th") return true;
            return false;
        }

        public DeleteFenceDialog(string fence, int items, float scale) : this(fence, items, scale, Thai()) { }

        internal DeleteFenceDialog(string fence, int items, float scale, bool thai)
        {
            Func<float, int> S = v => (int)Math.Round(v * scale);
            title = new Font("Segoe UI Semibold", 24f, FontStyle.Regular, GraphicsUnit.Point);
            name = new Font("Segoe UI", 28f, FontStyle.Bold, GraphicsUnit.Point);
            body = new Font("Segoe UI", 15f, FontStyle.Regular, GraphicsUnit.Point);
            buttons = new Font("Segoe UI Semibold", 13f, FontStyle.Regular, GraphicsUnit.Point);

            Text = "Desktop Fences";
            AutoScaleMode = AutoScaleMode.None;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(28, 32, 40);
            ForeColor = Color.White;

            int w = S(680), x = S(32), inner = w - x * 2, y = S(24);
            Panel stripe = new Panel();
            stripe.BackColor = Color.FromArgb(214, 60, 60);
            stripe.SetBounds(0, 0, w, S(8));
            Controls.Add(stripe);

            y = Add(thai ? "ลบ fence นี้จริงๆ ใช่ไหม?" : "Really delete this fence?", title, Color.White, x, y, inner, S(200)) + S(6);
            y = Add(fence, name, Color.FromArgb(255, 128, 118), x, y, inner, S(110)) + S(14);
            string what = thai
                ? (items == 0 ? "fence นี้ว่างอยู่" : "ไอคอน " + items + " รายการจะถูกนำออกจากโซนนี้\nไฟล์และโฟลเดอร์ของคุณจะไม่ถูกลบ")
                    + "\n\n" + (items == 0 ? "" : "แต่") + "ชื่อ ตำแหน่ง และการจัดกลุ่มของ fence นี้จะหายไป และกู้คืนไม่ได้"
                : (items == 0 ? "This fence is empty." : items + (items == 1 ? " item leaves" : " items leave") + " this fence.\nYour files and folders are not deleted.")
                    + "\n\nThe fence's name, place and grouping are lost, and cannot be restored.";
            y = Add(what, body, Color.FromArgb(222, 226, 232), x, y, inner, S(400)) + S(26);

            deleteText = thai ? "ลบ fence" : "Delete fence";
            int bh = S(52), bw = (inner - S(16)) / 2;
            cancel = MakeButton(thai ? "ยกเลิก" : "Cancel", Color.FromArgb(62, 120, 214), x, y, bw, bh);
            delete = MakeButton(deleteText, Color.FromArgb(150, 42, 42), x + bw + S(16), y, bw, bh);
            cancel.TabIndex = 0; delete.TabIndex = 1;
            cancel.DialogResult = DialogResult.Cancel;
            delete.Paint += delegate(object o, PaintEventArgs e)
            {
                if (delete.Enabled) return; // Windows draws the text of a disabled button too dark to read
                e.Graphics.Clear(delete.BackColor);
                TextRenderer.DrawText(e.Graphics, delete.Text, buttons, delete.ClientRectangle, Color.FromArgb(205, 180, 182),
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            };
            delete.Click += delegate { if (left <= 0) DialogResult = DialogResult.OK; };
            CancelButton = cancel; AcceptButton = cancel; ActiveControl = cancel;
            ClientSize = new Size(w, y + bh + S(28));

            Count();
            timer.Interval = 1000;
            timer.Tick += delegate { left--; Count(); };
        }

        int Add(string text, Font f, Color c, int x, int y, int width, int maxHeight)
        {
            Label l = new Label();
            l.UseMnemonic = false; // a fence may be called "3D & Design"
            l.AutoEllipsis = true;
            l.Font = f; l.ForeColor = c; l.Text = text;
            Size s = TextRenderer.MeasureText(text, f, new Size(width, 0), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix);
            l.SetBounds(x, y, width, Math.Min(maxHeight, s.Height + 4));
            Controls.Add(l);
            return l.Bottom;
        }

        Button MakeButton(string text, Color back, int x, int y, int w, int h)
        {
            Button b = new Button();
            b.Text = text; b.Font = buttons;
            b.FlatStyle = FlatStyle.Flat; b.FlatAppearance.BorderSize = 0;
            b.BackColor = back; b.ForeColor = Color.White;
            b.SetBounds(x, y, w, h);
            Controls.Add(b);
            return b;
        }

        // The button counts down before it works, so a double click or a quick hand does not delete anything.
        void Count()
        {
            bool ready = left <= 0;
            if (ready) timer.Stop();
            delete.Enabled = ready;
            delete.Text = ready ? deleteText : deleteText + "  (" + left + ")";
            delete.BackColor = ready ? Color.FromArgb(206, 52, 52) : Color.FromArgb(74, 48, 52);
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            Activate();
            cancel.Focus();
            timer.Start();
        }

        // True only when the user pressed Delete.
        public static bool Ask(IWin32Window owner, Screen screen, string fence, int items, float scale)
        {
            using (DeleteFenceDialog d = new DeleteFenceDialog(fence, items, scale))
            {
                Rectangle wa = screen.WorkingArea;
                d.Location = new Point(wa.Left + (wa.Width - d.Width) / 2, wa.Top + (wa.Height - d.Height) / 2);
                return d.ShowDialog(owner) == DialogResult.OK;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { timer.Dispose(); title.Dispose(); name.Dispose(); body.Dispose(); buttons.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
