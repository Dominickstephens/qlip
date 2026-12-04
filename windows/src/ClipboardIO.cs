using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Qlip
{
    internal enum SnapshotResult { Ok, Own, Empty, Excluded, TooLarge, Busy }

    /// <summary>Raw Win32 clipboard access: snapshot every format of a copy and write it back later.</summary>
    internal static class ClipboardIO
    {
        public const string OwnedFormatName = "Qlip.Owned";

        private static readonly uint OwnedFormat = Native.RegisterClipboardFormat(OwnedFormatName);
        private static readonly uint NoHistoryFormat = Native.RegisterClipboardFormat("CanIncludeInClipboardHistory");
        private static readonly uint ExcludeFormat = Native.RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");

        // Formats that must not be replayed: OLE bookkeeping that points at the source
        // app's live object, and clipboard-policy markers that describe one specific write.
        private static readonly HashSet<string> SkipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "DataObject", "Ole Private Data", OwnedFormatName,
            "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard",
            "ExcludeClipboardContentFromMonitorProcessing"
        };

        private static bool Open(IntPtr hwnd)
        {
            for (int i = 0; i < 12; i++)
            {
                if (Native.OpenClipboard(hwnd)) return true;
                Thread.Sleep(15);
            }
            return false;
        }

        /// <summary>True for formats whose handle is not a plain memory block we can copy.</summary>
        private static bool IsHandleFormat(uint id)
        {
            if (id == Native.CF_BITMAP || id == Native.CF_METAFILEPICT || id == Native.CF_PALETTE) return true;
            if (id >= 0x0080 && id <= 0x008E) return true;   // owner-display / DSP formats
            if (id >= 0x0200 && id <= 0x03FF) return true;   // private and GDI-object ranges
            return false;
        }

        public static SnapshotResult Snapshot(IntPtr hwnd, long maxBytes, out ClipItem item)
        {
            item = null;
            if (!Open(hwnd)) return SnapshotResult.Busy;
            try
            {
                if (Native.IsClipboardFormatAvailable(OwnedFormat)) return SnapshotResult.Own;
                if (Native.IsClipboardFormatAvailable(ExcludeFormat)) return SnapshotResult.Excluded;

                List<uint> ids = new List<uint>();
                uint f = 0;
                while ((f = Native.EnumClipboardFormats(f)) != 0) ids.Add(f);
                if (ids.Count == 0) return SnapshotResult.Empty;

                // Windows synthesises the sibling text and bitmap formats on demand, so
                // storing one of each family is enough and halves the memory for images.
                bool hasUnicode = ids.Contains(Native.CF_UNICODETEXT);
                int dib = ids.IndexOf(Native.CF_DIB), dibV5 = ids.IndexOf(Native.CF_DIBV5);
                uint skipDib = 0;
                if (dib >= 0 && dibV5 >= 0) skipDib = dib < dibV5 ? Native.CF_DIBV5 : Native.CF_DIB;

                ClipItem result = new ClipItem();
                foreach (uint id in ids)
                {
                    if (IsHandleFormat(id)) continue;
                    if (hasUnicode && (id == Native.CF_TEXT || id == Native.CF_OEMTEXT)) continue;
                    if (id == skipDib) continue;

                    string name = null;
                    if (id >= 0xC000)
                    {
                        StringBuilder sb = new StringBuilder(256);
                        if (Native.GetClipboardFormatName(id, sb, sb.Capacity) > 0) name = sb.ToString();
                        if (name == null || SkipNames.Contains(name)) continue;
                    }

                    IntPtr h = Native.GetClipboardData(id);
                    if (h == IntPtr.Zero) continue;

                    byte[] data;
                    bool emf = id == Native.CF_ENHMETAFILE;
                    if (emf)
                    {
                        uint size = Native.GetEnhMetaFileBits(h, 0, null);
                        if (size == 0) continue;
                        if (result.TotalBytes + size > maxBytes) return SnapshotResult.TooLarge;
                        data = new byte[size];
                        Native.GetEnhMetaFileBits(h, size, data);
                    }
                    else
                    {
                        ulong size = Native.GlobalSize(h).ToUInt64();
                        if ((long)size + result.TotalBytes > maxBytes || size > int.MaxValue) return SnapshotResult.TooLarge;
                        data = new byte[(int)size];
                        if (size > 0)
                        {
                            IntPtr p = Native.GlobalLock(h);
                            if (p == IntPtr.Zero) continue;
                            try { Marshal.Copy(p, data, 0, data.Length); }
                            finally { Native.GlobalUnlock(h); }
                        }
                    }

                    ClipFormat cf = new ClipFormat();
                    cf.Id = id;
                    cf.Name = name;
                    cf.Data = data;
                    cf.IsEnhMetafile = emf;
                    result.Formats.Add(cf);
                    result.TotalBytes += data.Length;
                }

                if (result.Formats.Count == 0) return SnapshotResult.Empty;
                result.Hash = ComputeHash(result);
                result.Preview = Describe(result);
                item = result;
                return SnapshotResult.Ok;
            }
            finally
            {
                Native.CloseClipboard();
            }
        }

        /// <summary>Replace the clipboard contents with a stored item, tagged as our own write.</summary>
        public static bool Write(IntPtr hwnd, ClipItem item)
        {
            if (!Open(hwnd)) return false;
            try
            {
                if (!Native.EmptyClipboard()) return false;
                int written = 0;
                foreach (ClipFormat cf in item.Formats)
                {
                    uint id = cf.Name != null ? Native.RegisterClipboardFormat(cf.Name) : cf.Id;
                    if (id == 0) continue;
                    if (cf.IsEnhMetafile)
                    {
                        IntPtr emf = Native.SetEnhMetaFileBits((uint)cf.Data.Length, cf.Data);
                        if (emf == IntPtr.Zero) continue;
                        if (Native.SetClipboardData(id, emf) == IntPtr.Zero) Native.DeleteEnhMetaFile(emf);
                        else written++;
                    }
                    else if (SetBytes(id, cf.Data)) written++;
                }
                SetBytes(OwnedFormat, new byte[] { 1, 0, 0, 0 });
                SetBytes(NoHistoryFormat, new byte[] { 0, 0, 0, 0 });   // already in Win+V history from the original copy
                return written > 0;
            }
            finally
            {
                Native.CloseClipboard();
            }
        }

        public static bool Clear(IntPtr hwnd)
        {
            if (!Open(hwnd)) return false;
            try { return Native.EmptyClipboard(); }
            finally { Native.CloseClipboard(); }
        }

        /// <summary>The plain text of an item, or null if it has none (an image or files, say).</summary>
        public static string GetText(ClipItem item)
        {
            string s = null;
            ClipFormat text = Find(item, Native.CF_UNICODETEXT);
            if (text != null) s = Encoding.Unicode.GetString(text.Data);
            else
            {
                ClipFormat ansi = Find(item, Native.CF_TEXT);
                if (ansi != null) s = Encoding.Default.GetString(ansi.Data);
            }
            if (s == null) return null;
            int nul = s.IndexOf('\0');
            return nul >= 0 ? s.Substring(0, nul) : s;
        }

        /// <summary>A plain-text item that is not tied to any copy (used by "paste all").</summary>
        public static ClipItem FromText(string text)
        {
            ClipFormat cf = new ClipFormat();
            cf.Id = Native.CF_UNICODETEXT;
            cf.Data = Encoding.Unicode.GetBytes(text + "\0");
            ClipItem item = new ClipItem();
            item.Formats.Add(cf);
            item.TotalBytes = cf.Data.Length;
            item.Hash = ComputeHash(item);
            item.Preview = Describe(item);
            return item;
        }

        private static bool SetBytes(uint format, byte[] data)
        {
            // A zero-length block cannot be allocated as moveable memory; one byte keeps the format present.
            int size = Math.Max(data.Length, 1);
            IntPtr h = Native.GlobalAlloc(Native.GMEM_MOVEABLE, new UIntPtr((uint)size));
            if (h == IntPtr.Zero) return false;
            IntPtr p = Native.GlobalLock(h);
            if (p == IntPtr.Zero) { Native.GlobalFree(h); return false; }
            if (data.Length > 0) Marshal.Copy(data, 0, p, data.Length);
            else Marshal.WriteByte(p, 0);
            Native.GlobalUnlock(h);
            if (Native.SetClipboardData(format, h) == IntPtr.Zero)
            {
                Native.GlobalFree(h);   // ownership only transfers on success
                return false;
            }
            return true;
        }

        private static ulong ComputeHash(ClipItem item)
        {
            ulong h = 14695981039346656037UL;
            unchecked
            {
                foreach (ClipFormat cf in item.Formats)
                {
                    string key = cf.Name ?? cf.Id.ToString();
                    foreach (char c in key) { h ^= c; h *= 1099511628211UL; }
                    byte[] d = cf.Data;
                    for (int i = 0; i < d.Length; i++) { h ^= d[i]; h *= 1099511628211UL; }
                }
            }
            return h;
        }

        private static ClipFormat Find(ClipItem item, uint id)
        {
            foreach (ClipFormat cf in item.Formats) if (cf.Name == null && cf.Id == id) return cf;
            return null;
        }

        /// <summary>Short human-readable label for the tray menu.</summary>
        private static string Describe(ClipItem item)
        {
            try
            {
                ClipFormat files = Find(item, Native.CF_HDROP);
                if (files != null && files.Data.Length >= 20)
                {
                    int offset = BitConverter.ToInt32(files.Data, 0);
                    bool wide = BitConverter.ToInt32(files.Data, 16) != 0;
                    if (offset > 0 && offset < files.Data.Length)
                    {
                        Encoding enc = wide ? Encoding.Unicode : Encoding.Default;
                        string all = enc.GetString(files.Data, offset, files.Data.Length - offset);
                        int end = all.IndexOf("\0\0", StringComparison.Ordinal);
                        if (end >= 0) all = all.Substring(0, end);
                        string[] names = all.Split(new char[] { '\0' }, StringSplitOptions.RemoveEmptyEntries);
                        if (names.Length > 0)
                        {
                            string first = System.IO.Path.GetFileName(names[0].TrimEnd('\\'));
                            if (first.Length == 0) first = names[0];
                            item.Kind = ClipKind.Files;
                            return names.Length == 1 ? "[file] " + first : "[" + names.Length + " files] " + first + ", ...";
                        }
                    }
                }

                string s = GetText(item);
                if (s != null)
                {
                    s = string.Join(" ", s.Split(new char[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
                    if (s.Length > 48) s = s.Substring(0, 47) + "...";
                    if (s.Length > 0) { item.Kind = ClipKind.Text; return s; }
                }

                ClipFormat image = Find(item, Native.CF_DIB) ?? Find(item, Native.CF_DIBV5);
                if (image != null && image.Data.Length >= 12)
                {
                    int w = BitConverter.ToInt32(image.Data, 4), h = Math.Abs(BitConverter.ToInt32(image.Data, 8));
                    item.Kind = ClipKind.Image;
                    return "[image " + w + "x" + h + "]";
                }
            }
            catch (Exception ex)
            {
                Log.Error("describe", ex);
            }

            ClipFormat any = item.Formats[0];
            return "[" + (any.Name ?? "format " + any.Id) + (item.Formats.Count > 1 ? " +" + (item.Formats.Count - 1) : "") + "]";
        }
    }
}
