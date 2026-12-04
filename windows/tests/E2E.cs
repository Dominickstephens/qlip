using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

// End-to-end test: starts qlip against a throwaway config, performs real copies,
// sends real Ctrl+V keystrokes into its own text box and checks what arrives.
// It takes the keyboard focus and overwrites the clipboard while it runs.
internal static class E2E
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion U; }

    [DllImport("user32.dll")] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    private static Form form;
    private static TextBox box;
    private static string configPath;
    private static int failures;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length < 1 || !File.Exists(args[0])) { Console.WriteLine("usage: e2e.exe <path to qlip.exe>"); return 2; }

        Mutex existing;
        if (Mutex.TryOpenExisting("Local\\qlip-single-instance", out existing))
        {
            existing.Dispose();
            Console.WriteLine("qlip is already running. Exit it before running the end-to-end test.");
            return 2;
        }

        string dir = Path.Combine(Path.GetTempPath(), "qlip-e2e-" + Process.GetCurrentProcess().Id);
        Directory.CreateDirectory(dir);
        configPath = Path.Combine(dir, "config.json");
        WriteConfig("LIFO", true);

        Process qlip = Process.Start(args[0], "--config \"" + configPath + "\" --debug");
        try
        {
            Pump(1500);
            if (qlip.HasExited) { Console.WriteLine("FAIL  qlip exited on startup"); return 1; }

            form = new Form();
            form.Text = "qlip end-to-end test (takes focus for a moment)";
            form.TopMost = true;
            form.Width = 560;
            form.Height = 180;
            form.StartPosition = FormStartPosition.CenterScreen;
            box = new TextBox();
            box.Multiline = true;
            box.Dock = DockStyle.Fill;
            form.Controls.Add(box);
            form.Show();
            if (!TakeFocus()) { Console.WriteLine("FAIL  could not take keyboard focus, nothing was tested"); return 1; }

            Run("LIFO order", LifoOrder);
            Run("LIFO rapid pastes", LifoRapid);
            Run("mode switch mid-queue", SwitchMidQueue);
            Run("FIFO order", FifoOrder);
            Run("FIFO rapid pastes", FifoRapid);
            Run("mixed formats", MixedFormats);
            Run("FIFO keeps rich formats", FifoRichFormats);
            Run("hold toggle", HoldToggle);
            Run("skip and undo", SkipAndUndo);
            Run("paste all", PasteAll);
            Run("pop-up picker", Picker);
            Run("expiry", Expiry);
            Run("queue off", QueueOff);

            string log = Path.Combine(dir, "qlip.log");
            if (File.Exists(log) && File.ReadAllText(log).Contains("ERROR"))
            {
                failures++;
                Console.WriteLine("FAIL  qlip logged errors:");
                foreach (string line in File.ReadAllLines(log)) if (line.Contains("ERROR")) Console.WriteLine("      " + line);
            }
        }
        finally
        {
            try { if (!qlip.HasExited) qlip.Kill(); } catch { }
            if (form != null) form.Close();
            if (failures > 0) Console.WriteLine("log kept at " + dir);
            else try { qlip.WaitForExit(2000); Directory.Delete(dir, true); } catch { }
        }

        Console.WriteLine(failures == 0 ? "end-to-end tests: all passed" : "end-to-end tests: " + failures + " FAILED");
        return failures == 0 ? 0 : 1;
    }

    // ---- tests -------------------------------------------------------------

    private static void LifoOrder()
    {
        SetMode("LIFO");
        CopyText("A"); CopyText("B"); CopyText("C");
        Paste(450); Paste(450); Paste(450);
        Check("copy A,B,C then paste x3", "CBA", box.Text);
        Paste(450);
        Check("fourth paste repeats the last item", "CBAA", box.Text);
    }

    private static void LifoRapid()
    {
        CopyText("1"); CopyText("2"); CopyText("3"); CopyText("4");
        for (int i = 0; i < 4; i++) Paste(15);
        Pump(1800);
        Check("four pastes 15 ms apart", "4321", box.Text);
    }

    private static void SwitchMidQueue()
    {
        CopyText("A"); CopyText("B"); CopyText("C");
        Paste(450);
        SetMode("FIFO");
        Paste(450); Paste(450);
        Check("LIFO paste, switch to FIFO, paste x2", "CAB", box.Text);
    }

    private static void FifoOrder()
    {
        SetMode("FIFO");
        CopyText("A"); CopyText("B"); CopyText("C");
        Paste(450); Paste(450); Paste(450);
        Check("copy A,B,C then paste x3", "ABC", box.Text);
        Paste(450);
        Check("fourth paste repeats the last item", "ABCC", box.Text);
    }

    private static void FifoRapid()
    {
        CopyText("X"); CopyText("Y"); CopyText("Z");
        for (int i = 0; i < 3; i++) Paste(15);
        Pump(1500);
        Check("three pastes 15 ms apart", "XYZ", box.Text);
    }

    private static void MixedFormats()
    {
        SetMode("LIFO");
        string file = Process.GetCurrentProcess().MainModule.FileName;

        CopyText("T");
        Copy(delegate { using (Bitmap bmp = new Bitmap(40, 30)) Clipboard.SetImage(bmp); });
        Copy(delegate { StringCollection files = new StringCollection(); files.Add(file); Clipboard.SetFileDropList(files); });
        Copy(delegate { Clipboard.SetDataObject(Rich("H"), true); });

        Paste(450);
        Check("1st paste is the rich text", "H", box.Text);
        Check("2nd up is the file", file, Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList()[0] : "(no file on clipboard)");
        Paste(450);
        string size = "(no image on clipboard)";
        if (Clipboard.ContainsImage()) using (Image img = Clipboard.GetImage()) size = img.Width + "x" + img.Height;
        Check("3rd up is the image", "40x30", size);
        Paste(450);
        Check("4th up is the plain text", "T", Clipboard.GetText());
        Paste(450);
        Check("text items landed in the box", "HT", box.Text);
    }

    private static void FifoRichFormats()
    {
        SetMode("FIFO");
        Copy(delegate { Clipboard.SetDataObject(Rich("R"), true); });
        CopyText("Z");
        // In FIFO qlip has now put the first item back on the clipboard itself.
        IDataObject data = Clipboard.GetDataObject();
        Check("clipboard was rewritten by qlip", true, data != null && data.GetDataPresent("Qlip.Owned"));
        Check("rewritten item still has its HTML", true, Clipboard.ContainsText(TextDataFormat.Html));
        Check("rewritten item still has its RTF", true, Clipboard.ContainsText(TextDataFormat.Rtf));
        Paste(450); Paste(450);
        Check("paste x2", "RZ", box.Text);
    }

    private static void HoldToggle()
    {
        SetMode("LIFO");
        CopyText("A"); CopyText("B");
        PressHoldHotkey();
        Paste(450); Paste(450); Paste(450);
        Check("hold on: paste x3 repeats the current item", "BBB", box.Text);
        CopyText("C");
        Paste(450);
        Check("a copy made during hold is queued as usual", "BBBC", box.Text);
        PressHoldHotkey();
        Paste(450); Paste(450); Paste(450);
        Check("hold off: the queue carries on", "BBBCCBA", box.Text);
    }

    private const ushort F7 = 0x76, F8 = 0x77, F9 = 0x78, F10 = 0x79, F11 = 0x7A;

    private static void PressHoldHotkey()
    {
        PressHotkey(F11);
    }

    /// <summary>Ctrl+Alt+Shift+key: the combinations this test's config assigns to qlip's hotkeys.</summary>
    private static void PressHotkey(ushort vk)
    {
        if (GetForegroundWindow() != form.Handle && !TakeFocus()) throw new InvalidOperationException("lost keyboard focus");
        INPUT[] keys = new INPUT[]
        {
            Key(0x11, false), Key(0x12, false), Key(0x10, false), Key(vk, false),
            Key(vk, true), Key(0x10, true), Key(0x12, true), Key(0x11, true)
        };
        SendInput((uint)keys.Length, keys, Marshal.SizeOf(typeof(INPUT)));
        Pump(300);
    }

    private static void SkipAndUndo()
    {
        SetMode("LIFO");
        CopyText("A"); CopyText("B"); CopyText("C");
        PressHotkey(F9);
        Paste(450); Paste(450);
        Check("skip drops the next item", "BA", box.Text);

        CopyText("D");
        PressHotkey(F9);
        Paste(450);
        Check("skipping the only item leaves nothing to paste", "BA", box.Text);

        box.Clear();
        CopyText("A"); CopyText("B");
        Paste(450);
        PressHotkey(F10);
        Paste(450); Paste(450);
        Check("undo puts the pasted item back", "BBA", box.Text);
    }

    private static void PasteAll()
    {
        SetMode("LIFO");
        CopyText("A"); CopyText("B"); CopyText("C");
        PressHotkey(F8);
        Pump(900);
        Check("paste all joins the queue in paste order", "C\r\nB\r\nA", box.Text);
        box.Clear();
        CopyText("D");
        Paste(450); Paste(450);
        Check("queue is empty afterwards", "DD", box.Text);
    }

    private static void Picker()
    {
        SetMode("LIFO");
        CopyText("A"); CopyText("B"); CopyText("C");
        PressHotkey(F7);
        Pump(500);
        // The picker menu now has the keyboard; "3" chooses its third row (A, the oldest).
        INPUT[] three = new INPUT[] { Key(0x33, false), Key(0x33, true) };
        SendInput((uint)three.Length, three, Marshal.SizeOf(typeof(INPUT)));
        Pump(1200);
        Check("picking an item pastes it into the app that had focus", "A", box.Text);
        Check("focus came back to that app", true, GetForegroundWindow() == form.Handle);
        Paste(450); Paste(450);
        Check("the rest of the queue carries on", "ACB", box.Text);
    }

    private static void Expiry()
    {
        WriteConfig("LIFO", true, "0.05");   // three seconds
        Pump(900);
        CopyText("A");
        Pump(4500);
        CopyText("B");
        Paste(450); Paste(450);
        Check("an item left unpasted past the limit is dropped", "BB", box.Text);
        WriteConfig("LIFO", true);
        Pump(900);
    }

    private static void QueueOff()
    {
        WriteConfig("LIFO", false);
        Pump(900);
        CopyText("P"); CopyText("Q");
        Paste(450); Paste(450);
        Check("disabled behaves like a plain clipboard", "QQ", box.Text);
        WriteConfig("LIFO", true);
        Pump(900);
    }

    // ---- helpers -----------------------------------------------------------

    private static DataObject Rich(string text)
    {
        DataObject d = new DataObject();
        d.SetData(DataFormats.UnicodeText, text);
        d.SetData(DataFormats.Html, "<b>" + text + "</b>");
        d.SetData(DataFormats.Rtf, @"{\rtf1 " + text + "}");
        return d;
    }

    private static void Run(string name, Action test)
    {
        Console.WriteLine("-- " + name);
        try
        {
            box.Clear();
            test();
            Pump(600);   // let the last paste settle so the next test starts from an empty queue
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine("FAIL  " + name + " threw: " + ex.Message);
        }
    }

    private static void Check(string name, object expected, object actual)
    {
        bool ok = Equals(expected, actual);
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + (ok ? "" : "  expected <" + expected + "> got <" + actual + ">"));
    }

    private static void WriteConfig(string mode, bool enabled)
    {
        WriteConfig(mode, enabled, "0");
    }

    private static void WriteConfig(string mode, bool enabled, string expireMinutes)
    {
        // Hotkeys are moved to unlikely combinations so the test never fires the user's own.
        string json = "{ \"mode\": \"" + mode + "\", \"enabled\": " + (enabled ? "true" : "false") +
            ", \"expireMinutes\": " + expireMinutes +
            ", \"settleDelayMs\": 150, \"showOverlay\": true, \"pasteAllSeparator\": \"\\n\", \"startWithWindows\": false," +
            " \"hotkeys\": { \"toggle\": \"\", \"switchMode\": \"\", \"clear\": \"\"," +
            " \"showQueue\": \"Ctrl+Alt+Shift+F7\", \"pasteAll\": \"Ctrl+Alt+Shift+F8\", \"skip\": \"Ctrl+Alt+Shift+F9\"," +
            " \"undo\": \"Ctrl+Alt+Shift+F10\", \"hold\": \"Ctrl+Alt+Shift+F11\" }, \"excludedApps\": [] }";
        for (int i = 0; ; i++)
        {
            try { File.WriteAllText(configPath, json); return; }
            catch (IOException) { if (i > 10) throw; Thread.Sleep(50); }
        }
    }

    private static void SetMode(string mode)
    {
        WriteConfig(mode, true);
        Pump(900);
    }

    private static void CopyText(string text)
    {
        Copy(delegate { Clipboard.SetText(text); });
    }

    private static void Copy(Action set)
    {
        for (int i = 0; ; i++)
        {
            try { set(); break; }
            catch (ExternalException) { if (i > 10) throw; Pump(50); }
        }
        Pump(450);
    }

    private static void Paste(int waitMs)
    {
        // Never send a paste keystroke anywhere but our own text box.
        if (GetForegroundWindow() != form.Handle && !TakeFocus()) throw new InvalidOperationException("lost keyboard focus");
        if (!box.Focused) box.Focus();
        INPUT[] keys = new INPUT[] { Key(0x11, false), Key(0x56, false), Key(0x56, true), Key(0x11, true) };
        SendInput((uint)keys.Length, keys, Marshal.SizeOf(typeof(INPUT)));
        Pump(waitMs);
    }

    private static INPUT Key(ushort vk, bool up)
    {
        INPUT i = new INPUT();
        i.type = 1;
        i.U.ki.wVk = vk;
        i.U.ki.dwFlags = up ? 2u : 0u;
        return i;
    }

    private static bool TakeFocus()
    {
        for (int attempt = 0; attempt < 15; attempt++)
        {
            if (GetForegroundWindow() == form.Handle) { box.Focus(); Pump(50); return true; }
            uint pid;
            uint other = GetWindowThreadProcessId(GetForegroundWindow(), out pid);
            uint me = GetCurrentThreadId();
            if (other != 0 && other != me) AttachThreadInput(me, other, true);
            BringWindowToTop(form.Handle);
            SetForegroundWindow(form.Handle);
            if (other != 0 && other != me) AttachThreadInput(me, other, false);
            form.Activate();
            Pump(150);
        }
        return false;
    }

    private static void Pump(int ms)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
    }
}
