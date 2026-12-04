using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Windows.Forms;

namespace Qlip
{
    /// <summary>
    /// Ties the queue to the real clipboard. The rule it maintains: while the queue is
    /// non-empty, the system clipboard holds the item the next paste should produce.
    /// A paste keystroke therefore goes through untouched; shortly afterwards the item
    /// is removed and the following one is loaded.
    ///
    /// Everything here runs on the UI thread except OnPasteChord, which the keyboard
    /// hook thread calls and which only touches the fields guarded by "gate".
    /// </summary>
    internal sealed class Engine
    {
        public const int MsgPaste = Native.WM_APP + 1;

        private const int DebounceMs = 40;      // lets apps that write the clipboard in several steps finish
        private const int CoalesceMs = 250;     // captures closer together than this are one copy, not two
        private const int MaxHeld = 20;
        private const int MaxHistory = 20;
        private const int StuckMs = 6000;       // a paste that has not settled by now never will
        private const int PasteChord = (Native.VK_V << 8) | PasteHook.ModCtrl;

        private readonly IntPtr hwnd;
        private readonly ClipQueue queue = new ClipQueue();
        private readonly List<ClipItem> history = new List<ClipItem>();   // consumed items, newest last, for undo
        private readonly Timer debounce = new Timer();
        private readonly Timer settle = new Timer();
        private readonly Timer expiry = new Timer();
        private readonly Timer launch = new Timer();
        private Config cfg = new Config();
        private string[] excluded = new string[0];

        private ClipItem clipboardItem;   // the item known to be on the clipboard right now, if any
        private bool ghost;               // clipboard holds something we did not queue (secret, oversize, ...)
        private bool dirty;               // clipboard changed and has not been captured yet
        private bool hold;                // pastes repeat the current item instead of consuming it
        private uint seqSeen;             // clipboard sequence number as of our last capture or write
        private int busyRetries;

        private ClipItem lastCaptured;
        private DateTime lastCaptureAt = DateTime.MinValue;
        private DateTime lastPasteAt = DateTime.MinValue;

        private readonly List<ClipItem> pendingPop = new List<ClipItem>();   // what the in-flight paste will consume
        private bool pendingGhost;
        private List<ClipItem> launchConsume;   // a paste we are about to send ourselves, once modifiers are released
        private DateTime launchStarted;

        private readonly object gate = new object();
        private bool armed;               // gate: a paste right now should consume something
        private bool advancePending;      // gate: a paste is in flight, clipboard not advanced yet
        private int advanceStarted;       // gate: tick count when that began
        private int held;                 // gate: pastes swallowed while waiting for that advance
        private int heldChord;            // gate

        public event EventHandler Changed;
        public event EventHandler Flash;  // a command changed what is next; worth showing the user

        public Engine(IntPtr hwnd)
        {
            this.hwnd = hwnd;
            seqSeen = Native.GetClipboardSequenceNumber();
            debounce.Interval = DebounceMs;
            debounce.Tick += delegate { Capture(); };
            settle.Tick += delegate { Advance(); };
            launch.Interval = 15;
            launch.Tick += delegate { LaunchTick(); };
            expiry.Interval = 1000;
            expiry.Tick += delegate { Expire(); };
            expiry.Start();
        }

        public int Count { get { return queue.Count; } }
        public QueueMode Mode { get { return queue.Mode; } }
        public bool Enabled { get { return cfg.Enabled; } }
        public bool Hold { get { return hold; } }
        public bool CanUndo { get { return history.Count > 0; } }

        public string NextPreview
        {
            get { ClipItem h = queue.Head; return h == null ? null : h.Preview; }
        }

        public List<ClipItem> ItemsInPasteOrder()
        {
            return queue.InPasteOrder();
        }

        public void ApplyConfig(Config c)
        {
            bool wasEnabled = cfg.Enabled;
            cfg = c;
            queue.Mode = c.Mode;
            settle.Interval = Math.Max(10, c.SettleDelayMs);

            List<string> names = new List<string>();
            foreach (string s in c.ExcludedApps)
            {
                string n = (s ?? "").Trim().ToLowerInvariant();
                if (n.EndsWith(".exe")) n = n.Substring(0, n.Length - 4);
                if (n.Length > 0) names.Add(n);
            }
            excluded = names.ToArray();

            if (!c.Enabled || !wasEnabled)
            {
                // Off means a plain clipboard; coming back on starts from an empty queue.
                queue.Clear();
                history.Clear();
                clipboardItem = null;
                ghost = false;
                dirty = false;
                hold = false;
                debounce.Stop();
                seqSeen = Native.GetClipboardSequenceNumber();
            }
            else SyncToHead();   // a mode switch changes which item is next

            UpdateArmed();
            RaiseChanged();
        }

        // ---- commands ----------------------------------------------------------

        public void Clear()
        {
            queue.Clear();
            history.Clear();
            ghost = false;
            UpdateArmed();
            RaiseChanged();
        }

        /// <summary>While hold is on, copies still queue up but pastes do not advance the queue.</summary>
        public void SetHold(bool value)
        {
            hold = value && cfg.Enabled;
            UpdateArmed();
            RaiseChanged();
        }

        /// <summary>Drop the next item without pasting it.</summary>
        public bool Skip()
        {
            ClipItem head = queue.Head;
            if (!cfg.Enabled || head == null || PasteInFlight()) return false;
            Drop(head, true);
            return true;
        }

        /// <summary>Remove one specific item from the queue.</summary>
        public void RemoveItem(ClipItem item)
        {
            if (!cfg.Enabled || !queue.Contains(item) || PasteInFlight()) return;
            Drop(item, false);
        }

        private void Drop(ClipItem item, bool undoable)
        {
            queue.Remove(item);
            if (undoable) Remembered(item);
            if (queue.Count == 0 && ReferenceEquals(clipboardItem, item))
            {
                // It was the only thing left and the user does not want it: do not leave it pasteable.
                if (Native.GetClipboardSequenceNumber() == seqSeen && ClipboardIO.Clear(hwnd))
                {
                    clipboardItem = null;
                    seqSeen = Native.GetClipboardSequenceNumber();
                }
            }
            if (queue.Count == 0) ghost = false;
            SyncToHead();
            UpdateArmed();
            RaiseChanged();
            RaiseFlash();
        }

        /// <summary>Put the most recently consumed item back so that it is next again.</summary>
        public bool Undo()
        {
            if (!cfg.Enabled || history.Count == 0 || PasteInFlight()) return false;
            ClipItem item = history[history.Count - 1];
            history.RemoveAt(history.Count - 1);
            item.QueuedAt = DateTime.UtcNow;
            queue.PushHead(item);
            SyncToHead();
            UpdateArmed();
            RaiseChanged();
            RaiseFlash();
            return true;
        }

        public void MoveToFront(ClipItem item)
        {
            if (!cfg.Enabled || PasteInFlight() || !queue.MoveToHead(item)) return;
            SyncToHead();
            UpdateArmed();
            RaiseChanged();
        }

        /// <summary>Move an item to a given position in paste order (0 = next to be pasted).</summary>
        public void MoveItem(ClipItem item, int pastePosition)
        {
            if (!cfg.Enabled || PasteInFlight() || !queue.MoveToPastePosition(item, pastePosition)) return;
            SyncToHead();
            UpdateArmed();
            RaiseChanged();
        }

        /// <summary>Paste one specific item into the focused app now, out of turn.</summary>
        public bool PasteNow(ClipItem item)
        {
            if (!cfg.Enabled || dirty || !queue.Contains(item) || !ClaimPaste()) return false;
            ghost = false;
            queue.MoveToHead(item);
            SyncToHead();
            RaiseChanged();
            if (!ReferenceEquals(clipboardItem, item))
            {
                Advance();   // could not load it; release the claim
                return false;
            }
            List<ClipItem> consume = new List<ClipItem>();
            if (!hold) consume.Add(item);
            BeginLaunch(consume);
            return true;
        }

        /// <summary>
        /// Paste every text item at once, in paste order, joined by the configured separator.
        /// Returns how many non-text items were left in the queue, or -1 if nothing was pasted.
        /// </summary>
        public int PasteAll()
        {
            if (!cfg.Enabled || dirty || queue.Count == 0) return -1;

            List<ClipItem> textItems = new List<ClipItem>();
            List<string> texts = new List<string>();
            int others = 0;
            foreach (ClipItem i in queue.InPasteOrder())
            {
                string t = ClipboardIO.GetText(i);
                if (t == null) { others++; continue; }
                textItems.Add(i);
                texts.Add(t);
            }
            if (textItems.Count == 0 || !ClaimPaste()) return -1;

            string separator = (cfg.PasteAllSeparator ?? "").Replace("\r\n", "\n").Replace("\n", "\r\n");
            ClipItem joined = ClipboardIO.FromText(string.Join(separator, texts.ToArray()));
            if (Native.GetClipboardSequenceNumber() != seqSeen || !ClipboardIO.Write(hwnd, joined))
            {
                Advance();
                return -1;
            }
            clipboardItem = joined;
            ghost = false;
            seqSeen = Native.GetClipboardSequenceNumber();
            BeginLaunch(hold ? new List<ClipItem>() : textItems);
            return others;
        }

        // ---- copy side ---------------------------------------------------------

        public void OnClipboardUpdate()
        {
            uint seq = Native.GetClipboardSequenceNumber();
            if (!cfg.Enabled) { seqSeen = seq; return; }
            if (seq == seqSeen) return;   // echo of our own write, or of formats we rendered while capturing
            dirty = true;
            UpdateArmed();
            debounce.Stop();
            debounce.Start();
        }

        private void Capture()
        {
            debounce.Stop();
            if (!cfg.Enabled) { dirty = false; return; }

            ClipItem item = null;
            SnapshotResult r = IsForegroundExcluded()
                ? SnapshotResult.Excluded
                : ClipboardIO.Snapshot(hwnd, (long)cfg.MaxItemMB * 1024 * 1024, out item);

            if (r == SnapshotResult.Busy && busyRetries++ < 5) { debounce.Start(); return; }
            busyRetries = 0;
            seqSeen = Native.GetClipboardSequenceNumber();
            dirty = false;
            DateTime now = DateTime.UtcNow;
            Log.Debug("capture " + r + (item != null ? " \"" + item.Preview + "\" " + item.Formats.Count + " formats, " + item.TotalBytes + " bytes" : ""));

            if (r == SnapshotResult.Ok)
            {
                bool sameAsClipboard = clipboardItem != null && item.Hash == clipboardItem.Hash && item.TotalBytes == clipboardItem.TotalBytes;
                if (sameAsClipboard && (queue.Contains(clipboardItem) || (now - lastPasteAt).TotalMilliseconds < 1000))
                {
                    // Same content re-announced (a late-rendered format, or the same thing copied twice in a row).
                }
                else if (queue.Contains(lastCaptured) && (now - lastCaptureAt).TotalMilliseconds < CoalesceMs)
                {
                    queue.Replace(lastCaptured, item);
                    Remember(item, now);
                }
                else
                {
                    queue.Add(item, cfg.MaxItems, (long)cfg.MaxTotalMB * 1024 * 1024);
                    Remember(item, now);
                }
            }
            else if (r != SnapshotResult.Own)
            {
                clipboardItem = null;
                ghost = queue.Count > 0;
            }

            SyncToHead();
            UpdateArmed();
            RaiseChanged();
        }

        private void Remember(ClipItem item, DateTime now)
        {
            lastCaptured = item;
            lastCaptureAt = now;
            clipboardItem = item;
            ghost = false;
        }

        /// <summary>Make the clipboard hold the item that should be pasted next.</summary>
        private void SyncToHead()
        {
            ClipItem head = queue.Head;
            if (head == null || ghost || ReferenceEquals(head, clipboardItem)) return;

            if (Native.GetClipboardSequenceNumber() != seqSeen)
            {
                // Something was copied that we have not captured yet. Do not overwrite it:
                // capture first, and that capture will sync again.
                dirty = true;
                debounce.Stop();
                debounce.Start();
                return;
            }

            if (ClipboardIO.Write(hwnd, head))
            {
                clipboardItem = head;
                Log.Debug("clipboard <- \"" + head.Preview + "\"");
            }
            else
            {
                Log.Error("could not write clipboard for \"" + head.Preview + "\"", null);
                clipboardItem = null;
                ghost = true;   // next paste passes whatever is there, then we try again
            }
            seqSeen = Native.GetClipboardSequenceNumber();
        }

        /// <summary>Drop items that have sat unpasted for longer than the configured time.</summary>
        private void Expire()
        {
            if (!cfg.Enabled || cfg.ExpireMinutes <= 0 || hold || dirty || queue.Count == 0 || PasteInFlight()) return;
            int removed = queue.RemoveOlderThan(DateTime.UtcNow.AddMinutes(-cfg.ExpireMinutes));
            if (removed == 0) return;
            Log.Debug("expired " + removed + ", " + queue.Count + " left");
            if (queue.Count == 0) ghost = false;   // the clipboard keeps whatever it holds
            SyncToHead();
            UpdateArmed();
            RaiseChanged();
        }

        // ---- paste side --------------------------------------------------------

        /// <summary>Hook thread. Returns true to swallow the keystroke (it is re-sent after the clipboard advances).</summary>
        public bool OnPasteChord(int chord)
        {
            if (excluded.Length > 0 && IsForegroundExcluded()) return false;
            lock (gate)
            {
                if (advancePending && unchecked(Environment.TickCount - advanceStarted) > StuckMs)
                {
                    // Safety net: never keep swallowing the user's pastes because of a lost timer.
                    Log.Error("paste never settled; resetting", null);
                    advancePending = false;
                    held = 0;
                }
                if (advancePending)
                {
                    // Pasting faster than the previous paste could settle: hold this one back.
                    if (held >= MaxHeld) return true;
                    held++;
                    heldChord = chord;
                    return true;
                }
                if (!armed) return false;
                advancePending = true;
                advanceStarted = Environment.TickCount;
            }
            Native.PostMessage(hwnd, MsgPaste, IntPtr.Zero, IntPtr.Zero);
            return false;
        }

        /// <summary>UI thread: a paste keystroke just went through to the focused app.</summary>
        public void OnPasteMessage()
        {
            BeginSettle(null);
        }

        /// <summary>Reserve the paste pipeline for a paste we will send ourselves. User pastes are held meanwhile.</summary>
        private bool ClaimPaste()
        {
            lock (gate)
            {
                if (advancePending) return false;
                advancePending = true;
                advanceStarted = Environment.TickCount;
                return true;
            }
        }

        private bool PasteInFlight()
        {
            lock (gate) return advancePending;
        }

        /// <summary>
        /// Send Ctrl+V ourselves. If the user is still holding the hotkey that asked for this,
        /// the keystroke would arrive as Ctrl+Alt+V, so wait for the modifiers to be released.
        /// </summary>
        private void BeginLaunch(List<ClipItem> consume)
        {
            launchConsume = consume;
            launchStarted = DateTime.UtcNow;
            launch.Start();
        }

        private void LaunchTick()
        {
            bool timedOut = (DateTime.UtcNow - launchStarted).TotalMilliseconds > 3000;
            if (Native.AnyModifierDown() && !timedOut) return;
            launch.Stop();
            List<ClipItem> consume = launchConsume;
            launchConsume = null;
            if (timedOut && Native.AnyModifierDown())
            {
                Advance();   // give up, restore the clipboard to the head and release the claim
                return;
            }
            BeginSettle(consume);
            PasteHook.Inject(PasteChord);
        }

        /// <summary>A paste is on its way to the focused app. Null means "an ordinary paste of the head".</summary>
        private void BeginSettle(List<ClipItem> consume)
        {
            pendingPop.Clear();
            pendingGhost = false;
            if (consume != null) pendingPop.AddRange(consume);
            else if (ghost) pendingGhost = true;
            else if (queue.Head != null) pendingPop.Add(queue.Head);
            lastPasteAt = DateTime.UtcNow;
            lock (gate) advanceStarted = Environment.TickCount;
            settle.Stop();
            settle.Start();
        }

        /// <summary>The focused app has had time to read the clipboard; consume the item(s) and load the next.</summary>
        private void Advance()
        {
            settle.Stop();
            if (pendingGhost) ghost = false;
            foreach (ClipItem item in pendingPop)
            {
                if (!queue.Remove(item)) continue;
                Remembered(item);
                Log.Debug("pasted \"" + item.Preview + "\", " + queue.Count + " left");
            }
            pendingPop.Clear();
            pendingGhost = false;

            // When the last item is consumed it simply stays on the clipboard.
            SyncToHead();
            UpdateArmed();
            RaiseChanged();

            while (true)
            {
                int chord;
                bool more;
                lock (gate)
                {
                    if (held == 0) { advancePending = false; return; }
                    held--;
                    chord = heldChord;
                    more = armed;
                }
                if (more)
                {
                    BeginSettle(null);
                    PasteHook.Inject(chord);
                    return;   // the remaining held pastes follow one settle period at a time
                }
                PasteHook.Inject(chord);   // nothing left to consume: an ordinary paste
            }
        }

        // ---- helpers -----------------------------------------------------------

        private void Remembered(ClipItem item)
        {
            history.Add(item);
            if (history.Count > MaxHistory) history.RemoveAt(0);
        }

        private void UpdateArmed()
        {
            bool value = cfg.Enabled && !dirty && !hold && queue.Count > 0;
            lock (gate) armed = value;
        }

        private bool IsForegroundExcluded()
        {
            string[] names = excluded;
            if (names.Length == 0) return false;
            try
            {
                uint pid;
                Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out pid);
                if (pid == 0) return false;
                using (Process p = Process.GetProcessById((int)pid))
                {
                    string name = p.ProcessName.ToLowerInvariant();
                    foreach (string n in names) if (n == name) return true;
                }
            }
            catch { }
            return false;
        }

        private void RaiseChanged()
        {
            EventHandler h = Changed;
            if (h != null) h(this, EventArgs.Empty);
        }

        /// <summary>Raised by commands (skip, undo, remove) so the user sees what is next. Copies and pastes stay silent.</summary>
        private void RaiseFlash()
        {
            EventHandler h = Flash;
            if (h != null) h(this, EventArgs.Empty);
        }
    }
}
