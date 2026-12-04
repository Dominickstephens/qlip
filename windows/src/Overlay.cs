using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace Qlip
{
    /// <summary>
    /// A small label that appears briefly next to the text caret (or the mouse pointer
    /// when the focused app does not report a caret). It never takes focus and clicks
    /// pass straight through it.
    /// </summary>
    internal sealed class Overlay : Form
    {
        private const int WS_EX_TOPMOST = 0x8, WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000;

        private readonly Timer hide = new Timer();
        private readonly Font titleFont = new Font("Segoe UI", 10f, FontStyle.Bold);
        private readonly Font detailFont = new Font("Segoe UI", 8.5f);
        private readonly float scale;
        private string title = "", detail = "";
        private Color accent = Color.Gray;

        public Overlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            BackColor = Color.FromArgb(32, 32, 36);
            Opacity = 0.95;
            DoubleBuffered = true;
            hide.Interval = 1500;
            hide.Tick += delegate { hide.Stop(); Hide(); };
            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;
        }

        protected override bool ShowWithoutActivation { get { return true; } }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOPMOST | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        private int Px(float v) { return (int)Math.Round(v * scale); }

        public void Flash(string titleText, string detailText, Color accentColor)
        {
            title = titleText ?? "";
            detail = detailText ?? "";
            accent = accentColor;

            Size t = TextRenderer.MeasureText(title, titleFont, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            Size d = detail.Length > 0 ? TextRenderer.MeasureText(detail, detailFont, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine) : Size.Empty;
            int width = Px(6) + Px(12) + Math.Max(t.Width, d.Width) + Px(12);
            int height = Px(8) + t.Height + (detail.Length > 0 ? d.Height + Px(1) : 0) + Px(8);

            Point anchor = FocusPoint();
            Rectangle area = Screen.FromPoint(anchor).WorkingArea;
            int x = Math.Max(area.Left, Math.Min(anchor.X + Px(12), area.Right - width));
            int y = anchor.Y + Px(18);
            if (y + height > area.Bottom) y = anchor.Y - height - Px(18);

            Bounds = new Rectangle(x, y, width, height);
            using (GraphicsPath path = Rounded(new Rectangle(0, 0, width, height), Px(7)))
                Region = new Region(path);

            if (!Visible) Native.ShowWindow(Handle, Native.SW_SHOWNOACTIVATE);
            Invalidate();
            hide.Stop();
            hide.Start();
        }

        /// <summary>Where the user is looking: the text caret if the focused window exposes one, else the mouse.</summary>
        private static Point FocusPoint()
        {
            try
            {
                Native.GUITHREADINFO info = new Native.GUITHREADINFO();
                info.cbSize = Marshal.SizeOf(typeof(Native.GUITHREADINFO));
                if (Native.GetGUIThreadInfo(0, ref info) && info.hwndCaret != IntPtr.Zero && info.rcCaret.Bottom > info.rcCaret.Top)
                {
                    Native.POINT p = new Native.POINT();
                    p.X = info.rcCaret.Left;
                    p.Y = info.rcCaret.Bottom;
                    if (Native.ClientToScreen(info.hwndCaret, ref p)) return new Point(p.X, p.Y - 14);
                }
            }
            catch { }
            return Cursor.Position;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            using (SolidBrush bar = new SolidBrush(accent)) g.FillRectangle(bar, 0, 0, Px(6), Height);
            int left = Px(6) + Px(12), top = Px(8);
            TextFormatFlags flags = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g, title, titleFont, new Point(left, top), Color.White, flags);
            if (detail.Length > 0)
            {
                int titleHeight = TextRenderer.MeasureText(title, titleFont).Height;
                TextRenderer.DrawText(g, detail, detailFont, new Point(left, top + titleHeight + Px(1)), Color.FromArgb(170, 170, 178), flags);
            }
        }

        private static GraphicsPath Rounded(Rectangle r, int radius)
        {
            int d = radius * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                hide.Dispose();
                titleFont.Dispose();
                detailFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
