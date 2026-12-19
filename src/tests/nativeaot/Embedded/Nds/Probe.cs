using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

public static class Probe
{
    private sealed class Node
    {
        public Node Next;
        public int Value;
    }

    [UnmanagedCallersOnly(EntryPoint = "nds_probe")]
    public static int Run(int seed)
    {
        Node head = null;
        for (int i = 0; i < 1024; i++)
            head = new Node { Next = head, Value = seed + i };

        int hash = RuntimeHelpers.GetHashCode(head);
        lock (head)
        {
            GC.Collect();
            if (RuntimeHelpers.GetHashCode(head) != hash)
                return 3;
        }
        for (int i = 1023; i >= 0; i--)
        {
            if (head == null || head.Value != seed + i)
                return 1;
            head = head.Next;
        }
        return head == null ? 0 : 2;
    }
}
