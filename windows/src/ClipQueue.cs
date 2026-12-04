using System;
using System.Collections.Generic;

namespace Qlip
{
    internal enum QueueMode { LIFO, FIFO }

    internal enum ClipKind { Other, Text, Image, Files }

    /// <summary>One clipboard format belonging to a copied item.</summary>
    internal sealed class ClipFormat
    {
        public uint Id;
        public string Name;          // set for registered (named) formats, null for standard ones
        public byte[] Data;
        public bool IsEnhMetafile;   // Data holds metafile bits rather than a memory block
    }

    /// <summary>One copy: every format the source app put on the clipboard.</summary>
    internal sealed class ClipItem
    {
        public List<ClipFormat> Formats = new List<ClipFormat>();
        public long TotalBytes;
        public ulong Hash;
        public string Preview = "";
        public ClipKind Kind = ClipKind.Other;
        public DateTime QueuedAt = DateTime.UtcNow;   // drives expiry
    }

    /// <summary>
    /// Items are stored in copy order (oldest first). The mode only decides which
    /// end is pasted next, so it can be switched at any time without reshuffling.
    /// </summary>
    internal sealed class ClipQueue
    {
        private readonly List<ClipItem> items = new List<ClipItem>();

        public QueueMode Mode = QueueMode.LIFO;

        public int Count { get { return items.Count; } }

        /// <summary>The item the next paste will produce, or null when empty.</summary>
        public ClipItem Head
        {
            get
            {
                if (items.Count == 0) return null;
                return Mode == QueueMode.LIFO ? items[items.Count - 1] : items[0];
            }
        }

        public void Add(ClipItem item, int maxItems, long maxTotalBytes)
        {
            items.Add(item);
            if (maxItems < 1) maxItems = 1;
            while (items.Count > maxItems) items.RemoveAt(0);
            while (items.Count > 1 && TotalBytes() > maxTotalBytes) items.RemoveAt(0);
        }

        public bool Remove(ClipItem item)
        {
            return items.Remove(item);
        }

        public bool Contains(ClipItem item)
        {
            return item != null && items.Contains(item);
        }

        public bool Replace(ClipItem oldItem, ClipItem newItem)
        {
            int i = items.IndexOf(oldItem);
            if (i < 0) return false;
            items[i] = newItem;
            return true;
        }

        public void Clear()
        {
            items.Clear();
        }

        /// <summary>Insert an item so that it is the next one pasted.</summary>
        public void PushHead(ClipItem item)
        {
            if (Mode == QueueMode.LIFO) items.Add(item);
            else items.Insert(0, item);
        }

        /// <summary>Make an already-queued item the next one pasted.</summary>
        public bool MoveToHead(ClipItem item)
        {
            if (!items.Remove(item)) return false;
            PushHead(item);
            return true;
        }

        /// <summary>Move an already-queued item so it is pasted at the given position (0 = next).</summary>
        public bool MoveToPastePosition(ClipItem item, int position)
        {
            if (!items.Remove(item)) return false;
            position = Math.Max(0, Math.Min(items.Count, position));
            // Storage is in copy order, which is paste order reversed under LIFO.
            items.Insert(Mode == QueueMode.LIFO ? items.Count - position : position, item);
            return true;
        }

        /// <summary>Drop items queued before the cutoff. Returns how many were dropped.</summary>
        public int RemoveOlderThan(DateTime cutoffUtc)
        {
            return items.RemoveAll(delegate(ClipItem i) { return i.QueuedAt < cutoffUtc; });
        }

        public long TotalBytes()
        {
            long total = 0;
            foreach (ClipItem i in items) total += i.TotalBytes;
            return total;
        }

        /// <summary>Items in the order they will be pasted under the current mode.</summary>
        public List<ClipItem> InPasteOrder()
        {
            List<ClipItem> result = new List<ClipItem>(items);
            if (Mode == QueueMode.LIFO) result.Reverse();
            return result;
        }
    }
}
