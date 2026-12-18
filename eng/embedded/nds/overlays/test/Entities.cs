// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

internal static class Entities
{
    private interface IEntity { int Update(int value); }

    private sealed class First : IEntity
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Update(int value) => value + 1;
    }

    private sealed class Second : IEntity
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Update(int value) => value + 2;
    }

    private sealed class Third : IEntity
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Update(int value) => value + 3;
    }

#if OVERLAY_EH
    private static int s_cleanup;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Throwing(int depth)
    {
        try
        {
            if (depth == 0)
                throw new System.InvalidOperationException();
            return Throwing(depth - 1);
        }
        finally
        {
            s_cleanup++;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Filter() => s_cleanup == 0;
#endif

#if OVERLAY_LITERALS
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string Literal() => "DS\0\u96ea\ud83d\ude00";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static System.Type RuntimeType(object value) => value.GetType();
#endif

    private sealed class Group
    {
        private readonly IEntity[] _items = { new First(), new Second(), new Third() };

        [MethodImpl(MethodImplOptions.NoInlining)]
        public int Visit(int value)
        {
            foreach (IEntity item in _items)
                value = item.Update(value);
            return value;
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "package_smoke_run")]
    public static int Run()
    {
#if OVERLAY_EH
        try
        {
            return Throwing(2);
        }
        catch (System.InvalidOperationException) when (Filter())
        {
            if (s_cleanup != 3)
                return -2;
        }
#endif
        Group group = new Group();
#if OVERLAY_LITERALS
        string text = Literal();
        if (text.Length != 6 || text[2] != 0 || text[3] != '\u96ea' || text[5] != '\ude00' ||
            RuntimeType(group) != typeof(Group) || RuntimeType(text) != typeof(string))
            return -3;
        var first = new First();
        System.Type cached = RuntimeType(first);
#endif
        int value = 0;
        for (int i = 0; i < 64; i++)
            value = group.Visit(value);
#if OVERLAY_LITERALS
        if (!ReferenceEquals(text, Literal()) || !ReferenceEquals(cached, RuntimeType(first)) ||
            ReferenceEquals(cached, RuntimeType(group)))
            return -4;
#endif
        return value == 384 ? 100 : -1;
    }
}
