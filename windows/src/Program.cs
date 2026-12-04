using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace Qlip
{
    internal static class Program
    {
        /// <summary>
        /// Developer aid: draw the tray panel in a few made-up states and save each as a PNG,
        /// so its look can be checked without clicking through the real thing.
        /// </summary>
        private static void RenderFlyoutSamples(string folder)
        {
            Native.SetProcessDPIAware();
            Directory.CreateDirectory(folder);

            FlyoutState full = new FlyoutState();
            full.Version = "1.0.0";
            full.CanUndo = true;
            full.StartWithWindows = true;
            for (int i = 0; i < Config.HotkeyDefaults.GetLength(0); i++) full.Keys[Config.HotkeyDefaults[i, 0]] = Config.HotkeyDefaults[i, 1];
            string[] previews = { "SELECT id, name FROM customers WHERE region = 'EMEA' ORDER BY name", "[image 1280x720]", "[3 files] report-q4.xlsx, ...", "dominick@example.com", "https://example.com/docs/getting-started", "Meeting moved to 3pm", "42" };
            ClipKind[] kinds = { ClipKind.Text, ClipKind.Image, ClipKind.Files, ClipKind.Text, ClipKind.Text, ClipKind.Text, ClipKind.Text };
            long[] sizes = { 1480, 2764800, 612, 92, 310, 44, 6 };
            for (int i = 0; i < previews.Length; i++)
            {
                ClipItem item = new ClipItem();
                item.Preview = previews[i];
                item.Kind = kinds[i];
                item.TotalBytes = sizes[i];
                item.QueuedAt = DateTime.UtcNow.AddSeconds(-45 * i * i);
                full.Items.Add(item);
            }

            FlyoutState few = new FlyoutState();
            few.Version = "dev";
            few.Mode = QueueMode.FIFO;
            few.Hold = true;
            few.Keys = full.Keys;
            few.Items = full.Items.GetRange(0, 3);

            FlyoutState empty = new FlyoutState();
            empty.Version = "dev";
            empty.Keys = full.Keys;

            FlyoutState off = new FlyoutState();
            off.Version = "dev";
            off.Enabled = false;
            off.Keys = full.Keys;

            using (Flyout flyout = new Flyout())
            {
                flyout.RenderTo(Path.Combine(folder, "flyout-full.png"), full, "row:1");
                flyout.RenderTo(Path.Combine(folder, "flyout-drag.png"), full, "", 3, 1);
                flyout.RenderTo(Path.Combine(folder, "flyout-hold.png"), few, "skip");
                flyout.RenderTo(Path.Combine(folder, "flyout-empty.png"), empty, "");
                flyout.RenderTo(Path.Combine(folder, "flyout-off.png"), off, "");
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            string configPath = Config.DefaultPath;
            bool verbose = false;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--config" && i + 1 < args.Length) configPath = Path.GetFullPath(args[++i]);
                else if (args[i] == "--debug") verbose = true;
                else if (args[i] == "--render-flyout" && i + 1 < args.Length)
                {
                    RenderFlyoutSamples(Path.GetFullPath(args[i + 1]));
                    return 0;
                }
            }

            bool createdNew;
            using (Mutex single = new Mutex(true, "Local\\qlip-single-instance", out createdNew))
            {
                if (!createdNew)
                {
                    MessageBox.Show("qlip is already running (look for its icon in the system tray).", "qlip");
                    return 1;
                }
                Log.Init(Path.Combine(Path.GetDirectoryName(configPath), "qlip.log"), verbose);
                Native.SetProcessDPIAware();   // crisp menus and label on scaled displays
                Application.EnableVisualStyles();
                Application.ThreadException += delegate(object s, ThreadExceptionEventArgs e) { Log.Error("unhandled", e.Exception); };
                using (App app = new App(configPath))
                {
                    Application.Run();
                }
                GC.KeepAlive(single);
            }
            return 0;
        }
    }

    /// <summary>Hidden window that receives clipboard, hotkey and paste notifications.</summary>
    internal sealed class HostForm : Form
    {
        public Action<Message> OnMessage;

        protected override void SetVisibleCore(bool value)
        {
            base.SetVisibleCore(false);
        }

        protected override void WndProc(ref Message m)
        {
            if (OnMessage != null && (m.Msg == Native.WM_CLIPBOARDUPDATE || m.Msg == Native.WM_HOTKEY || m.Msg == Engine.MsgPaste))
                OnMessage(m);
            base.WndProc(ref m);
        }
    }

    internal sealed class App : IDisposable
    {
        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string Dot = "  ·  ";

        private readonly string configPath;
        private readonly HostForm host = new HostForm();
        private readonly Overlay overlay = new Overlay();
        private readonly Engine engine;
        private readonly Tray tray;
        private readonly PasteHook hook;
        private readonly FileSystemWatcher watcher;
        private readonly System.Windows.Forms.Timer reloadTimer = new System.Windows.Forms.Timer();
        private readonly System.Windows.Forms.Timer pickTimer = new System.Windows.Forms.Timer();
        private Config cfg;
        private string registeredHotkeys = "";
        private IntPtr pickerReturnTo;   // the window that had focus when the picker opened
        private Action pickerAction;     // what the user chose in the picker, run once focus is back there

        public App(string configPath)
        {
            this.configPath = configPath;
            IntPtr hwnd = host.Handle;   // forces creation of the hidden window

            cfg = Config.Load(configPath) ?? new Config();
            if (cfg.Incomplete) cfg.Save(configPath);   // written by an older version: add the new settings
            engine = new Engine(hwnd);
            tray = new Tray(engine, this);
            engine.Flash += delegate { ShowNext(); };
            host.OnMessage = HandleMessage;

            if (!Native.AddClipboardFormatListener(hwnd)) Log.Error("AddClipboardFormatListener failed", null);
            hook = new PasteHook(engine.OnPasteChord);
            hook.Start();
            if (!hook.Installed) tray.Balloon("Could not install the keyboard hook, so pastes will not advance the queue. See qlip.log.");

            Apply();

            pickTimer.Interval = 150;
            pickTimer.Tick += delegate
            {
                pickTimer.Stop();
                Action action = pickerAction;
                pickerAction = null;
                if (action != null) action();
            };

            reloadTimer.Interval = 250;
            reloadTimer.Tick += delegate { reloadTimer.Stop(); Reload(); };
            watcher = new FileSystemWatcher(Path.GetDirectoryName(configPath), Path.GetFileName(configPath));
            watcher.SynchronizingObject = host;
            watcher.NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size;
            FileSystemEventHandler changed = delegate { reloadTimer.Stop(); reloadTimer.Start(); };
            watcher.Changed += changed;
            watcher.Created += changed;
            watcher.Renamed += delegate { reloadTimer.Stop(); reloadTimer.Start(); };
            watcher.EnableRaisingEvents = true;

            Log.Debug("started, mode " + cfg.Mode + ", hook " + hook.Installed);
        }

        public bool StartWithWindows { get { return cfg.StartWithWindows; } }

        /// <summary>The key combination currently assigned to a hotkey, for display in menus. Empty if unassigned.</summary>
        public string HotkeyText(string name)
        {
            string text;
            return cfg.Hotkeys.TryGetValue(name, out text) && !string.IsNullOrWhiteSpace(text) ? text.Trim() : "";
        }

        private void HandleMessage(Message m)
        {
            try
            {
                if (m.Msg == Native.WM_CLIPBOARDUPDATE) engine.OnClipboardUpdate();
                else if (m.Msg == Engine.MsgPaste) engine.OnPasteMessage();
                else if (m.Msg == Native.WM_HOTKEY)
                {
                    int index = m.WParam.ToInt32() - 1;
                    if (index >= 0 && index < Config.HotkeyDefaults.GetLength(0)) RunHotkey(Config.HotkeyDefaults[index, 0]);
                }
            }
            catch (Exception ex)
            {
                Log.Error("message " + m.Msg, ex);
            }
        }

        private void RunHotkey(string name)
        {
            switch (name)
            {
                case "toggle": ToggleEnabled(); break;
                case "switchMode": SetMode(cfg.Mode == QueueMode.LIFO ? QueueMode.FIFO : QueueMode.LIFO); break;
                case "hold": ToggleHold(); break;
                case "skip": Skip(); break;
                case "undo": Undo(); break;
                case "pasteAll": PasteAll(); break;
                case "showQueue": ShowQueue(); break;
                case "clear": ClearQueue(); break;
            }
        }

        // ---- actions (tray menu, picker and hotkeys) ---------------------------

        public void SetMode(QueueMode mode)
        {
            if (cfg.Mode == mode) return;
            cfg.Mode = mode;
            SaveAndApply();
            Notify(mode == QueueMode.LIFO ? "LIFO: newest copy pastes first" : "FIFO: oldest copy pastes first", Status());
        }

        public void ToggleEnabled()
        {
            cfg.Enabled = !cfg.Enabled;
            SaveAndApply();
            Notify(cfg.Enabled ? "Queue on" : "Queue off", cfg.Enabled ? Status() : "Plain clipboard");
        }

        public void ToggleHold()
        {
            if (!RequireEnabled()) return;
            engine.SetHold(!engine.Hold);
            Notify(engine.Hold ? "Hold on" : "Hold off", engine.Hold ? "Pastes repeat the current item" : "Pastes advance the queue");
        }

        public void Skip()
        {
            if (!RequireEnabled()) return;
            if (engine.Count == 0) Notify("Nothing to skip", null);
            else engine.Skip();   // the engine shows what is next
        }

        public void Undo()
        {
            if (!RequireEnabled()) return;
            if (!engine.Undo()) Notify("Nothing to undo", null);
        }

        public void PasteAll()
        {
            if (!RequireEnabled()) return;
            int count = engine.Count;
            int left = engine.PasteAll();
            if (left < 0) Notify(count == 0 ? "Nothing to paste" : "Nothing pasted", count == 0 ? null : "No text items in the queue");
            else Notify("Pasted all text", left == 0 ? "Queue empty" : left + (left == 1 ? " non-text item" : " non-text items") + " left in the queue");
        }

        public void ClearQueue()
        {
            engine.Clear();
            Notify("Queue cleared", null);
        }

        public void ToggleStartWithWindows()
        {
            cfg.StartWithWindows = !cfg.StartWithWindows;
            SaveAndApply();
        }

        public void OpenConfig()
        {
            try { Process.Start("notepad.exe", "\"" + configPath + "\""); }
            catch (Exception ex) { Log.Error("open config", ex); }
        }

        public void Exit()
        {
            Application.Exit();
        }

        private bool RequireEnabled()
        {
            if (cfg.Enabled) return true;
            Notify("Queue is off", "Turn it on first");
            return false;
        }

        // ---- pop-up picker -----------------------------------------------------

        public void ShowQueue()
        {
            if (!RequireEnabled()) return;
            pickerReturnTo = Native.GetForegroundWindow();
            pickerAction = null;
            // A menu only tracks the keyboard and closes on an outside click if its owner is the foreground window.
            Native.SetForegroundWindow(host.Handle);
            tray.ShowPicker();
        }

        public void PickerChose(ClipItem item)
        {
            pickerAction = delegate { engine.PasteNow(item); };
        }

        public void PickerChoseAll()
        {
            pickerAction = delegate { PasteAll(); };
        }

        public void PickerClosed()
        {
            // Deferred so that the click handler of the chosen item has run, whichever order the events arrive in.
            host.BeginInvoke(new Action(delegate
            {
                if (pickerReturnTo != IntPtr.Zero) Native.SetForegroundWindow(pickerReturnTo);
                pickerReturnTo = IntPtr.Zero;
                if (pickerAction != null) pickTimer.Start();   // give the app a moment to take focus back before pasting
            }));
        }

        // ---- on-screen label ---------------------------------------------------

        private string Status()
        {
            return cfg.Mode + Dot + engine.Count + " queued" + (engine.Hold ? Dot + "holding" : "");
        }

        private void ShowNext()
        {
            string next = engine.NextPreview;
            Notify(next == null ? "Queue empty" : "Next: " + next, next == null ? cfg.Mode.ToString() : Status());
        }

        private void Notify(string title, string detail)
        {
            if (!cfg.ShowOverlay || (tray != null && tray.FlyoutVisible)) return;
            try { overlay.Flash(title, detail, Tray.StateColor(engine)); }
            catch (Exception ex) { Log.Error("overlay", ex); }
        }

        // ---- config ------------------------------------------------------------

        private void SaveAndApply()
        {
            cfg.Save(configPath);
            Apply();
        }

        private void Reload()
        {
            Config loaded = Config.Load(configPath);
            if (loaded == null)
            {
                tray.Balloon("config.json could not be read; keeping the current settings.");
                return;
            }
            cfg = loaded;
            Apply();
        }

        private void Apply()
        {
            engine.ApplyConfig(cfg);
            RegisterHotkeys();
            ApplyStartup();
        }

        private void RegisterHotkeys()
        {
            int n = Config.HotkeyDefaults.GetLength(0);
            string wanted = "";
            for (int i = 0; i < n; i++) wanted += cfg.Hotkeys[Config.HotkeyDefaults[i, 0]] + "|";
            if (wanted == registeredHotkeys) return;
            registeredHotkeys = wanted;

            string failed = "";
            for (int i = 0; i < n; i++) failed += Register(i + 1, cfg.Hotkeys[Config.HotkeyDefaults[i, 0]]);
            if (failed.Length > 0) tray.Balloon("Hotkey unavailable (in use or invalid):" + failed);
        }

        private string Register(int id, string text)
        {
            Native.UnregisterHotKey(host.Handle, id);
            if (string.IsNullOrWhiteSpace(text)) return "";
            uint mods = Native.MOD_NOREPEAT, vk = 0;
            foreach (string raw in text.Split('+'))
            {
                string part = raw.Trim();
                string lower = part.ToLowerInvariant();
                if (lower == "ctrl" || lower == "control") mods |= Native.MOD_CONTROL;
                else if (lower == "alt") mods |= Native.MOD_ALT;
                else if (lower == "shift") mods |= Native.MOD_SHIFT;
                else if (lower == "win") mods |= Native.MOD_WIN;
                else
                {
                    if (lower == "backspace") part = "Back";
                    else if (part.Length == 1 && char.IsDigit(part[0])) part = "D" + part;
                    Keys key;
                    if (Enum.TryParse<Keys>(part, true, out key)) vk = (uint)key;
                }
            }
            if (vk != 0 && Native.RegisterHotKey(host.Handle, id, mods, vk)) return "";
            Log.Error("hotkey not registered: " + text, null);
            return " " + text;
        }

        private void ApplyStartup()
        {
            // An instance pointed at some other config (the tests do this) must not touch the real startup entry.
            if (!string.Equals(configPath, Config.DefaultPath, StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey, true))
                {
                    if (key == null) return;
                    string command = "\"" + Application.ExecutablePath + "\"";
                    object current = key.GetValue("qlip");
                    if (cfg.StartWithWindows)
                    {
                        if (!command.Equals(current)) key.SetValue("qlip", command);
                    }
                    else if (current != null) key.DeleteValue("qlip", false);
                }
            }
            catch (Exception ex)
            {
                Log.Error("startup entry", ex);
            }
        }

        public void Dispose()
        {
            watcher.Dispose();
            hook.Dispose();
            Native.RemoveClipboardFormatListener(host.Handle);
            for (int id = 1; id <= Config.HotkeyDefaults.GetLength(0); id++) Native.UnregisterHotKey(host.Handle, id);
            tray.Dispose();
            overlay.Dispose();
            host.Dispose();
        }
    }
}
