// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// The whole program view of NativeAOT lets the JIT replace a virtual or interface call with checks of the receiver
// against the classes that exist. Classes that inherit the same method can share one direct call, and then the code of
// that call must not assume which of those classes the receiver has. The implementations are marked for inlining, as
// calls that cannot be inlined are not expanded.
//
// Calls of equality comparers for strings are guarded with a guess, the comparer that the collections use by default.
// Every other comparer must still get the call.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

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
        TestStringDictionary();
        TestNullKeys();
        TestReferenceKeys();
        TestContravariantComparer();
        TestStringSets();
        TestCollidingStrings();
        TestComparerCalls();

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

    // Compares only the first character.
    private sealed class FirstCharComparer : IEqualityComparer<string>
    {
        public int Calls;

        public bool Equals(string x, string y)
        {
            Calls++;
            return (x.Length == 0 || y.Length == 0) ? x.Length == y.Length : x[0] == y[0];
        }

        public int GetHashCode(string value)
        {
            Calls++;
            return value.Length == 0 ? 0 : value[0];
        }
    }

    // A string with the same contents that is a different object, unless it is empty.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string Copy(string value) => new string(value.ToCharArray());

    private static void TestStringDictionary()
    {
        CheckStringDictionary(new Dictionary<string, int>(), EqualityComparer<string>.Default, false, false, "default");
        CheckStringDictionary(new Dictionary<string, int>(StringComparer.Ordinal), StringComparer.Ordinal,
            false, false, "Ordinal");
        CheckStringDictionary(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase, true, false, "OrdinalIgnoreCase");

        FirstCharComparer firstChar = new FirstCharComparer();
        CheckStringDictionary(new Dictionary<string, int>(firstChar), firstChar, false, true, "FirstChar");
        Check(firstChar.Calls > 0, true, "FirstChar calls");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckStringDictionary(Dictionary<string, int> dictionary,
        IEqualityComparer<string> comparer, bool ignoresCase, bool firstCharOnly, string name)
    {
        Check<object>(dictionary.Comparer, comparer, $"{name} Comparer");

        dictionary.Add(Copy("alpha"), 1);
        dictionary.Add(Copy("bravo"), 2);
        dictionary.Add(Copy(""), 3);
        Check(dictionary.TryAdd(Copy("alpha"), 4), false, $"{name} TryAdd");

        Check(dictionary.TryGetValue(Copy("alpha"), out int value) ? value : -1, 1, $"{name} present");
        Check(dictionary.TryGetValue(Copy("bravo"), out value) ? value : -1, 2, $"{name} second present");
        Check(dictionary.TryGetValue(Copy(""), out value) ? value : -1, 3, $"{name} empty");
        Check(dictionary.ContainsKey(Copy("zulus")), false, $"{name} absent");
        Check(dictionary.ContainsKey(Copy("zu")), false, $"{name} absent of another length");
        Check(dictionary.ContainsKey(Copy("ALPHA")), ignoresCase, $"{name} other case");
        Check(dictionary.ContainsKey(Copy("axxxx")), firstCharOnly, $"{name} same first character");

        dictionary[Copy("alpha")] = 5;
        Check(dictionary[Copy("alpha")], 5, $"{name} overwrite");
        Check(dictionary.Count, 3, $"{name} Count");

        Check(dictionary.Remove(Copy("zulus")), false, $"{name} Remove absent");
        Check(dictionary.Remove(Copy("alpha")), true, $"{name} Remove");
        Check(dictionary.ContainsKey(Copy("alpha")), false, $"{name} removed");
        Check(dictionary.Remove(Copy("")), true, $"{name} Remove empty");
        Check(dictionary.ContainsKey(Copy("")), false, $"{name} removed empty");
        Check(dictionary.Count, 1, $"{name} Count after Remove");
        Check<object>(dictionary.Comparer, comparer, $"{name} Comparer after use");
    }

    private static void TestNullKeys()
    {
        CheckNullKey(new Dictionary<string, int>(), "default");
        CheckNullKey(new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase), "OrdinalIgnoreCase");
        CheckNullKey(new Dictionary<string, int>(new FirstCharComparer()), "FirstChar");

        HashSet<string> set = new HashSet<string> { Copy("alpha") };
        Check(set.Contains(null), false, "HashSet null absent");
        Check(set.Add(null), true, "HashSet Add null");
        Check(set.Add(null), false, "HashSet Add null again");
        Check(set.Contains(null), true, "HashSet null");
        Check(set.Contains(Copy("")), false, "HashSet null is not empty");
        Check(set.Remove(null), true, "HashSet Remove null");
        Check(set.Count, 1, "HashSet Count");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckNullKey(Dictionary<string, int> dictionary, string name)
    {
        dictionary.Add(Copy("alpha"), 1);
        try
        {
            dictionary.TryGetValue(null, out _);
            Console.WriteLine($"FAILED: {name} null key: no ArgumentNullException");
            s_success = false;
        }
        catch (ArgumentNullException)
        {
        }
    }

    private sealed class Key
    {
        private readonly int _id;

        public Key(int id) => _id = id;

        public override bool Equals(object obj) => obj is Key other && other._id == _id;

        public override int GetHashCode() => _id;
    }

    private static void TestReferenceKeys()
    {
        Dictionary<object, int> objects = new Dictionary<object, int>
        {
            { Copy("alpha"), 1 }, { new Key(1), 2 }, { 1, 3 }, { typeof(string), 4 }
        };
        Check(objects[Copy("alpha")], 1, "object key string");
        Check(objects[new Key(1)], 2, "object key Key");
        Check(objects[1], 3, "object key int");
        Check(objects[typeof(string)], 4, "object key Type");
        Check(objects.ContainsKey(Copy("ALPHA")), false, "object key absent string");
        Check(objects.ContainsKey(new Key(2)), false, "object key absent Key");

        Dictionary<Type, int> types = new Dictionary<Type, int> { { typeof(int), 1 }, { typeof(string), 2 } };
        Check(types[typeof(int)], 1, "Type key int");
        Check(types[typeof(string)], 2, "Type key string");
        Check(types.ContainsKey(typeof(object)), false, "Type key absent");

        Dictionary<Key, int> keys = new Dictionary<Key, int> { { new Key(1), 1 }, { new Key(2), 2 } };
        Check(keys[new Key(1)], 1, "Key 1");
        Check(keys[new Key(2)], 2, "Key 2");
        Check(keys.ContainsKey(new Key(3)), false, "Key absent");
        Check(keys.Remove(new Key(1)), true, "Key Remove");
        Check(keys.ContainsKey(new Key(1)), false, "Key removed");
    }

    private sealed class LengthComparer : IEqualityComparer<object>
    {
        public new bool Equals(object x, object y) => ((string)x).Length == ((string)y).Length;

        public int GetHashCode(object value) => ((string)value).Length;
    }

    private static void TestContravariantComparer()
    {
        LengthComparer comparer = new LengthComparer();
        Dictionary<string, int> dictionary = new Dictionary<string, int>(comparer) { { Copy("alpha"), 1 } };
        Check(dictionary.TryGetValue(Copy("zulus"), out int value) ? value : -1, 1, "contravariant present");
        Check(dictionary.ContainsKey(Copy("zu")), false, "contravariant absent");
        Check<object>(dictionary.Comparer, comparer, "contravariant Comparer");
    }

    private static void TestStringSets()
    {
        CheckStringSet(new HashSet<string>(), false, "HashSet");
        CheckStringSet(new HashSet<string>(StringComparer.OrdinalIgnoreCase), true, "HashSet ignoring case");
        CheckConcurrentDictionary(new ConcurrentDictionary<string, int>(), false, "ConcurrentDictionary");
        CheckConcurrentDictionary(new ConcurrentDictionary<string, int>(StringComparer.OrdinalIgnoreCase), true,
            "ConcurrentDictionary ignoring case");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckStringSet(HashSet<string> set, bool ignoresCase, string name)
    {
        Check(set.Add(Copy("alpha")), true, $"{name} Add");
        Check(set.Add(Copy("alpha")), false, $"{name} Add again");
        Check(set.Contains(Copy("alpha")), true, $"{name} present");
        Check(set.Contains(Copy("zulus")), false, $"{name} absent");
        Check(set.Contains(Copy("ALPHA")), ignoresCase, $"{name} other case");
        Check(set.Remove(Copy("alpha")), true, $"{name} Remove");
        Check(set.Contains(Copy("alpha")), false, $"{name} removed");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void CheckConcurrentDictionary(ConcurrentDictionary<string, int> dictionary, bool ignoresCase,
        string name)
    {
        Check(dictionary.TryAdd(Copy("alpha"), 1), true, $"{name} TryAdd");
        Check(dictionary.TryAdd(Copy("alpha"), 2), false, $"{name} TryAdd again");
        Check(dictionary.TryGetValue(Copy("alpha"), out int value) ? value : -1, 1, $"{name} present");
        Check(dictionary.ContainsKey(Copy("zulus")), false, $"{name} absent");
        Check(dictionary.ContainsKey(Copy("ALPHA")), ignoresCase, $"{name} other case");
        Check(dictionary.TryRemove(Copy("alpha"), out _), true, $"{name} TryRemove");
        Check(dictionary.ContainsKey(Copy("alpha")), false, $"{name} removed");
    }

    // String.GetNonRandomizedHashCode for lengths that are a multiple of four. If it differs from the library's method,
    // the strings below do not collide, and the collections never switch to randomized hashing.
    private static int NonRandomizedHashCode(string value)
    {
        ReadOnlySpan<uint> data = MemoryMarshal.Cast<char, uint>(value.AsSpan());
        uint hash1 = (5381 << 16) + 5381;
        uint hash2 = hash1;
        for (int i = 0; i < data.Length; i += 2)
        {
            hash1 = Mix(hash1) ^ data[i];
            hash2 = Mix(hash2) ^ data[i + 1];
        }
        return (int)(hash1 + (hash2 * 1566083941));
    }

    private static uint Mix(uint hash) => ((hash << 5) | (hash >> 27)) + hash;

    // Strings of eight characters that differ in the first one. The fifth and sixth characters are solved for, so that
    // the first lane of the hash ends at zero; the second lane only sees characters that all the strings share.
    private static string CollidingString(int index)
    {
        char[] chars = { (char)('A' + index), 'b', 'c', 'd', '\0', '\0', 'g', 'h' };
        Span<uint> data = MemoryMarshal.Cast<char, uint>(chars.AsSpan());
        data[2] = Mix(Mix((5381 << 16) + 5381) ^ data[0]);
        return new string(chars);
    }

    private static void TestCollidingStrings()
    {
        // More than HashHelpers.HashCollisionThreshold, so that the collections switch to randomized hashing.
        const int Count = 110;

        Dictionary<string, int> dictionary = new Dictionary<string, int> { { Copy("alpha"), -1 } };
        HashSet<string> set = new HashSet<string> { Copy("alpha") };
        int hashCode = NonRandomizedHashCode(CollidingString(0));
        for (int i = 0; i < Count; i++)
        {
            string key = CollidingString(i);
            Check(NonRandomizedHashCode(key), hashCode, "collision");
            dictionary.Add(key, i);
            Check(set.Add(key), true, "colliding Add");
        }

        for (int i = 0; i < Count; i++)
        {
            Check(dictionary.TryGetValue(CollidingString(i), out int value) ? value : -1, i, "colliding key");
            Check(set.Contains(CollidingString(i)), true, "colliding element");
        }
        string absent = CollidingString(Count);
        Check(NonRandomizedHashCode(absent), hashCode, "absent collision");
        Check(dictionary.ContainsKey(absent), false, "absent colliding key");
        Check(set.Contains(absent), false, "absent colliding element");

        Check(dictionary[Copy("alpha")], -1, "key added before the collisions");
        Check(set.Contains(Copy("alpha")), true, "element added before the collisions");
        Check(dictionary.Remove(CollidingString(0)), true, "Remove colliding key");
        Check(dictionary.ContainsKey(CollidingString(0)), false, "removed colliding key");
        Check(set.Remove(CollidingString(0)), true, "Remove colliding element");
        Check(set.Contains(CollidingString(0)), false, "removed colliding element");
        Check<object>(dictionary.Comparer, EqualityComparer<string>.Default, "Comparer after collisions");
        Check<object>(set.Comparer, EqualityComparer<string>.Default, "HashSet Comparer after collisions");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool AreEqual<T>(IEqualityComparer<T> comparer, T first, T second) => comparer.Equals(first, second);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Hash<T>(IEqualityComparer<T> comparer, T value) => comparer.GetHashCode(value);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool AreEqualStrings(IEqualityComparer<string> comparer, string first, string second) =>
        comparer.Equals(first, second);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int HashString(IEqualityComparer<string> comparer, string value) => comparer.GetHashCode(value);

    private static void TestComparerCalls()
    {
        IEqualityComparer<string> strings = EqualityComparer<string>.Default;
        Check(AreEqual(strings, Copy("alpha"), Copy("alpha")), true, "default equal");
        Check(AreEqual(strings, Copy("alpha"), Copy("ALPHA")), false, "default unequal");
        Check(AreEqual(strings, null, null), true, "default nulls");
        Check(AreEqual(strings, Copy("alpha"), null), false, "default null");
        Check(Hash(strings, Copy("alpha")), "alpha".GetHashCode(), "default hash");
        Check(AreEqualStrings(strings, Copy("alpha"), Copy("alpha")), true, "default equal, not shared");
        Check(AreEqualStrings(strings, Copy("alpha"), Copy("ALPHA")), false, "default unequal, not shared");
        Check(HashString(strings, Copy("alpha")), "alpha".GetHashCode(), "default hash, not shared");

        FirstCharComparer firstChar = new FirstCharComparer();
        Check(AreEqual<string>(firstChar, Copy("alpha"), Copy("axxxx")), true, "FirstChar equal");
        Check(Hash<string>(firstChar, Copy("alpha")), 'a', "FirstChar hash");
        Check(AreEqualStrings(firstChar, Copy("alpha"), Copy("axxxx")), true, "FirstChar equal, not shared");
        Check(HashString(firstChar, Copy("alpha")), 'a', "FirstChar hash, not shared");
        Check(firstChar.Calls, 4, "FirstChar direct calls");

        Check(AreEqual(EqualityComparer<object>.Default, new Key(1), new Key(1)), true, "object equal");
        Check(Hash(EqualityComparer<object>.Default, new Key(7)), 7, "object hash");
        Check(AreEqual(EqualityComparer<Key>.Default, new Key(1), new Key(2)), false, "Key unequal");
        Check(Hash(EqualityComparer<Key>.Default, new Key(7)), 7, "Key hash");

        CheckThrowsOnNull(() => AreEqual<string>(null, "alpha", "alpha"), "string Equals");
        CheckThrowsOnNull(() => Hash<string>(null, "alpha"), "string GetHashCode");
        CheckThrowsOnNull(() => AreEqualStrings(null, "alpha", "alpha"), "string Equals, not shared");
        CheckThrowsOnNull(() => HashString(null, "alpha"), "string GetHashCode, not shared");
        CheckThrowsOnNull(() => AreEqual<Key>(null, new Key(1), new Key(1)), "Key Equals");
        CheckThrowsOnNull(() => Hash<Key>(null, new Key(1)), "Key GetHashCode");
    }
}
