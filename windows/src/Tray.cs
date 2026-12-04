using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace Qlip
{
    internal sealed class Tray : IDisposable
    {
        private const int MaxRows = 15;

        private readonly NotifyIcon icon = new NotifyIcon();
        private readonly ContextMenuStrip menu = new ContextMenuStrip();     // tray menu
        private readonly ContextMenuStrip picker = new ContextMenuStrip();   // pop-up at the mouse pointer
        private readonly Flyout flyout = new Flyout();                       // panel shown on a left click
        private readonly Engine engine;
        private readonly App app;
        private string iconKey = "";

        public Tray(Engine engine, App app)
        {
            this.engine = engine;
            this.app = app;
            menu.Opening += delegate { BuildMenu(); };
            menu.Items.Add("qlip");   // an empty menu refuses to open
            icon.ContextMenuStrip = menu;   // right click: the compact menu
            icon.MouseUp += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) flyout.Toggle();   // left click: the panel
            };
            flyout.GetState = BuildState;
            flyout.Command = RunCommand;
            flyout.Reorder = delegate(ClipItem item, int position) { engine.MoveItem(item, position); };
            picker.Closed += delegate { app.PickerClosed(); };
            engine.Changed += delegate
            {
                Refresh();
                if (flyout.Visible) flyout.Reload();
            };
            Refresh();
            icon.Visible = true;
        }

        public void Balloon(string text)
        {
            icon.ShowBalloonTip(1500, "qlip", text, ToolTipIcon.None);
        }

        public static Color StateColor(Engine engine)
        {
            return !engine.Enabled ? Color.FromArgb(120, 120, 120)
                : engine.Hold ? Color.FromArgb(217, 119, 6)
                : engine.Mode == QueueMode.LIFO ? Color.FromArgb(37, 99, 235) : Color.FromArgb(22, 128, 61);
        }

        private void Refresh()
        {
            string state = engine.Enabled ? engine.Mode + ", " + engine.Count + " queued" + (engine.Hold ? ", holding" : "") : "off";
            icon.Text = "qlip: " + state;

            string key = engine.Enabled + "|" + engine.Mode + "|" + engine.Count + "|" + engine.Hold;
            if (key == iconKey) return;
            iconKey = key;
            Icon old = icon.Icon;
            icon.Icon = Draw();
            if (old != null) old.Dispose();
        }

        private Icon Draw()
        {
            string label = !engine.Enabled ? "–" : engine.Count > 99 ? "99" : engine.Count.ToString();

            // One card per queued item, up to three, so the stack itself shows how full the queue is.
            using (Bitmap bmp = IconArt.Render(StateColor(engine), label, engine.Enabled ? engine.Count : 1, 32))
            {
                IntPtr h = bmp.GetHicon();
                try { return (Icon)Icon.FromHandle(h).Clone(); }
                finally { Native.DestroyIcon(h); }
            }
        }

        private static ToolStripMenuItem Disabled(string text)
        {
            ToolStripMenuItem item = new ToolStripMenuItem(text);
            item.Enabled = false;
            return item;
        }

        /// <summary>Show the hotkey assigned to this action at the right-hand edge of the menu row.</summary>
        private ToolStripMenuItem WithKeys(ToolStripMenuItem item, string hotkeyName)
        {
            string keys = app.HotkeyText(hotkeyName);
            if (keys.Length > 0) item.ShortcutKeyDisplayString = keys;
            return item;
        }

        private string Header()
        {
            if (!engine.Enabled) return "Queue is off (plain clipboard)";
            return engine.Mode + " queue, " + engine.Count + (engine.Count == 1 ? " item" : " items") + (engine.Hold ? ", holding" : "");
        }

        // ---- panel ---------------------------------------------------------------

        /// <summary>True while the panel is open. It shows the state itself, so on-screen labels are redundant then.</summary>
        public bool FlyoutVisible { get { return flyout.Visible; } }

        private FlyoutState BuildState()
        {
            FlyoutState s = new FlyoutState();
            s.Enabled = engine.Enabled;
            s.Hold = engine.Hold;
            s.CanUndo = engine.CanUndo;
            s.Mode = engine.Mode;
            s.StartWithWindows = app.StartWithWindows;
            s.Items = engine.ItemsInPasteOrder();
            s.Version = Application.ProductVersion;
            for (int i = 0; i < Config.HotkeyDefaults.GetLength(0); i++)
            {
                string name = Config.HotkeyDefaults[i, 0];
                s.Keys[name] = app.HotkeyText(name);
            }
            return s;
        }

        private void RunCommand(string command, ClipItem item)
        {
            switch (command)
            {
                case "toggle": app.ToggleEnabled(); break;
                case "lifo": app.SetMode(QueueMode.LIFO); break;
                case "fifo": app.SetMode(QueueMode.FIFO); break;
                case "hold": app.ToggleHold(); break;
                case "skip": app.Skip(); break;
                case "undo": app.Undo(); break;
                case "clear": app.ClearQueue(); break;
                case "front": engine.MoveToFront(item); break;
                case "remove": engine.RemoveItem(item); break;
                case "startup": app.ToggleStartWithWindows(); break;
                case "config": app.OpenConfig(); break;
                case "exit": app.Exit(); break;
            }
        }

        // ---- tray menu -----------------------------------------------------------

        private void BuildMenu()
        {
            menu.Items.Clear();
            menu.Items.Add(Disabled(Header()));

            List<ClipItem> items = engine.ItemsInPasteOrder();
            for (int i = 0; i < items.Count && i < MaxRows; i++)
            {
                ClipItem item = items[i];
                ToolStripMenuItem row = new ToolStripMenuItem((i == 0 ? "next:  " : (i + 1) + ".  ") + item.Preview.Replace("&", "&&"));
                if (i > 0) row.DropDownItems.Add(new ToolStripMenuItem("Move to front", null, delegate { engine.MoveToFront(item); }));
                row.DropDownItems.Add(new ToolStripMenuItem("Remove", null, delegate { engine.RemoveItem(item); }));
                menu.Items.Add(row);
            }
            if (items.Count > MaxRows) menu.Items.Add(Disabled("... and " + (items.Count - MaxRows) + " more"));

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem lifo = new ToolStripMenuItem("LIFO: newest copy pastes first", null, delegate { app.SetMode(QueueMode.LIFO); });
            lifo.Checked = engine.Mode == QueueMode.LIFO;
            menu.Items.Add(lifo);
            ToolStripMenuItem fifo = new ToolStripMenuItem("FIFO: oldest copy pastes first", null, delegate { app.SetMode(QueueMode.FIFO); });
            fifo.Checked = engine.Mode == QueueMode.FIFO;
            menu.Items.Add(fifo);
            // One hotkey flips between the two, so show it on the mode it would switch to.
            WithKeys(engine.Mode == QueueMode.LIFO ? fifo : lifo, "switchMode");

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem on = new ToolStripMenuItem("Queue enabled", null, delegate { app.ToggleEnabled(); });
            on.Checked = engine.Enabled;
            menu.Items.Add(WithKeys(on, "toggle"));
            ToolStripMenuItem holdItem = new ToolStripMenuItem("Hold: pastes repeat the current item", null, delegate { app.ToggleHold(); });
            holdItem.Checked = engine.Hold;
            holdItem.Enabled = engine.Enabled;
            menu.Items.Add(WithKeys(holdItem, "hold"));
            ToolStripMenuItem skip = new ToolStripMenuItem("Skip next item", null, delegate { app.Skip(); });
            skip.Enabled = engine.Count > 0;
            menu.Items.Add(WithKeys(skip, "skip"));
            ToolStripMenuItem undo = new ToolStripMenuItem("Undo: put last item back", null, delegate { app.Undo(); });
            undo.Enabled = engine.CanUndo;
            menu.Items.Add(WithKeys(undo, "undo"));
            ToolStripMenuItem clear = new ToolStripMenuItem("Clear queue", null, delegate { app.ClearQueue(); });
            clear.Enabled = engine.Count > 0;
            menu.Items.Add(WithKeys(clear, "clear"));

            // These two only make sense from the keyboard (they act on the app you are typing in),
            // so they are listed here purely as a reminder of their keys.
            if (app.HotkeyText("pasteAll").Length > 0 || app.HotkeyText("showQueue").Length > 0)
            {
                menu.Items.Add(new ToolStripSeparator());
                if (app.HotkeyText("pasteAll").Length > 0) menu.Items.Add(WithKeys(Disabled("Paste all text"), "pasteAll"));
                if (app.HotkeyText("showQueue").Length > 0) menu.Items.Add(WithKeys(Disabled("Show queue at pointer"), "showQueue"));
            }

            menu.Items.Add(new ToolStripSeparator());

            ToolStripMenuItem startup = new ToolStripMenuItem("Start with Windows", null, delegate { app.ToggleStartWithWindows(); });
            startup.Checked = app.StartWithWindows;
            menu.Items.Add(startup);
            menu.Items.Add(new ToolStripMenuItem("Open config file", null, delegate { app.OpenConfig(); }));
            menu.Items.Add(new ToolStripMenuItem("Exit", null, delegate { app.Exit(); }));
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(Disabled("qlip " + Application.ProductVersion));   // stamped in by build.ps1 -Version
        }

        // ---- pop-up picker ---------------------------------------------------------

        /// <summary>Show the queue at the mouse pointer. Choosing an item pastes it into the app that had focus.</summary>
        public void ShowPicker()
        {
            picker.Items.Clear();
            picker.Items.Add(Disabled(Header()));

            List<ClipItem> items = engine.ItemsInPasteOrder();
            if (items.Count == 0) picker.Items.Add(Disabled("Nothing queued"));
            for (int i = 0; i < items.Count && i < MaxRows; i++)
            {
                ClipItem item = items[i];
                // The digit is a keyboard shortcut for the first nine rows.
                string prefix = i < 9 ? "&" + (i + 1) + "   " : "     ";
                picker.Items.Add(new ToolStripMenuItem(prefix + item.Preview.Replace("&", "&&"), null, delegate { app.PickerChose(item); }));
            }
            if (items.Count > MaxRows) picker.Items.Add(Disabled("... and " + (items.Count - MaxRows) + " more"));

            if (items.Count > 0)
            {
                picker.Items.Add(new ToolStripSeparator());
                picker.Items.Add(WithKeys(new ToolStripMenuItem("Paste &all", null, delegate { app.PickerChoseAll(); }), "pasteAll"));
                picker.Items.Add(WithKeys(new ToolStripMenuItem("&Clear queue", null, delegate { app.ClearQueue(); }), "clear"));
            }
            picker.Show(Cursor.Position);
        }

        public void Dispose()
        {
            icon.Visible = false;
            icon.Dispose();
            menu.Dispose();
            picker.Dispose();
            flyout.Dispose();
        }
    }
}
