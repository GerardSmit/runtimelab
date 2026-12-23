// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The whole program view of NativeAOT lets the JIT replace a virtual or interface call with checks of the receiver
// against the classes that exist. Classes that inherit the same method can share one direct call, and then the code of
// that call must not assume which of those classes the receiver has. The implementations are marked for inlining, as
// calls that cannot be inlined are not expanded.

using System;
using System.Runtime.CompilerServices;

internal static class Program
{
    private static bool s_success = true;

    private static int Main()
    {
        TestSharedOverride();
        TestInheritedBaseMethod();
        TestInterface();
        TestVirtualCallOnThis();
        TestTypeOfThis();
        TestGenericBase();
        TestDistinctMethods();
        TestStructToString();

        return s_success ? 100 : 1;
    }

    private static void Check<T>(T actual, T expected, string name)
    {
        if (!Equals(actual, expected))
        {
            Console.WriteLine($"FAILED: {name}: expected {expected}, got {actual}");
            s_success = false;
        }
    }

    private static void CheckThrowsOnNull(Action action, string name)
    {
        try
        {
            action();
            Console.WriteLine($"FAILED: {name}: no NullReferenceException");
            s_success = false;
        }
        catch (NullReferenceException)
        {
        }
    }

    private abstract class Shared
    {
        public abstract int Get();
    }

    private class SharedFirst : Shared
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Get() => 1;
    }

    private sealed class SharedHeir : SharedFirst
    {
    }

    private sealed class SharedSecond : Shared
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Get() => 2;
    }

    private sealed class SharedThird : Shared
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Get() => 3;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallShared(Shared value) => value.Get();

    private static void TestSharedOverride()
    {
        Check(CallShared(new SharedFirst()), 1, "SharedFirst");
        Check(CallShared(new SharedHeir()), 1, "SharedHeir");
        Check(CallShared(new SharedSecond()), 2, "SharedSecond");
        Check(CallShared(new SharedThird()), 3, "SharedThird");
        CheckThrowsOnNull(() => CallShared(null), "Shared");
    }

    private class Inherited
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public virtual int Get() => 1;
    }

    private sealed class InheritedFirst : Inherited
    {
    }

    private sealed class InheritedSecond : Inherited
    {
    }

    private sealed class OverridingFirst : Inherited
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Get() => 2;
    }

    private sealed class OverridingSecond : Inherited
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Get() => 3;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallInherited(Inherited value) => value.Get();

    private static void TestInheritedBaseMethod()
    {
        Check(CallInherited(new Inherited()), 1, "Inherited");
        Check(CallInherited(new InheritedFirst()), 1, "InheritedFirst");
        Check(CallInherited(new InheritedSecond()), 1, "InheritedSecond");
        Check(CallInherited(new OverridingFirst()), 2, "OverridingFirst");
        Check(CallInherited(new OverridingSecond()), 3, "OverridingSecond");
        CheckThrowsOnNull(() => CallInherited(null), "Inherited");
    }

    private interface IValue
    {
        int Get();
    }

    private class Implementer : IValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Get() => 1;
    }

    private sealed class ImplementerFirst : Implementer
    {
    }

    private sealed class ImplementerSecond : Implementer
    {
    }

    private sealed class Reimplementer : Implementer, IValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public new int Get() => 2;
    }

    private sealed class OtherImplementer : IValue
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public int Get() => 3;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallInterface(IValue value) => value.Get();

    private static void TestInterface()
    {
        Check(CallInterface(new Implementer()), 1, "Implementer");
        Check(CallInterface(new ImplementerFirst()), 1, "ImplementerFirst");
        Check(CallInterface(new ImplementerSecond()), 1, "ImplementerSecond");
        Check(CallInterface(new Reimplementer()), 2, "Reimplementer");
        Check(CallInterface(new OtherImplementer()), 3, "OtherImplementer");
        CheckThrowsOnNull(() => CallInterface(null), "IValue");
    }

    // "Describe" is inherited by some classes of this hierarchy and overridden by others.
    private abstract class Node
    {
        public abstract int Tag();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public virtual int Describe() => Tag() * 10;
    }

    private sealed class NodeFirst : Node
    {
        public override int Tag() => 1;
    }

    private sealed class NodeSecond : Node
    {
        public override int Tag() => 2;
    }

    private sealed class NodeThird : Node
    {
        public override int Tag() => 3;
    }

    private sealed class NodeFourth : Node
    {
        public override int Tag() => 4;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Describe() => 400;
    }

    private sealed class NodeFifth : Node
    {
        public override int Tag() => 5;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Describe() => 500;
    }

    // All classes of this hierarchy inherit "Describe", so no type check is needed to call it.
    private abstract class Leaf
    {
        public abstract int Tag();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public virtual int Describe() => Tag() * 10;
    }

    private sealed class LeafFirst : Leaf
    {
        public override int Tag() => 1;
    }

    private sealed class LeafSecond : Leaf
    {
        public override int Tag() => 2;
    }

    private sealed class LeafThird : Leaf
    {
        public override int Tag() => 3;
    }

    private sealed class LeafFourth : Leaf
    {
        public override int Tag() => 4;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallNode(Node value) => value.Describe();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallLeaf(Leaf value) => value.Describe();

    private static void TestVirtualCallOnThis()
    {
        Check(CallNode(new NodeFirst()), 10, "NodeFirst");
        Check(CallNode(new NodeSecond()), 20, "NodeSecond");
        Check(CallNode(new NodeThird()), 30, "NodeThird");
        Check(CallNode(new NodeFourth()), 400, "NodeFourth");
        Check(CallNode(new NodeFifth()), 500, "NodeFifth");
        CheckThrowsOnNull(() => CallNode(null), "Node");

        Check(CallLeaf(new LeafFirst()), 10, "LeafFirst");
        Check(CallLeaf(new LeafSecond()), 20, "LeafSecond");
        Check(CallLeaf(new LeafThird()), 30, "LeafThird");
        Check(CallLeaf(new LeafFourth()), 40, "LeafFourth");
        CheckThrowsOnNull(() => CallLeaf(null), "Leaf");
    }

    private class Typed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public virtual int Get()
        {
            int result = 0;
            if (GetType() == typeof(Typed))
            {
                result += 1;
            }
            if (GetType() == typeof(TypedFirst))
            {
                result += 2;
            }
            if (this is TypedSecond)
            {
                result += 4;
            }
            return result;
        }
    }

    private sealed class TypedFirst : Typed
    {
    }

    private sealed class TypedSecond : Typed
    {
    }

    private sealed class TypedOverriding : Typed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Get() => 8;
    }

    private sealed class TypedOtherOverriding : Typed
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override int Get() => 16;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallTyped(Typed value) => value.Get();

    private static void TestTypeOfThis()
    {
        Check(CallTyped(new Typed()), 1, "Typed");
        Check(CallTyped(new TypedFirst()), 2, "TypedFirst");
        Check(CallTyped(new TypedSecond()), 4, "TypedSecond");
        Check(CallTyped(new TypedOverriding()), 8, "TypedOverriding");
        Check(CallTyped(new TypedOtherOverriding()), 16, "TypedOtherOverriding");
        CheckThrowsOnNull(() => CallTyped(null), "Typed");
    }

    private abstract class Root
    {
        public abstract Type Get();
    }

    private abstract class Generic<T> : Root
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override Type Get() => typeof(T);
    }

    private sealed class IntFirst : Generic<int>
    {
    }

    private sealed class IntSecond : Generic<int>
    {
    }

    private sealed class IntThird : Generic<int>
    {
    }

    private sealed class StringFirst : Generic<string>
    {
    }

    private sealed class StringSecond : Generic<string>
    {
    }

    // The same with most classes deriving from the instantiation that has shared code.
    private abstract class OtherRoot
    {
        public abstract Type Get();
    }

    private abstract class OtherGeneric<T> : OtherRoot
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override Type Get() => typeof(T);
    }

    private sealed class OtherInt : OtherGeneric<int>
    {
    }

    private sealed class OtherStringFirst : OtherGeneric<string>
    {
    }

    private sealed class OtherStringSecond : OtherGeneric<string>
    {
    }

    private sealed class OtherStringThird : OtherGeneric<string>
    {
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Type CallGeneric(Root value) => value.Get();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Type CallOtherGeneric(OtherRoot value) => value.Get();

    private static void TestGenericBase()
    {
        Check(CallGeneric(new IntFirst()), typeof(int), "IntFirst");
        Check(CallGeneric(new IntSecond()), typeof(int), "IntSecond");
        Check(CallGeneric(new IntThird()), typeof(int), "IntThird");
        Check(CallGeneric(new StringFirst()), typeof(string), "StringFirst");
        Check(CallGeneric(new StringSecond()), typeof(string), "StringSecond");
        CheckThrowsOnNull(() => CallGeneric(null), "Root");

        Check(CallOtherGeneric(new OtherInt()), typeof(int), "OtherInt");
        Check(CallOtherGeneric(new OtherStringFirst()), typeof(string), "OtherStringFirst");
        Check(CallOtherGeneric(new OtherStringSecond()), typeof(string), "OtherStringSecond");
        Check(CallOtherGeneric(new OtherStringThird()), typeof(string), "OtherStringThird");
        CheckThrowsOnNull(() => CallOtherGeneric(null), "OtherRoot");
    }

    private abstract class Distinct
    {
        public abstract int Get();
    }

    private sealed class Distinct1 : Distinct
    {
        public override int Get() => 1;
    }

    private sealed class Distinct2 : Distinct
    {
        public override int Get() => 2;
    }

    private sealed class Distinct3 : Distinct
    {
        public override int Get() => 3;
    }

    private sealed class Distinct4 : Distinct
    {
        public override int Get() => 4;
    }

    private sealed class Distinct5 : Distinct
    {
        public override int Get() => 5;
    }

    private sealed class Distinct6 : Distinct
    {
        public override int Get() => 6;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int CallDistinct(Distinct value) => value.Get();

    private static void TestDistinctMethods()
    {
        Distinct[] values =
        {
            new Distinct1(), new Distinct2(), new Distinct3(), new Distinct4(), new Distinct5(), new Distinct6()
        };
        for (int i = 0; i < values.Length; i++)
        {
            Check(CallDistinct(values[i]), i + 1, $"Distinct{i + 1}");
        }
        CheckThrowsOnNull(() => CallDistinct(null), "Distinct");
    }

    private interface IText
    {
        string ToString();
    }

    private struct TextFirst : IText
    {
    }

    private struct TextSecond : IText
    {
    }

    private struct TextThird : IText
    {
    }

    private struct TextFourth : IText
    {
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string CallObjectToString(object value) => value.ToString();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string CallInterfaceToString(IText value) => value.ToString();

    private static void TestStructToString()
    {
        IText[] values = { new TextFirst(), new TextSecond(), new TextThird(), new TextFourth() };
        foreach (IText value in values)
        {
            string expected = value.GetType().ToString();
            Check(CallObjectToString(value), expected, expected);
            Check(CallInterfaceToString(value), expected, expected);
        }
        CheckThrowsOnNull(() => CallObjectToString(null), "object.ToString");
        CheckThrowsOnNull(() => CallInterfaceToString(null), "IText.ToString");
    }
}
