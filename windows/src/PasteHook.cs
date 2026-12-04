using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace Qlip
{
    /// <summary>
    /// Watches for paste keystrokes system-wide. The hook lives on its own thread so
    /// slow clipboard work elsewhere can never stall keyboard input (Windows silently
    /// removes a low-level hook that stops answering in time).
    /// </summary>
    internal sealed class PasteHook : IDisposable
    {
        public const int ModCtrl = 1, ModShift = 2;   // a chord is (vk << 8) | modifiers

        // Tags keystrokes we inject ourselves so the hook lets them straight through.
        private static readonly IntPtr Magic = new IntPtr(0x51434C50);

        private readonly Func<int, bool> onPaste;      // returns true to swallow the keystroke
        private readonly ManualResetEvent ready = new ManualResetEvent(false);
        private Native.LowLevelKeyboardProc proc;      // kept alive for the lifetime of the hook
        private IntPtr hook;

        public bool Installed { get; private set; }

        public PasteHook(Func<int, bool> onPaste)
        {
            this.onPaste = onPaste;
        }

        public void Start()
        {
            Thread t = new Thread(Run);
            t.IsBackground = true;
            t.Name = "qlip keyboard hook";
            t.Start();
            ready.WaitOne(3000);
        }

        private void Run()
        {
            proc = Callback;
            hook = Native.SetWindowsHookEx(Native.WH_KEYBOARD_LL, proc, Native.GetModuleHandle(null), 0);
            Installed = hook != IntPtr.Zero;
            if (!Installed) Log.Error("SetWindowsHookEx failed, error " + Marshal.GetLastWin32Error(), null);
            ready.Set();
            if (Installed) Application.Run();   // low-level hooks need a message loop on their thread
        }

        private IntPtr Callback(int nCode, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                int msg = wParam.ToInt32();
                if (nCode >= 0 && (msg == Native.WM_KEYDOWN || msg == Native.WM_SYSKEYDOWN))
                {
                    Native.KBDLLHOOKSTRUCT k = (Native.KBDLLHOOKSTRUCT)Marshal.PtrToStructure(lParam, typeof(Native.KBDLLHOOKSTRUCT));
                    if (k.dwExtraInfo != Magic)
                    {
                        int chord = DetectPaste((int)k.vkCode);
                        if (chord != 0 && onPaste(chord)) return new IntPtr(1);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Error("hook callback", ex);
            }
            return Native.CallNextHookEx(hook, nCode, wParam, lParam);
        }

        /// <summary>Ctrl+V, Ctrl+Shift+V and Shift+Insert. Alt or Win held means it is some other shortcut.</summary>
        private static int DetectPaste(int vk)
        {
            if (vk != Native.VK_V && vk != Native.VK_INSERT) return 0;
            if (Native.KeyDown(Native.VK_MENU) || Native.KeyDown(Native.VK_LWIN) || Native.KeyDown(Native.VK_RWIN)) return 0;
            bool ctrl = Native.KeyDown(Native.VK_CONTROL), shift = Native.KeyDown(Native.VK_SHIFT);
            if (vk == Native.VK_V && ctrl) return (vk << 8) | ModCtrl | (shift ? ModShift : 0);
            if (vk == Native.VK_INSERT && shift && !ctrl) return (vk << 8) | ModShift;
            return 0;
        }

        /// <summary>Re-send a paste chord that was held back, pressing only the modifiers not already down.</summary>
        public static void Inject(int chord)
        {
            int vk = chord >> 8;
            List<Native.INPUT> inputs = new List<Native.INPUT>();
            bool addCtrl = (chord & ModCtrl) != 0 && !Native.KeyDown(Native.VK_CONTROL);
            bool addShift = (chord & ModShift) != 0 && !Native.KeyDown(Native.VK_SHIFT);
            uint ext = vk == Native.VK_INSERT ? Native.KEYEVENTF_EXTENDEDKEY : 0;

            if (addCtrl) inputs.Add(Key(Native.VK_CONTROL, 0));
            if (addShift) inputs.Add(Key(Native.VK_SHIFT, 0));
            inputs.Add(Key(vk, ext));
            inputs.Add(Key(vk, ext | Native.KEYEVENTF_KEYUP));
            if (addShift) inputs.Add(Key(Native.VK_SHIFT, Native.KEYEVENTF_KEYUP));
            if (addCtrl) inputs.Add(Key(Native.VK_CONTROL, Native.KEYEVENTF_KEYUP));

            Native.INPUT[] arr = inputs.ToArray();
            Native.SendInput((uint)arr.Length, arr, Marshal.SizeOf(typeof(Native.INPUT)));
        }

        private static Native.INPUT Key(int vk, uint flags)
        {
            Native.INPUT i = new Native.INPUT();
            i.type = Native.INPUT_KEYBOARD;
            i.U.ki.wVk = (ushort)vk;
            i.U.ki.dwFlags = flags;
            i.U.ki.dwExtraInfo = Magic;
            return i;
        }

        public void Dispose()
        {
            if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
            hook = IntPtr.Zero;
        }
    }
}
