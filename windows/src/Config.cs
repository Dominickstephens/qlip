using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace Qlip
{
    internal sealed class Config
    {
        /// <summary>Hotkey names in config.json, with their defaults.</summary>
        public static readonly string[,] HotkeyDefaults =
        {
            { "toggle", "Ctrl+Alt+Q" },
            { "switchMode", "Ctrl+Alt+M" },
            { "hold", "Ctrl+Alt+H" },
            { "skip", "Ctrl+Alt+X" },
            { "undo", "Ctrl+Alt+Z" },
            { "pasteAll", "Ctrl+Alt+A" },
            { "showQueue", "Ctrl+Alt+Space" },
            { "clear", "Ctrl+Alt+Backspace" }
        };

        public QueueMode Mode = QueueMode.LIFO;
        public bool Enabled = true;
        public double ExpireMinutes = 10;          // 0 = items never expire
        public int MaxItems = 50;
        public int SettleDelayMs = 150;
        public int MaxItemMB = 64;
        public int MaxTotalMB = 256;
        public bool ShowOverlay = true;
        public string PasteAllSeparator = "\n";
        public bool StartWithWindows = false;
        public Dictionary<string, string> Hotkeys = new Dictionary<string, string>();
        public List<string> ExcludedApps = new List<string>();

        /// <summary>Set when the file on disk lacks settings this version knows, so it gets rewritten in full.</summary>
        public bool Incomplete;

        public Config()
        {
            for (int i = 0; i < HotkeyDefaults.GetLength(0); i++) Hotkeys[HotkeyDefaults[i, 0]] = HotkeyDefaults[i, 1];
        }

        public static string DefaultPath
        {
            get
            {
                return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "qlip", "config.json");
            }
        }

        /// <summary>Returns null when the file exists but cannot be parsed, so the caller keeps its current settings.</summary>
        public static Config Load(string path)
        {
            if (!File.Exists(path))
            {
                Config fresh = new Config();
                fresh.Save(path);
                return fresh;
            }
            try
            {
                string json = File.ReadAllText(path);
                Dictionary<string, object> d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                if (d == null) return null;
                Config c = new Config();
                object v;
                if (d.TryGetValue("mode", out v))
                    c.Mode = string.Equals(Convert.ToString(v), "FIFO", StringComparison.OrdinalIgnoreCase) ? QueueMode.FIFO : QueueMode.LIFO;
                if (d.TryGetValue("enabled", out v)) c.Enabled = Convert.ToBoolean(v);
                if (d.TryGetValue("expireMinutes", out v)) c.ExpireMinutes = Math.Max(0, Convert.ToDouble(v, CultureInfo.InvariantCulture));
                else c.Incomplete = true;
                if (d.TryGetValue("maxItems", out v)) c.MaxItems = Math.Max(1, Convert.ToInt32(v));
                if (d.TryGetValue("settleDelayMs", out v)) c.SettleDelayMs = Math.Max(10, Convert.ToInt32(v));
                if (d.TryGetValue("maxItemMB", out v)) c.MaxItemMB = Math.Max(1, Convert.ToInt32(v));
                if (d.TryGetValue("maxTotalMB", out v)) c.MaxTotalMB = Math.Max(1, Convert.ToInt32(v));
                if (d.TryGetValue("showOverlay", out v)) c.ShowOverlay = Convert.ToBoolean(v);
                else c.Incomplete = true;
                if (d.TryGetValue("pasteAllSeparator", out v)) c.PasteAllSeparator = Convert.ToString(v);
                else c.Incomplete = true;
                if (d.TryGetValue("startWithWindows", out v)) c.StartWithWindows = Convert.ToBoolean(v);

                Dictionary<string, object> h = d.TryGetValue("hotkeys", out v) ? v as Dictionary<string, object> : null;
                for (int i = 0; i < HotkeyDefaults.GetLength(0); i++)
                {
                    string name = HotkeyDefaults[i, 0];
                    object k;
                    if (h != null && h.TryGetValue(name, out k)) c.Hotkeys[name] = Convert.ToString(k);
                    else c.Incomplete = true;
                }

                if (d.TryGetValue("excludedApps", out v))
                {
                    IEnumerable list = v as IEnumerable;
                    if (list != null && !(v is string))
                        foreach (object o in list)
                            if (o != null) c.ExcludedApps.Add(Convert.ToString(o));
                }
                return c;
            }
            catch (Exception ex)
            {
                Log.Error("config load", ex);
                return null;
            }
        }

        public void Save(string path)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                JavaScriptSerializer js = new JavaScriptSerializer();
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("{");
                sb.AppendLine("  \"mode\": \"" + Mode + "\",");
                sb.AppendLine("  \"enabled\": " + (Enabled ? "true" : "false") + ",");
                sb.AppendLine("  \"expireMinutes\": " + ExpireMinutes.ToString(CultureInfo.InvariantCulture) + ",");
                sb.AppendLine("  \"maxItems\": " + MaxItems + ",");
                sb.AppendLine("  \"settleDelayMs\": " + SettleDelayMs + ",");
                sb.AppendLine("  \"maxItemMB\": " + MaxItemMB + ",");
                sb.AppendLine("  \"maxTotalMB\": " + MaxTotalMB + ",");
                sb.AppendLine("  \"showOverlay\": " + (ShowOverlay ? "true" : "false") + ",");
                sb.AppendLine("  \"pasteAllSeparator\": " + js.Serialize(PasteAllSeparator ?? "") + ",");
                sb.AppendLine("  \"startWithWindows\": " + (StartWithWindows ? "true" : "false") + ",");
                sb.AppendLine("  \"hotkeys\": {");
                int n = HotkeyDefaults.GetLength(0);
                for (int i = 0; i < n; i++)
                {
                    string name = HotkeyDefaults[i, 0];
                    sb.AppendLine("    \"" + name + "\": " + js.Serialize(Hotkeys[name] ?? "") + (i < n - 1 ? "," : ""));
                }
                sb.AppendLine("  },");
                sb.AppendLine("  \"excludedApps\": " + js.Serialize(ExcludedApps));
                sb.AppendLine("}");
                File.WriteAllText(path, sb.ToString());
                Incomplete = false;
            }
            catch (Exception ex)
            {
                Log.Error("config save", ex);
            }
        }
    }

    internal static class Log
    {
        private static readonly object gate = new object();
        private static string path;
        public static bool Verbose;

        public static void Init(string logPath, bool verbose)
        {
            path = logPath;
            Verbose = verbose;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                FileInfo fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 1024 * 1024) fi.Delete();
            }
            catch { }
        }

        public static void Debug(string message)
        {
            if (Verbose) Write("debug " + message);
        }

        public static void Error(string message, Exception ex)
        {
            Write("ERROR " + message + (ex != null ? ": " + ex : ""));
        }

        private static void Write(string line)
        {
            if (path == null) return;
            lock (gate)
            {
                try { File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + line + Environment.NewLine); }
                catch { }
            }
        }
    }
}
