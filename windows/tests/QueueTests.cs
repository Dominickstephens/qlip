using System;
using System.Collections.Generic;
using Qlip;

internal static class QueueTests
{
    private static int failures;

    private static ClipItem Item(string name, long bytes)
    {
        ClipItem i = new ClipItem();
        i.Preview = name;
        i.TotalBytes = bytes;
        return i;
    }

    private static string Order(ClipQueue q)
    {
        List<string> names = new List<string>();
        foreach (ClipItem i in q.InPasteOrder()) names.Add(i.Preview);
        return string.Join("", names.ToArray());
    }

    private static string Drain(ClipQueue q)
    {
        string s = "";
        while (q.Count > 0)
        {
            ClipItem h = q.Head;
            s += h.Preview;
            q.Remove(h);
        }
        return s;
    }

    private static void Check(string name, object expected, object actual)
    {
        bool ok = Equals(expected, actual);
        if (!ok) failures++;
        Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name + (ok ? "" : "  expected <" + expected + "> got <" + actual + ">"));
    }

    private static ClipQueue Filled(QueueMode mode, string names)
    {
        ClipQueue q = new ClipQueue();
        q.Mode = mode;
        foreach (char c in names) q.Add(Item(c.ToString(), 10), 50, long.MaxValue);
        return q;
    }

    private static int Main()
    {
        Check("LIFO pastes newest first", "cba", Drain(Filled(QueueMode.LIFO, "abc")));
        Check("FIFO pastes oldest first", "abc", Drain(Filled(QueueMode.FIFO, "abc")));

        ClipQueue q = Filled(QueueMode.LIFO, "abcd");
        q.Remove(q.Head);
        q.Mode = QueueMode.FIFO;
        Check("mode switch mid-queue keeps remaining items", "abc", Order(q));
        q.Add(Item("e", 10), 50, long.MaxValue);
        q.Mode = QueueMode.LIFO;
        Check("copy after switch, then switch back", "ecba", Drain(q));

        Check("empty queue has no head", null, new ClipQueue().Head);

        q = new ClipQueue();
        foreach (char c in "abcde") q.Add(Item(c.ToString(), 10), 3, long.MaxValue);
        Check("item limit drops the oldest", "edc", Order(q));

        q = new ClipQueue();
        foreach (char c in "abc") q.Add(Item(c.ToString(), 100), 50, 250);
        Check("byte limit drops the oldest", "cb", Order(q));
        q = new ClipQueue();
        q.Add(Item("x", 1000), 50, 250);
        Check("byte limit never drops the only item", 1, q.Count);

        q = Filled(QueueMode.LIFO, "abc");
        ClipItem middle = q.InPasteOrder()[1];
        Check("replace keeps position", true, q.Replace(middle, Item("B", 10)));
        Check("replace result", "cBa", Order(q));
        Check("replace of a removed item fails", false, q.Replace(middle, Item("z", 10)));
        Check("contains null is false", false, q.Contains(null));

        q = Filled(QueueMode.LIFO, "abc");
        q.PushHead(Item("x", 10));
        Check("LIFO push to head pastes first", "xcba", Order(q));
        q = Filled(QueueMode.FIFO, "abc");
        q.PushHead(Item("x", 10));
        Check("FIFO push to head pastes first", "xabc", Order(q));

        q = Filled(QueueMode.LIFO, "abc");
        Check("move to head", true, q.MoveToHead(q.InPasteOrder()[2]));
        Check("LIFO move to head result", "acb", Order(q));
        q = Filled(QueueMode.FIFO, "abc");
        q.MoveToHead(q.InPasteOrder()[2]);
        Check("FIFO move to head result", "cab", Order(q));
        Check("move of an unknown item fails", false, q.MoveToHead(Item("z", 10)));

        // Drag and drop: paste order of "abcd" is d,c,b,a under LIFO and a,b,c,d under FIFO.
        q = Filled(QueueMode.LIFO, "abcd");
        q.MoveToPastePosition(q.InPasteOrder()[3], 1);
        Check("LIFO move last to second", "dacb", Order(q));
        q.MoveToPastePosition(q.InPasteOrder()[0], 3);
        Check("LIFO move first to last", "acbd", Order(q));
        q.MoveToPastePosition(q.InPasteOrder()[2], 0);
        Check("LIFO move to front", "bacd", Order(q));
        q = Filled(QueueMode.FIFO, "abcd");
        q.MoveToPastePosition(q.InPasteOrder()[3], 1);
        Check("FIFO move last to second", "adbc", Order(q));
        q.MoveToPastePosition(q.InPasteOrder()[0], 99);
        Check("FIFO move past the end lands last", "dbca", Order(q));
        q.MoveToPastePosition(q.InPasteOrder()[1], 1);
        Check("move to its own position changes nothing", "dbca", Order(q));
        Check("move of an unknown item to a position fails", false, q.MoveToPastePosition(Item("z", 10), 0));

        q = Filled(QueueMode.LIFO, "abc");
        q.InPasteOrder()[2].QueuedAt = DateTime.UtcNow.AddMinutes(-30);   // "a", the oldest
        Check("expiry drops only old items", 1, q.RemoveOlderThan(DateTime.UtcNow.AddMinutes(-10)));
        Check("expiry result", "cb", Order(q));

        Console.WriteLine(failures == 0 ? "queue tests: all passed" : "queue tests: " + failures + " FAILED");
        return failures == 0 ? 0 : 1;
    }
}
