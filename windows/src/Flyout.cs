using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Windows.Forms;

namespace Qlip
{
    /// <summary>Everything the panel shows, captured at one moment.</summary>
    internal sealed class FlyoutState
    {
        public bool Enabled = true, Hold, CanUndo, StartWithWindows;
        public QueueMode Mode = QueueMode.LIFO;
        public List<ClipItem> Items = new List<ClipItem>();   // in paste order
        public Dictionary<string, string> Keys = new Dictionary<string, string>();   // hotkey name -> key combination
        public string Version = "";

        public string Key(string name)
        {
            string k;
            return Keys.TryGetValue(name, out k) ? k : "";
        }
    }

    /// <summary>
    /// The panel that opens above the tray when the icon is clicked. It is drawn by hand
    /// rather than built from standard controls: one pass both paints each element and
    /// records where it is, so the same code decides what is drawn and what is clickable.
    /// </summary>
    internal sealed class Flyout : Form
    {
        private const int W = 360, Pad = 16, RowH = 50, MaxRows = 5;
        private const int WS_EX_TOOLWINDOW = 0x80;

        private static readonly Color Back = Color.FromArgb(32, 32, 32);
        private static readonly Color Card = Color.FromArgb(44, 44, 44);
        private static readonly Color CardHot = Color.FromArgb(58, 58, 58);
        private static readonly Color Line = Color.FromArgb(56, 56, 56);
        private static readonly Color Ink = Color.FromArgb(245, 245, 245);
        private static readonly Color Ink2 = Color.FromArgb(172, 172, 172);
        private static readonly Color Ink3 = Color.FromArgb(112, 112, 112);
        private static readonly Color Amber = Color.FromArgb(217, 119, 6);

        private struct Hit
        {
            public Rectangle Rect;
            public string Id;
            public Action Click;
        }

        public Func<FlyoutState> GetState;
        public Action<string, ClipItem> Command;   // "toggle", "hold", "skip", "undo", "clear", "lifo", "fifo", "startup", "config", "exit", "front", "remove"

        private readonly List<Hit> hits = new List<Hit>();
        private readonly Timer tick = new Timer();
        private readonly Font title, body, small, tiny, strong, glyph, glyphBig;
        private readonly float scale;
        private FlyoutState state = new FlyoutState();
        private Graphics cur;        // null while only measuring
        private string hot = "";     // id of the element under the mouse
        private int scrollTop;
        private int listTop;         // pixel y of the first queue row, as of the last paint

        public Action<ClipItem, int> Reorder;   // drag and drop: put this item at this position in paste order
        private readonly Timer dragScroll = new Timer();
        private ClipItem dragItem;   // the row pressed on; a drag once the pointer has moved far enough
        private Point dragFrom;
        private int dragTarget;      // where it would land, as a position in paste order
        private bool dragging;
        private DateTime hiddenAt = DateTime.MinValue;

        public Flyout()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            TopMost = true;
            BackColor = Back;
            DoubleBuffered = true;
            KeyPreview = true;

            title = new Font("Segoe UI Semibold", 12f);
            strong = new Font("Segoe UI Semibold", 9f);
            body = new Font("Segoe UI", 10f);
            small = new Font("Segoe UI", 8.75f);
            tiny = new Font("Segoe UI", 7.75f);
            string icons = FontExists("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
            glyph = new Font(icons, 10.5f);
            glyphBig = new Font(icons, 13f);

            using (Graphics g = CreateGraphics()) scale = g.DpiX / 96f;

            // Windows 11 rounds the corners and adds the shadow itself; older versions get a clipped outline.
            int round = 2;
            if (Native.DwmSetWindowAttribute(Handle, 33, ref round, 4) != 0) clipCorners = true;

            dragScroll.Interval = 140;
            dragScroll.Tick += delegate { DragScroll(); };

            tick.Interval = 10000;   // keeps the "2 min ago" labels honest while the panel is open
            tick.Tick += delegate { if (Visible) Reload(); };
        }

        private readonly bool clipCorners;

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW;   // keep it out of Alt+Tab
                return cp;
            }
        }

        private static bool FontExists(string name)
        {
            try { using (FontFamily f = new FontFamily(name)) return true; }
            catch { return false; }
        }

        // ---- showing and hiding --------------------------------------------------

        /// <summary>Open above the tray, or close if already open. Called when the tray icon is clicked.</summary>
        public void Toggle()
        {
            if (Visible) { Hide(); return; }
            // Clicking the icon while the panel is open first deactivates (and so hides) it;
            // without this check that same click would immediately reopen it.
            if ((DateTime.UtcNow - hiddenAt).TotalMilliseconds < 300) return;
            scrollTop = 0;
            hot = "";
            Reload();
            Show();
            Native.SetForegroundWindow(Handle);
            Activate();
            tick.Start();
        }

        /// <summary>Re-read the state and repaint. The panel stays anchored to the bottom-right corner.</summary>
        public void Reload()
        {
            if (GetState != null) state = GetState();
            int max = Math.Max(0, state.Items.Count - MaxRows);
            if (scrollTop > max) scrollTop = max;

            cur = null;
            int height = Render();
            Rectangle area = ClearOfTaskbar(Visible ? Screen.FromControl(this) : Screen.FromPoint(Cursor.Position));
            Rectangle bounds = new Rectangle(area.Right - Px(W) - Px(12), area.Bottom - height - Px(12), Px(W), height);
            if (Bounds != bounds)
            {
                Bounds = bounds;
                if (clipCorners)
                    using (GraphicsPath p = Round(new Rectangle(0, 0, bounds.Width, bounds.Height), Px(9)))
                        Region = new Region(p);
            }
            Invalidate();
        }

        /// <summary>
        /// The part of a screen the taskbar never covers. With an auto-hiding taskbar Windows
        /// reports the whole screen as free, yet the taskbar is showing at the moment its tray
        /// icon is clicked. So the space the taskbar takes when shown is always set aside,
        /// whether or not it is on screen right now; that also keeps the panel from jumping
        /// when the taskbar slides away.
        /// </summary>
        private static Rectangle ClearOfTaskbar(Screen screen)
        {
            Rectangle area = screen.WorkingArea, full = screen.Bounds;
            foreach (string className in new string[] { "Shell_TrayWnd", "Shell_SecondaryTrayWnd" })
            {
                IntPtr bar = IntPtr.Zero;
                while ((bar = Native.FindWindowEx(IntPtr.Zero, bar, className, null)) != IntPtr.Zero)
                {
                    Native.RECT r;
                    if (!Native.IsWindowVisible(bar) || !Native.GetWindowRect(bar, out r)) continue;
                    if (Screen.FromHandle(bar).DeviceName != screen.DeviceName) continue;
                    Rectangle tb = Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom);

                    // Which edge it lives on comes from where its middle is; how much room it
                    // needs comes from its thickness (a hidden bar is parked just off that edge).
                    int left = area.Left, top = area.Top, right = area.Right, bottom = area.Bottom;
                    if (tb.Width >= tb.Height)
                    {
                        if (tb.Top + tb.Height / 2 > full.Top + full.Height / 2) bottom = Math.Min(bottom, full.Bottom - tb.Height);
                        else top = Math.Max(top, full.Top + tb.Height);
                    }
                    else
                    {
                        if (tb.Left + tb.Width / 2 > full.Left + full.Width / 2) right = Math.Min(right, full.Right - tb.Width);
                        else left = Math.Max(left, full.Left + tb.Width);
                    }
                    if (right - left > full.Width / 2 && bottom - top > full.Height / 2) area = Rectangle.FromLTRB(left, top, right, bottom);
                }
            }
            return area;
        }

        protected override void OnDeactivate(EventArgs e)
        {
            base.OnDeactivate(e);
            Close(false);
        }

        private void Close(bool byCommand)
        {
            if (!Visible) return;
            tick.Stop();
            if (!byCommand) hiddenAt = DateTime.UtcNow;
            Hide();
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) Close(true);
            base.OnKeyDown(e);
        }

        // ---- input ---------------------------------------------------------------

        private string HitAt(Point p, out Action click)
        {
            for (int i = hits.Count - 1; i >= 0; i--)   // later elements sit on top of earlier ones
            {
                if (!hits[i].Rect.Contains(p)) continue;
                click = hits[i].Click;
                return hits[i].Id;
            }
            click = null;
            return "";
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && state.Items.Count > 1)
            {
                // Pressing on a row (not on one of its buttons) may be the start of a drag.
                Action click;
                string id = HitAt(e.Location, out click);
                int index;
                if (id.StartsWith("row:") && int.TryParse(id.Substring(4), out index) && index < state.Items.Count)
                {
                    dragItem = state.Items[index];
                    dragFrom = e.Location;
                    dragTarget = index;
                }
            }
            base.OnMouseDown(e);
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            if (dragItem != null && !dragging && Math.Abs(e.Y - dragFrom.Y) > Px(5))
            {
                dragging = true;
                hot = "";
                Cursor = Cursors.SizeNS;
                dragScroll.Start();
            }
            if (dragging)
            {
                UpdateDragTarget(e.Y);
                base.OnMouseMove(e);
                return;
            }

            Action click;
            string id = HitAt(e.Location, out click);
            if (id != hot)
            {
                hot = id;
                Cursor = click != null || (id.StartsWith("row:") && state.Items.Count > 1) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            base.OnMouseMove(e);
        }

        /// <summary>The slot in the list that the pointer is over becomes where the dragged item would land.</summary>
        private void UpdateDragTarget(int mouseY)
        {
            int slot = scrollTop + (int)Math.Floor((mouseY - listTop) / (double)Px(RowH));
            slot = Math.Max(0, Math.Min(state.Items.Count - 1, slot));
            if (slot == dragTarget) return;
            dragTarget = slot;
            Invalidate();
        }

        /// <summary>While dragging, holding the pointer above or below the list scrolls a long queue.</summary>
        private void DragScroll()
        {
            if (!dragging) { dragScroll.Stop(); return; }
            int y = PointToClient(Cursor.Position).Y;
            int visible = Math.Min(state.Items.Count, MaxRows);
            int max = Math.Max(0, state.Items.Count - MaxRows);
            if (y < listTop + Px(8) && scrollTop > 0) scrollTop--;
            else if (y > listTop + visible * Px(RowH) - Px(8) && scrollTop < max) scrollTop++;
            else return;
            UpdateDragTarget(y);
            Invalidate();
        }

        private void EndDrag()
        {
            dragScroll.Stop();
            dragging = false;
            dragItem = null;
            Cursor = Cursors.Default;
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            if (hot.Length > 0) { hot = ""; Invalidate(); }
            base.OnMouseLeave(e);
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                if (dragging)
                {
                    ClipItem item = dragItem;
                    int target = dragTarget;
                    EndDrag();
                    if (Reorder != null && state.Items.IndexOf(item) != target) Reorder(item, target);
                    Reload();
                }
                else
                {
                    dragItem = null;
                    Action click;
                    HitAt(e.Location, out click);
                    if (click != null) click();
                }
            }
            base.OnMouseUp(e);
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            int max = Math.Max(0, state.Items.Count - MaxRows);
            int next = Math.Max(0, Math.Min(max, scrollTop - Math.Sign(e.Delta)));
            if (next != scrollTop) { scrollTop = next; hot = ""; Invalidate(); }
            base.OnMouseWheel(e);
        }

        private void Send(string command, ClipItem item)
        {
            if (command == "config" || command == "exit") Close(true);
            if (Command != null) Command(command, item);
            if (Visible) Reload();
        }

        // ---- drawing -------------------------------------------------------------

        protected override void OnPaint(PaintEventArgs e)
        {
            cur = e.Graphics;
            cur.SmoothingMode = SmoothingMode.AntiAlias;
            cur.Clear(Back);
            Render();
            cur = null;
        }

        /// <summary>Draw the panel for the developer preview (qlip.exe --render-flyout).</summary>
        public void RenderTo(string path, FlyoutState sample, string hover)
        {
            RenderTo(path, sample, hover, -1, -1);
        }

        /// <summary>As above, but frozen mid-drag: the row at dragIndex is being dragged to dropIndex.</summary>
        public void RenderTo(string path, FlyoutState sample, string hover, int dragIndex, int dropIndex)
        {
            state = sample;
            dragging = dragIndex >= 0;
            dragItem = dragging ? sample.Items[dragIndex] : null;
            dragTarget = dropIndex;
            hot = hover ?? "";
            cur = null;
            int height = Render();
            using (Bitmap bmp = new Bitmap(Px(W), height, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    cur = g;
                    g.SmoothingMode = SmoothingMode.AntiAlias;
                    g.Clear(Back);
                    Render();
                    cur = null;
                }
                bmp.Save(path, ImageFormat.Png);
            }
        }

        private Color Accent()
        {
            return !state.Enabled ? Color.FromArgb(120, 120, 120)
                : state.Hold ? Amber
                : state.Mode == QueueMode.LIFO ? Color.FromArgb(37, 99, 235) : Color.FromArgb(22, 128, 61);
        }

        /// <summary>Lays the panel out top to bottom. Paints when a Graphics is set; always returns the height in pixels.</summary>
        private int Render()
        {
            if (cur != null) hits.Clear();
            FlyoutState s = state;
            Color accent = Accent();
            int count = s.Items.Count;

            // Header: icon, name, one-line status, on/off switch.
            if (cur != null)
            {
                string label = !s.Enabled ? "–" : count > 99 ? "99" : count.ToString();
                using (Bitmap art = IconArt.Render(accent, label, s.Enabled ? count : 1, Px(34)))
                    cur.DrawImage(art, Px(Pad), Px(15));
            }
            Size name = Measure("qlip", title);
            Label("qlip", title, R(60, 11, 120, 24), Ink);
            Label(s.Version, tiny, new Rectangle(Px(60) + name.Width + Px(5), Px(19), Px(90), Px(14)), Ink3);
            string status = !s.Enabled ? "Off · plain clipboard"
                : s.Hold ? "Holding · pastes repeat the next item"
                : s.Mode == QueueMode.LIFO ? "Newest copy pastes first" : "Oldest copy pastes first";
            Label(status, small, R(60, 35, W - 60 - 70, 18), Ink2);
            Switch(R(W - Pad - 40, 22, 40, 20), s.Enabled, accent, "toggle");

            // Mode: a two-way segmented control.
            int y = 68;
            Fill(R(Pad, y, W - Pad * 2, 34), 8, Card);
            int half = (W - Pad * 2) / 2;
            Segment(R(Pad, y, half, 34), "LIFO", s.Mode == QueueMode.LIFO, accent, "lifo");
            Segment(R(Pad + half, y, half, 34), "FIFO", s.Mode == QueueMode.FIFO, accent, "fifo");
            y += 38;
            string modeKey = s.Key("switchMode");
            if (modeKey.Length > 0) Label(Short(modeKey) + " switches mode", tiny, R(Pad, y, W - Pad * 2, 15), Ink3, TextFormatFlags.HorizontalCenter);
            y += 22;

            // Queue.
            Label("Queue", strong, R(Pad, y, 120, 18), Ink2);
            string total = !s.Enabled ? "" : count == 0 ? "empty" : count == 1 ? "1 item" : count + " items · drag to reorder";
            Label(total, small, R(W - Pad - 200, y, 200, 18), Ink3, TextFormatFlags.Right);
            y += 24;

            if (count == 0)
            {
                Label(s.Enabled ? "Nothing queued" : "Queue is off", body, R(Pad, y + 28, W - Pad * 2, 22), Ink2, TextFormatFlags.HorizontalCenter);
                Label(s.Enabled ? "Copy something and it shows up here." : "Turn it on with the switch above.", small,
                    R(Pad, y + 52, W - Pad * 2, 18), Ink3, TextFormatFlags.HorizontalCenter);
                y += 104;
            }
            else
            {
                int visible = Math.Min(count, MaxRows);
                listTop = Px(y);

                // During a drag the list is drawn as it would be if the item were dropped now.
                List<ClipItem> shown = s.Items;
                if (dragging && shown.Contains(dragItem))
                {
                    shown = new List<ClipItem>(s.Items);
                    shown.Remove(dragItem);
                    shown.Insert(Math.Min(dragTarget, shown.Count), dragItem);
                }
                for (int i = 0; i < visible; i++)
                {
                    ClipItem item = shown[scrollTop + i];
                    Row(item, scrollTop + i, y + i * RowH, accent, dragging && ReferenceEquals(item, dragItem));
                }
                if (count > MaxRows)
                {
                    int track = visible * RowH - 8;
                    int thumb = Math.Max(24, track * visible / count);
                    int offset = (track - thumb) * scrollTop / (count - MaxRows);
                    Fill(R(W - 6, y + 4 + offset, 3, thumb), 2, Ink3);
                }
                y += visible * RowH;
            }
            y += 10;

            // Actions.
            int gap = 8, bw = (W - Pad * 2 - gap * 3) / 4;
            ActionButton(R(Pad, y, bw, 64), "", s.Hold ? "Holding" : "Hold", s.Key("hold"), s.Enabled, s.Hold, "hold");
            ActionButton(R(Pad + (bw + gap), y, bw, 64), "", "Skip", s.Key("skip"), s.Enabled && count > 0, false, "skip");
            ActionButton(R(Pad + (bw + gap) * 2, y, bw, 64), "", "Undo", s.Key("undo"), s.Enabled && s.CanUndo, false, "undo");
            ActionButton(R(Pad + (bw + gap) * 3, y, bw, 64), "", "Clear", s.Key("clear"), s.Enabled && count > 0, false, "clear");
            y += 64 + 12;

            // Reminders for the two actions that only make sense from the keyboard.
            y = KeyHint(y, "Paste every text item at once", s.Key("pasteAll"));
            y = KeyHint(y, "Pick an item at the mouse pointer", s.Key("showQueue"));
            y += 6;

            // Footer.
            if (cur != null) using (Pen pen = new Pen(Line)) cur.DrawLine(pen, 0, Px(y), Px(W), Px(y));
            int third = W / 3;
            FooterButton(R(0, y + 1, third, 62), "", "Config", "config");
            FooterButton(R(third, y + 1, third, 62), s.StartWithWindows ? "" : "", "Run at startup", "startup");
            FooterButton(R(third * 2, y + 1, W - third * 2, 62), "", "Exit", "exit");
            y += 63;

            return Px(y);
        }

        private void Row(ClipItem item, int index, int y, Color accent, bool lifted)
        {
            if (lifted)
            {
                // The row being dragged: raised, with an outline in the accent colour and a grip.
                Fill(R(8, y + 2, W - 16, RowH - 4), 8, accent);
                Fill(R(9, y + 3, W - 18, RowH - 6), 7, Card);
                Label("", glyph, R(W - Pad - 28, y + 11, 28, 28), Ink2, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            }
            string id = "row:" + index, removeId = "remove:" + index, frontId = "front:" + index;
            bool over = !dragging && (hot == id || hot == removeId || hot == frontId);
            bool first = index == 0;

            if (over) Fill(R(8, y + 2, W - 16, RowH - 4), 8, Card);
            if (first) AddHit(R(8, y + 2, W - 16, RowH - 4), id, null);
            else AddHit(R(8, y + 2, W - 16, RowH - 4), id, delegate { Send("front", item); });

            Fill(R(Pad, y + 11, 28, 28), 8, first ? accent : CardHot);
            string kind = item.Kind == ClipKind.Image ? "" : item.Kind == ClipKind.Files ? "" : item.Kind == ClipKind.Text ? "" : "";
            Label(kind, glyph, R(Pad, y + 11, 28, 28), first ? Color.White : Ink2, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);

            int buttons = lifted ? 34 : over ? (first ? 34 : 66) : 0;
            int textW = W - 54 - Pad - buttons;
            Label(item.Preview, body, R(54, y + 6, textW, 20), Ink, TextFormatFlags.EndEllipsis);
            string what = item.Kind == ClipKind.Image ? "Image" : item.Kind == ClipKind.Files ? "Files" : item.Kind == ClipKind.Text ? "Text" : "Data";
            string detail = (first ? "Next · " : (index + 1) + " · ") + what + " · " + Bytes(item.TotalBytes) + " · " + Age(item.QueuedAt);
            Label(detail, small, R(54, y + 27, textW, 17), first ? Ink2 : Ink3, TextFormatFlags.EndEllipsis);

            if (!over) return;
            if (!first) IconButton(R(W - Pad - 28 - 32, y + 11, 28, 28), "", frontId, delegate { Send("front", item); });
            IconButton(R(W - Pad - 28, y + 11, 28, 28), "", removeId, delegate { Send("remove", item); });
        }

        private void Switch(Rectangle r, bool on, Color accent, string id)
        {
            AddHit(Rectangle.Inflate(r, Px(6), Px(8)), id, delegate { Send(id, null); });
            int knob = r.Height - Px(8);
            if (on) Fill(r, r.Height / 2, hot == id ? ControlPaint.Light(accent, 0.25f) : accent);
            else
            {
                Fill(r, r.Height / 2, hot == id ? Ink2 : Ink3);
                Fill(Rectangle.Inflate(r, -Px(1), -Px(1)), r.Height / 2, Back);
            }
            int x = on ? r.Right - knob - Px(4) : r.Left + Px(4);
            Fill(new Rectangle(x, r.Top + Px(4), knob, knob), knob / 2, on ? Color.White : Ink2);
        }

        private void Segment(Rectangle r, string label, bool selected, Color accent, string id)
        {
            if (selected) Fill(Rectangle.Inflate(r, -Px(3), -Px(3)), 6, accent);
            else
            {
                if (hot == id) Fill(Rectangle.Inflate(r, -Px(3), -Px(3)), 6, CardHot);
                AddHit(r, id, delegate { Send(id, null); });
            }
            Label(label, strong, r, selected ? Color.White : Ink2, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        private void ActionButton(Rectangle r, string icon, string label, string keys, bool enabled, bool active, string id)
        {
            Color back = active ? (hot == id ? ControlPaint.Light(Amber, 0.25f) : Amber) : (enabled && hot == id ? CardHot : Card);
            Fill(r, 8, back);
            if (enabled) AddHit(r, id, delegate { Send(id, null); });
            Color ink = !enabled ? Ink3 : Ink;
            Color sub = active ? Color.FromArgb(255, 236, 205) : Ink3;
            Label(icon, glyphBig, new Rectangle(r.Left, r.Top + Px(8), r.Width, Px(20)), ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            Label(label, small, new Rectangle(r.Left, r.Top + Px(29), r.Width, Px(17)), ink, TextFormatFlags.HorizontalCenter);
            Label(Short(keys), tiny, new Rectangle(r.Left - Px(4), r.Top + Px(46), r.Width + Px(8), Px(14)), sub, TextFormatFlags.HorizontalCenter);
        }

        private void IconButton(Rectangle r, string icon, string id, Action click)
        {
            Fill(r, 6, hot == id ? Color.FromArgb(78, 78, 78) : CardHot);
            AddHit(r, id, click);
            Label(icon, glyph, r, hot == id ? Ink : Ink2, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        private void FooterButton(Rectangle r, string icon, string label, string id)
        {
            if (hot == id) Fill(Rectangle.Inflate(r, -Px(4), -Px(4)), 8, Card);
            AddHit(r, id, delegate { Send(id, null); });
            Label(icon, glyphBig, new Rectangle(r.Left, r.Top + Px(11), r.Width, Px(22)), Ink, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            Label(label, small, new Rectangle(r.Left, r.Top + Px(36), r.Width, Px(17)), Ink2, TextFormatFlags.HorizontalCenter);
        }

        /// <summary>A line of the form "what it does ........ [keys]". Returns the y below it; draws nothing if unassigned.</summary>
        private int KeyHint(int y, string label, string keys)
        {
            if (keys.Length == 0) return y;
            Label(label, small, R(Pad, y, W - Pad * 2 - 110, 20), Ink2, TextFormatFlags.VerticalCenter);
            string k = Short(keys);
            int w = Measure(k, tiny).Width + Px(14);
            Rectangle cap = new Rectangle(Px(W - Pad) - w, Px(y + 1), w, Px(18));
            Fill(cap, 4, Card);
            Label(k, tiny, cap, Ink2, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
            return y + 23;
        }

        // ---- primitives ----------------------------------------------------------

        private int Px(int v) { return (int)Math.Round(v * scale); }

        private Rectangle R(int x, int y, int w, int h) { return new Rectangle(Px(x), Px(y), Px(w), Px(h)); }

        private void AddHit(Rectangle r, string id, Action click)
        {
            if (cur == null) return;
            Hit h = new Hit();
            h.Rect = r;
            h.Id = id;
            h.Click = click;
            hits.Add(h);
        }

        private void Fill(Rectangle r, int radius, Color color)
        {
            if (cur == null || r.Width <= 0 || r.Height <= 0) return;
            using (GraphicsPath p = Round(r, Math.Min(Px(radius), Math.Min(r.Width, r.Height) / 2)))
            using (SolidBrush b = new SolidBrush(color))
                cur.FillPath(b, p);
        }

        private void Label(string s, Font font, Rectangle r, Color color)
        {
            Label(s, font, r, color, TextFormatFlags.Default);
        }

        private void Label(string s, Font font, Rectangle r, Color color, TextFormatFlags flags)
        {
            if (cur == null || string.IsNullOrEmpty(s)) return;
            TextRenderer.DrawText(cur, s, font, r, color, flags | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        private static Size Measure(string s, Font font)
        {
            return TextRenderer.MeasureText(s, font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        private static GraphicsPath Round(Rectangle r, int radius)
        {
            GraphicsPath p = new GraphicsPath();
            int d = Math.Max(1, radius * 2);
            p.AddArc(r.Left, r.Top, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }

        /// <summary>Compact form of a key combination so it fits under a button.</summary>
        private static string Short(string keys)
        {
            return (keys ?? "").Replace("Backspace", "Bksp").Replace("Control", "Ctrl").Replace(" ", "");
        }

        private static string Bytes(long n)
        {
            if (n < 1024) return n + " B";
            if (n < 1024 * 1024) return (n / 1024.0).ToString("0.#") + " KB";
            return (n / (1024.0 * 1024.0)).ToString("0.#") + " MB";
        }

        private static string Age(DateTime utc)
        {
            double seconds = (DateTime.UtcNow - utc).TotalSeconds;
            if (seconds < 60) return "just now";
            if (seconds < 3600) return (int)(seconds / 60) + " min ago";
            return (int)(seconds / 3600) + " h ago";
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                tick.Dispose();
                title.Dispose(); strong.Dispose(); body.Dispose(); small.Dispose(); tiny.Dispose(); glyph.Dispose(); glyphBig.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
